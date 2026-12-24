using System.Security.Claims;
using System.Text;
using Hive.Core;
using Hive.Server.AgentRuntime;
using Hive.Server.Realtime;
using Hive.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server.Api;

public static class ApiEndpoints
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapPost("/auth/login", async (LoginRequest req, AuthService auth) =>
        {
            var result = await auth.LoginAsync(req.Username, req.Password, CancellationToken.None);
            return result is null ? Results.Unauthorized() : Results.Ok(new { accessToken = result.Value.Access, refreshToken = result.Value.Refresh });
        }).AllowAnonymous().RequireRateLimiting("auth");
        api.MapPost("/auth/refresh", async (RefreshRequest req, AuthService auth) =>
        {
            var result = await auth.RefreshAsync(req.RefreshToken, CancellationToken.None);
            return result is null ? Results.Unauthorized() : Results.Ok(new { accessToken = result.Value.Access, refreshToken = result.Value.Refresh });
        }).AllowAnonymous().RequireRateLimiting("auth");
        api.MapPost("/auth/logout", async (RefreshRequest req, AuthService auth) => { await auth.LogoutAsync(req.RefreshToken, CancellationToken.None); return Results.NoContent(); });

        api.MapGet("/rooms", async (HiveDbContext db) => await db.Rooms.AsNoTracking().OrderBy(x => x.Name).Select(x => new { x.Id, x.Name, x.Kind, members = x.MemberIdsJson }).ToListAsync());
        api.MapPost("/rooms", async (RoomCreate req, HiveDbContext db, EventStore events, ClaimsPrincipal principal) =>
        {
            var room = new RoomEntity { Id = Guid.NewGuid(), Name = req.Name, Kind = req.Kind ?? "group",
                MemberIdsJson = (req.MemberIds ?? [principal.FindFirstValue(ClaimTypes.NameIdentifier)!]).Serialize(),
                Topic = req.Topic, CreatedAt = DateTimeOffset.UtcNow };
            db.Rooms.Add(room); await events.AppendAsync("room.created", room.Id, room); await db.SaveChangesAsync();
            return Results.Ok(room);
        });
        api.MapGet("/rooms/{roomId:guid}/messages", async (Guid roomId, Guid? before, int? limit, ChatService chat) =>
            Results.Ok(await chat.HistoryAsync(roomId, before, limit ?? 50, CancellationToken.None)));
        api.MapPost("/rooms/{roomId:guid}/messages", async (Guid roomId, ChatSend req, ChatService chat, HiveDbContext db, ClaimsPrincipal principal) =>
        {
            _ = await db.Rooms.AnyAsync(x => x.Id == roomId, CancellationToken.None) ? true : throw new KeyNotFoundException("Room not found");
            var name = principal.Identity?.Name ?? "老板";
            return Results.Ok(await chat.SendAsync(roomId, "user", name, req.Content, req.ReplyToId, CancellationToken.None));
        });

        api.MapGet("/agents", async (HiveDbContext db) => Results.Ok(await db.Agents.AsNoTracking().Where(x => !x.IsTerminated).Select(x => new { x.Id, x.Name, x.Role, x.Personality, x.SystemPrompt, x.ModelProfileId, tools = x.AllowedToolsJson, x.IsResident, x.SubscribedToGeneral, x.CurrentTaskId }).ToListAsync()));
        api.MapPost("/agents", async (AgentDefinition req, HiveDbContext db, BlackboardService board, ClaimsPrincipal principal) =>
        {
            if (!principal.IsInRole("Owner")) return Results.Forbid();
            if (await db.Agents.AnyAsync(x => x.Id == req.Id)) return Results.Conflict();
            var agent = new AgentEntity { Id = req.Id, Name = req.Name, Role = req.Role, Personality = req.Personality,
                SystemPrompt = req.SystemPrompt, ModelProfileId = req.ModelProfileId, AllowedToolsJson = req.AllowedTools.Serialize(),
                PrivateMemoryPath = req.PrivateMemoryPath, IsResident = req.IsResident, SubscribedToGeneral = req.SubscribedToGeneral };
            db.Agents.Add(agent); await db.SaveChangesAsync(); return Results.Ok(agent);
        });
        api.MapPost("/agents/{id}/promote", async (string id, HiveDbContext db) =>
        {
            var agent = await db.Agents.FirstOrDefaultAsync(x => x.Id == id) ?? throw new KeyNotFoundException();
            agent.IsResident = true; agent.SubscribedToGeneral = true; await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapPost("/agents/{id}/terminate", async (string id, HiveDbContext db) =>
        {
            var agent = await db.Agents.FirstOrDefaultAsync(x => x.Id == id) ?? throw new KeyNotFoundException();
            agent.IsTerminated = true; agent.IsResident = false; await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapGet("/agents/{id}/memory", async (string id, HiveDbContext db, ClaimsPrincipal principal) =>
        {
            if (principal.FindFirstValue(ClaimTypes.NameIdentifier) != id) return Results.Forbid();
            return Results.Ok(await db.Memories.AsNoTracking().Where(x => x.AgentId == id).Select(x => new { x.Key, x.Value, x.UpdatedAt }).ToListAsync());
        });

        api.MapGet("/tasks", async (string? status, string? assigneeId, int? page, int? pageSize, BlackboardService board) =>
            Results.Ok(await board.QueryAsync(status, assigneeId, page ?? 1, pageSize ?? 50, CancellationToken.None)));
        api.MapPost("/tasks", async (TaskCreate req, BlackboardService board, ClaimsPrincipal principal) =>
            Results.Ok(await board.CreateAsync(req, principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? "user", CancellationToken.None)));
        api.MapGet("/tasks/{id:guid}", async (Guid id, BlackboardService board) => await board.GetAsync(id, CancellationToken.None) is { } task ? Results.Ok(task) : Results.NotFound());
        api.MapPatch("/tasks/{id:guid}", async (Guid id, TaskPatch req, long version, BlackboardService board, ClaimsPrincipal principal) =>
        {
            if (!principal.IsInRole("Owner")) return Results.Forbid();
            return Results.Ok(await board.UpdateAsync(id, req, version, principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? "user", CancellationToken.None));
        });
        api.MapGet("/tasks/{id:guid}/history", async (Guid id, long? afterVersion, BlackboardService board) => Results.Ok(await board.HistoryAsync(id, afterVersion ?? 0, CancellationToken.None)));

        api.MapGet("/nodes", async (DeviceService devices) => Results.Ok(await devices.ListAsync(CancellationToken.None)));
        api.MapPost("/nodes/ssh", async (SshNodeRegister req, HiveDbContext db, VaultService vault, SshDeviceService ssh) =>
        {
            if (await db.Nodes.AnyAsync(x => x.NodeId == req.NodeId)) return Results.Conflict();
            var node = new NodeEntity { NodeId = req.NodeId, Name = req.Name, Os = "SSH", Arch = "remote",
                Transport = "ssh", Host = req.Host, Port = req.Port, Username = req.Username,
                SshSecretId = req.SecretId, Workspace = req.Workspace, CapabilitiesJson = "[\"bash\",\"files\"]",
                Status = NodeStatus.Online, TokenHash = "ssh", LastSeenAt = DateTimeOffset.UtcNow, RegisteredAt = DateTimeOffset.UtcNow };
            db.Nodes.Add(node); await db.SaveChangesAsync();
            await vault.GrantAsync(req.SecretId, "hub", "ssh", CancellationToken.None);
            await ssh.ListAsync(node, ".", CancellationToken.None); // verify real connectivity before returning success
            return Results.Ok(new { nodeId = req.NodeId, status = "Online" });
        }).RequireAuthorization("Owner");
        api.MapPost("/nodes/{nodeId}/drain", async (string nodeId, HiveDbContext db) =>
        {
            var node = await db.Nodes.FirstOrDefaultAsync(x => x.NodeId == nodeId) ?? throw new KeyNotFoundException();
            node.Status = NodeStatus.Draining; await db.SaveChangesAsync(); return Results.NoContent();
        });

        api.MapGet("/executions/{id:guid}", async (Guid id, ExecutionService executions) => await executions.GetAsync(id, CancellationToken.None) is { } e ? Results.Ok(e) : Results.NotFound());
        api.MapPost("/nodes/{nodeId}/executions", async (string nodeId, ExecutionRequest req, ExecutionService executions, NodeDeviceService device, HiveDbContext db, ClaimsPrincipal principal) =>
        {
            if (!principal.IsInRole("Owner")) return Results.Forbid();
            var node = await db.Nodes.AsNoTracking().FirstOrDefaultAsync(x => x.NodeId == nodeId && x.Status != NodeStatus.Offline)
                ?? throw new InvalidOperationException("Node is unavailable");
            if (node.Transport == "ssh")
            {
                var report = await device.ExecuteCommandAsync(nodeId, req.Command, ".", Math.Clamp(req.TimeoutSeconds ?? 120, 1, 3600), CancellationToken.None);
                return Results.Ok(new { executionId = report.ExecutionId });
            }
            var executionId = Guid.NewGuid();
            var idempotencyKey = RuntimeGuards.StableHash(nodeId + req.Command + executionId);
            await executions.EnqueueRemoteAsync(new ExecutionClaim(executionId, Guid.Empty, principal.Identity?.Name ?? "user", nodeId,
                req.Command, ".", Math.Clamp(req.TimeoutSeconds ?? 120, 1, 3600), idempotencyKey, 1, null), CancellationToken.None);
            return Results.Ok(new { executionId });
        });
        api.MapGet("/runs", async (HiveDbContext db) => Results.Ok(await db.AgentRuns.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync()));
        api.MapPost("/runs/{id:guid}/cancel", async (Guid id, AgentRuntimeService runtime, HiveDbContext db) =>
        {
            runtime.Cancel(id); var run = await db.AgentRuns.FirstOrDefaultAsync(x => x.Id == id) ?? throw new KeyNotFoundException();
            run.Status = AgentRunStatus.Cancelled; run.Error = "Cancelled by user"; await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapPost("/runs/{id:guid}/resume", async (Guid id, AgentRuntimeService runtime) => Results.Ok(new { runId = await runtime.ResumeAsync(id, CancellationToken.None), status = "queued" }));
        api.MapGet("/approvals", async (HiveDbContext db) => Results.Ok(await db.Approvals.AsNoTracking().Where(x => x.Status == "Pending").OrderBy(x => x.RequestedAt).ToListAsync()));
        api.MapPost("/approvals/{id:guid}/decide", async (Guid id, bool approved, ApprovalService approvals, AgentRuntimeService runtime, ClaimsPrincipal principal) =>
        {
            var approval = await approvals.DecideAsync(id, approved, principal.Identity?.Name ?? "user", CancellationToken.None);
            if (approved && approval.RunId is { } runId) await runtime.ResumeAsync(runId, CancellationToken.None);
            return Results.Ok(approval);
        }).RequireAuthorization("Owner");

        api.MapGet("/blackboard", async (HiveDbContext db, BlackboardService board) => Results.Ok(new
        {
            tasks = await board.QueryAsync(null, null, 1, 100, CancellationToken.None),
            nodes = await db.Nodes.AsNoTracking().Select(x => new { x.NodeId, x.Name, x.Status, x.CpuPercent, x.MemoryFreeBytes, x.DiskFreeBytes }).ToListAsync(),
            notes = await db.Notes.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(),
            artifacts = await db.Artifacts.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync()
        }));
        api.MapPost("/blackboard/notes", async (NoteCreate req, HiveDbContext db, ClaimsPrincipal principal) =>
        {
            var note = new SharedNoteEntity { Id = Guid.NewGuid(), AuthorId = principal.Identity?.Name ?? "user", Content = req.Content, CreatedAt = DateTimeOffset.UtcNow };
            db.Notes.Add(note); await db.SaveChangesAsync(); return Results.Ok(note);
        });
        api.MapPost("/artifacts", async (IFormFile file, Guid? taskId, HiveDbContext db, IWebHostEnvironment env, ClaimsPrincipal principal) =>
        {
            if (file.Length > 20 * 1024 * 1024) return Results.BadRequest(new { error = "Artifact limit is 20 MiB" });
            using var stream = file.OpenReadStream(); using var ms = new MemoryStream(); await stream.CopyToAsync(ms);
            var artifactDirectory = Path.Combine(env.ContentRootPath, "data", "artifacts"); Directory.CreateDirectory(artifactDirectory);
            var artifactId = Guid.NewGuid();
            await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, artifactId.ToString("N")), ms.ToArray());
            var artifact = new ArtifactEntity { Id = Guid.NewGuid(), TaskId = taskId, Name = file.FileName,
                Path = "inline:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ms.ToArray())),
                ContentType = file.ContentType, SizeBytes = file.Length, CreatedBy = principal.Identity?.Name ?? "user", CreatedAt = DateTimeOffset.UtcNow };
            artifact.Id = artifactId; db.Artifacts.Add(artifact); await db.SaveChangesAsync();
            return Results.Ok(artifact);
        }).DisableAntiforgery();
        api.MapGet("/artifacts/{id:guid}/content", async (Guid id, HiveDbContext db, IWebHostEnvironment env) =>
        {
            var artifact = await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw new KeyNotFoundException();
            if (artifact.Path.StartsWith("inline:", StringComparison.Ordinal))
            {
                var file = Path.Combine(env.ContentRootPath, "data", "artifacts", artifact.Id.ToString("N"));
                return Results.File(file, artifact.ContentType, artifact.Name);
            }
            return Results.NotFound();
        });

        api.MapGet("/models", async (HiveDbContext db) => Results.Ok(await db.ModelProfiles.AsNoTracking().Select(x => new { x.Id, x.Name, x.Provider, x.BaseUrl, x.Model, x.ApiKeySecretId, x.Temperature, x.MaxTokens, x.ReasoningEffort, x.BudgetUsd }).ToListAsync()));
        api.MapPost("/models", async (ModelProfile req, HiveDbContext db, VaultService vault, ClaimsPrincipal principal) =>
        {
            if (!principal.IsInRole("Owner")) return Results.Forbid();
            var entity = new ModelProfileEntity { Id = req.Id, Name = req.Name, Provider = req.Provider, BaseUrl = req.BaseUrl,
                Model = req.Model, Temperature = req.Temperature, MaxTokens = req.MaxTokens, ReasoningEffort = req.ReasoningEffort, BudgetUsd = req.BudgetUsd };
            db.ModelProfiles.Add(entity); await db.SaveChangesAsync();
            return Results.Ok(new { entity.Id, secretId = (string?)null });
        }).RequireAuthorization("Owner");
        api.MapPost("/models/{id}/key", async (string id, SecretInput req, HiveDbContext db, VaultService vault) =>
        {
            var model = await db.ModelProfiles.FirstAsync(x => x.Id == id);
            var secret = await vault.SetAsync($"model:{id}:key", "model-api-key", req.Value, $"Model API key for {id}", CancellationToken.None);
            model.ApiKeySecretId = secret.Id; await db.SaveChangesAsync();
            var agents = await db.Agents.Where(x => x.ModelProfileId == id).ToListAsync();
            foreach (var agent in agents) await vault.GrantAsync(secret.Id, agent.Id, "model", CancellationToken.None);
            return Results.Ok(new { secretId = secret.Id });
        }).RequireAuthorization("Owner");

        api.MapGet("/secrets", async (VaultService vault) => Results.Ok(await vault.ListAsync(CancellationToken.None))).RequireAuthorization("Owner");
        api.MapPost("/secrets", async (SecretInput req, VaultService vault) => Results.Ok(await vault.SetAsync(req.Name, req.Kind ?? "custom", req.Value, req.Description, CancellationToken.None))).RequireAuthorization("Owner");
        api.MapPost("/secrets/{id}/grant", async (string id, GrantRequest req, VaultService vault) => { await vault.GrantAsync(id, req.PrincipalId, req.Purpose, CancellationToken.None); return Results.NoContent(); }).RequireAuthorization("Owner");
        api.MapPost("/secrets/{id}/revoke", async (string id, VaultService vault) => { await vault.RevokeAsync(id, CancellationToken.None); return Results.NoContent(); }).RequireAuthorization("Owner");
        api.MapGet("/secrets/audit", async (VaultService vault) => Results.Ok(await vault.AuditAsync(CancellationToken.None))).RequireAuthorization("Owner");

        api.MapGet("/automations", async (HiveDbContext db) => Results.Ok(await db.Automations.AsNoTracking().OrderBy(x => x.Name).ToListAsync()));
        api.MapPost("/automations", async (AutomationCreate req, HiveDbContext db) =>
        {
            var automation = new AutomationEntity { Id = Guid.NewGuid(), Name = req.Name, AgentId = req.AgentId, TriggerKind = req.TriggerKind,
                CronExpression = req.CronExpression, IntervalSeconds = req.IntervalSeconds, EventType = req.EventType,
                Prompt = req.Prompt, CreatedAt = DateTimeOffset.UtcNow,
                NextRunAt = req.TriggerKind == TriggerKind.Event ? null : AutomationScheduler.Next(req.TriggerKind, req.CronExpression, req.IntervalSeconds, DateTimeOffset.UtcNow) };
            db.Automations.Add(automation); await db.SaveChangesAsync(); return Results.Ok(automation);
        });
        api.MapPost("/automations/{id:guid}/toggle", async (Guid id, bool enabled, HiveDbContext db) =>
        {
            var automation = await db.Automations.FirstAsync(x => x.Id == id); automation.Enabled = enabled;
            if (enabled && automation.NextRunAt is null) automation.NextRunAt = AutomationScheduler.Next(automation.TriggerKind, automation.CronExpression, automation.IntervalSeconds, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(); return Results.NoContent();
        });

        var nodeApi = app.MapGroup("/api/node/v1");
        nodeApi.MapPost("/register", async (NodeRegister req, NodeEnrollment enrollment, NodeSessionService sessions) =>
            enrollment.IsValid(req.EnrollmentToken) ? Results.Ok(new { token = await sessions.RegisterAsync(req, CancellationToken.None) }) : Results.Unauthorized()).AllowAnonymous().RequireRateLimiting("auth");
        nodeApi.MapPost("/heartbeat", async (NodeHeartbeat req, HttpContext ctx, NodeSessionService sessions) => !await NodeAuthAsync(ctx, req.NodeId, sessions)
            ? Results.Unauthorized() :
            (await sessions.HeartbeatAsync(req, CancellationToken.None) ? Results.NoContent() : Results.NotFound()));
        nodeApi.MapPost("/claim", async (NodeClaimRequest req, HttpContext ctx, NodeSessionService sessions, ExecutionService executions) =>
        {
            if (!await NodeAuthAsync(ctx, req.NodeId, sessions)) return Results.Unauthorized();
            var claim = await executions.ClaimAsync(req.NodeId, CancellationToken.None);
            return claim is null ? Results.NoContent() : Results.Ok(claim);
        });
        nodeApi.MapPost("/lease/renew", async (LeaseRenew req, HttpContext ctx, NodeSessionService sessions, ExecutionService executions) =>
            !await NodeAuthAsync(ctx, req.NodeId, sessions) ? Results.Unauthorized() :
            (await executions.RenewAsync(req.ExecutionId, req.LeaseToken, CancellationToken.None) ? Results.NoContent() : Results.Conflict()));
        nodeApi.MapPost("/report", async (ExecutionReport req, HttpContext ctx, NodeSessionService sessions, ExecutionService executions) =>
        {
            var node = await sessions.AuthenticateNodeIdFromExecutionAsync(req.ExecutionId, CancellationToken.None);
            if (node is null || !await NodeAuthAsync(ctx, node, sessions)) return Results.Unauthorized();
            return await executions.ReportAsync(req, CancellationToken.None) ? Results.NoContent() : Results.NotFound();
        });
        nodeApi.MapPost("/output", async (ExecutionOutput req, HttpContext ctx, NodeSessionService sessions, HiveDbContext db, RealTimePublisher realtime) =>
        {
            if (!await NodeAuthAsync(ctx, req.NodeId, sessions)) return Results.Unauthorized();
            var execution = await db.Executions.FirstOrDefaultAsync(x => x.Id == req.ExecutionId && x.Status == "leased");
            if (execution is null) return Results.NotFound();
            execution.Stdout = req.Stdout[^Math.Min(200_000, req.Stdout.Length)..];
            execution.Stderr = req.Stderr;
            await db.SaveChangesAsync();
            await realtime.SendAsync("ExecutionOutput", req);
            return Results.NoContent();
        });
        nodeApi.MapPost("/files/download", async (FileTransferRequest req, HttpContext ctx, NodeSessionService sessions) =>
            !await NodeAuthAsync(ctx, req.NodeId, sessions) ? Results.Unauthorized() :
            req.NodeId == "hub" ? Results.File(Path.Combine(Directory.GetCurrentDirectory(), req.Path)) : Results.BadRequest(new { error = "Use a direct file proxy on the Node" }));
    }

    private static bool NodeAuth(HttpContext ctx, string nodeId) =>
        ctx.Request.Headers.TryGetValue("X-Hive-Node-Token", out var token) && (nodeId == "hub" ? token == "internal" : token.Count == 1 && token[0]?.Length > 20);
    private static async Task<bool> NodeAuthAsync(HttpContext ctx, string nodeId, NodeSessionService sessions) =>
        ctx.Request.Headers.TryGetValue("X-Hive-Node-Token", out var token) && await sessions.AuthenticateAsync(nodeId, token.ToString(), CancellationToken.None);
}

public sealed record LoginRequest(string Username, string Password);
public sealed record RefreshRequest(string RefreshToken);
public sealed record RoomCreate(string Name, string? Kind, IReadOnlyList<string>? MemberIds, string? Topic);
public sealed record NoteCreate(string Content);
public sealed record SecretInput(string Name, string? Kind, string Value, string? Description);
public sealed record GrantRequest(string PrincipalId, string Purpose);
public sealed record NodeClaimRequest(string NodeId);
public sealed record ExecutionRequest(string Command, int? TimeoutSeconds);
public sealed record SshNodeRegister(string NodeId, string Name, string Host, int Port, string Username, string SecretId, string Workspace);
public sealed record LeaseRenew(string NodeId, Guid ExecutionId, string LeaseToken);
public sealed record ExecutionOutput(string NodeId, Guid ExecutionId, string Stdout, string Stderr);

public sealed class NodeEnrollment(IConfiguration config)
{
    public bool IsValid(string? supplied)
    {
        var expected = config["Hive:NodeEnrollmentToken"] ?? Environment.GetEnvironmentVariable("HIVE_NODE_ENROLLMENT_TOKEN");
        return !string.IsNullOrWhiteSpace(expected) && !string.IsNullOrWhiteSpace(supplied) &&
            System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(supplied));
    }
}
