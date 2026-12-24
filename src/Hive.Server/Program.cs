using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Hive.Core;
using Hive.Infrastructure;
using Hive.Server;
using Hive.Server.AgentRuntime;
using Hive.Server.Api;
using Hive.Server.Realtime;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
var dataDir = builder.Configuration["Hive:DataDirectory"] ?? Environment.GetEnvironmentVariable("HIVE_DATA_DIRECTORY") ?? Path.Combine(builder.Environment.ContentRootPath, "data");
Directory.CreateDirectory(dataDir);
var dbPath = builder.Configuration["Hive:Database"] ?? Path.Combine(dataDir, "hive.db");
builder.Services.AddSingleton<SqlitePragmaInterceptor>();
builder.Services.AddDbContext<HiveDbContext>((sp, o) => o.UseSqlite($"Data Source={dbPath};Cache=Shared;Pooling=True;Default Timeout=5")
    .AddInterceptors(sp.GetRequiredService<SqlitePragmaInterceptor>()));
builder.Services.AddSingleton(dataDir);
builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddScoped<EventStore>();
builder.Services.AddScoped<IEventPublisher, EventPublisher>();
builder.Services.AddSingleton<IEventDispatcher, EventDispatcher>();
builder.Services.AddHostedService(sp => (EventDispatcher)sp.GetRequiredService<IEventDispatcher>());
builder.Services.AddScoped<VaultService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<ChatService>();
builder.Services.AddScoped<BlackboardService>();
builder.Services.AddScoped<MemoryService>();
builder.Services.AddScoped<ApprovalService>();
builder.Services.AddScoped<NodeSessionService>();
builder.Services.AddSingleton<NodeEnrollment>();
builder.Services.AddScoped<ExecutionService>();
builder.Services.AddSingleton<SpeechScheduler>();
builder.Services.AddSingleton<RealTimePublisher>();
builder.Services.AddSingleton<AgentRunQueue>();
builder.Services.AddScoped<ToolRegistry>();
builder.Services.AddSingleton<SkillService>();
builder.Services.AddSingleton<McpClientManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<McpClientManager>());
builder.Services.AddScoped<DeviceService>();
builder.Services.AddScoped<NodeDeviceService>();
builder.Services.AddScoped<SshDeviceService>();
builder.Services.AddScoped<LocalDeviceExecutor>();
builder.Services.AddScoped<IDeviceExecutor>(sp => sp.GetRequiredService<LocalDeviceExecutor>());
builder.Services.AddScoped<ModelProviderFactory>();
builder.Services.AddScoped<IModelProvider, OpenAiCompatibleProvider>();
builder.Services.AddScoped<IModelProvider, OpenAIProvider>();
builder.Services.AddScoped<IModelProvider, AnthropicProvider>();
builder.Services.AddSingleton<ServiceScopeFactory>();
builder.Services.AddSingleton<AgentRuntimeService>();
builder.Services.AddScoped<IChatEnqueuer>(sp => sp.GetRequiredService<AgentRuntimeService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentRuntimeService>());
builder.Services.AddHostedService<TaskCoordinator>();
builder.Services.AddHostedService<AutomationScheduler>();
builder.Services.AddHostedService<RecoveryService>();
builder.Services.AddHostedService<NodeMonitor>();
builder.Services.AddHttpClient();
builder.Services.AddHttpContextAccessor();
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 2 * 1024 * 1024)
    .AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddControllers();

var jwtSection = builder.Configuration.GetSection("Hive:Jwt");
var jwtKey = jwtSection["Key"] ?? Environment.GetEnvironmentVariable("HIVE_JWT_KEY");
if (string.IsNullOrWhiteSpace(jwtKey))
{
    jwtKey = Path.Combine(dataDir, "jwt.key");
    if (!File.Exists(jwtKey))
    {
        File.WriteAllText(jwtKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(jwtKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
if (Encoding.UTF8.GetByteCount(jwtKey) < 32) throw new InvalidOperationException("HIVE_JWT_KEY must contain at least 32 bytes");
builder.Services.AddSingleton(new JwtOptions(jwtKey, jwtSection["Issuer"] ?? "hive", jwtSection["Audience"] ?? "hive-observer"));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSection["Issuer"] ?? "hive", ValidAudience = jwtSection["Audience"] ?? "hive-observer",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)), ClockSkew = TimeSpan.FromSeconds(30)
        };
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var access = context.HttpContext.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(access) && context.HttpContext.Request.Path.StartsWithSegments("/hubs/observer"))
                    context.Token = access;
                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization(o => o.AddPolicy("Owner", p => p.RequireRole("Owner")));
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(builder.Configuration.GetSection("Hive:AllowedOrigins").Get<string[]>() ?? ["http://localhost:5080"])
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
builder.Services.AddRateLimiter(o => o.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter("auth", _ => new FixedWindowRateLimiterOptions
{ PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
var app = builder.Build();
((IEventDispatcher)app.Services.GetRequiredService<IEventDispatcher>()).OnEvent += async (evt, ct) =>
{
    await app.Services.GetRequiredService<RealTimePublisher>().SendAsync("Event", evt, ct);
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AutomationScheduler>().FireEventAsync(evt, ct);
};
app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers.XFrameOptions = "DENY";
    ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; connect-src 'self' ws: wss:; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; script-src 'self'";
    await next();
});
app.UseRateLimiter();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHub<ObserverHub>("/hubs/observer").RequireAuthorization();
ApiEndpoints.Map(app);
app.MapGet("/health", () => Results.Ok(new { status = "ok", version = HiveVersion.Value })).AllowAnonymous();
app.MapGet("/", () => Results.Content(WebUi.Html, "text/html; charset=utf-8")).AllowAnonymous();
app.MapGet("/app.js", () => Results.Content(WebUi.JavaScript, "text/javascript; charset=utf-8")).AllowAnonymous();
app.MapGet("/app.css", () => Results.Content(WebUi.Css, "text/css; charset=utf-8")).AllowAnonymous();
app.MapGet("/lib/signalr.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "wwwroot", "signalr.js"), "text/javascript")).AllowAnonymous();
app.MapGet("/api/info", () => Results.Ok(new { name = "Project Hive", version = HiveVersion.Value })).AllowAnonymous();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
    await db.Database.OpenConnectionAsync();
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    await db.Database.CloseConnectionAsync();
    await db.Database.MigrateAsync();
    await Seed.EnsureAsync(scope.ServiceProvider, app.Configuration);
}
app.Run();

public sealed record JwtOptions(string Key, string Issuer, string Audience);
public static class HiveVersion { public static string Value => "1.0.0"; }
public partial class Program { }
