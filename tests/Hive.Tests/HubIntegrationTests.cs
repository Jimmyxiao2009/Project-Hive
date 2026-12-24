using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hive.Core;
using Hive.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Hive.Tests;

public class HubIntegrationTests
{
    [Fact]
    public async Task LoginAndPostMessageAreRealPersistedOperations()
    {
        await using var factory = new HiveFactory();
        using var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "boss", password = "test-password" });
        login.EnsureSuccessStatusCode();
        using var auth = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new("Bearer", auth.RootElement.GetProperty("accessToken").GetString());
        var posted = await client.PostAsJsonAsync($"/api/rooms/{Guid.Parse("11111111-1111-1111-1111-111111111111")}/messages", new { content = "记录一次测试消息" });
        posted.EnsureSuccessStatusCode();
        var history = await client.GetAsync($"/api/rooms/{Guid.Parse("11111111-1111-1111-1111-111111111111")}/messages");
        history.EnsureSuccessStatusCode();
        Assert.Contains("记录一次测试消息", await history.Content.ReadAsStringAsync());
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<HiveDbContext>().Messages.CountAsync());
    }

    [Fact]
    public async Task NodeLeaseReportProtocolSurvivesDuplicateReport()
    {
        await using var factory = new HiveFactory();
        using var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "boss", password = "test-password" });
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        var nodeId = "integration-node";
        var registration = await client.PostAsJsonAsync("/api/node/v1/register", new NodeRegister(nodeId, "Integration", "Linux", "arm64", "1.0.0", ["bash"], "enroll-test"));
        registration.EnsureSuccessStatusCode();
        using var registrationDoc = JsonDocument.Parse(await registration.Content.ReadAsStringAsync());
        var token = registrationDoc.RootElement.GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Add("X-Hive-Node-Token", token);
        (await client.PostAsJsonAsync("/api/node/v1/heartbeat", new NodeHeartbeat(nodeId, NodeStatus.Online, 1, 1000, 900, 5000, null))).EnsureSuccessStatusCode();
        var executionId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
            db.Executions.Add(new ExecutionEntity { Id = executionId, TaskRunId = Guid.NewGuid(), AgentId = "worker", NodeId = nodeId,
                Command = "echo ok", WorkingDirectory = ".", TimeoutSeconds = 10, IdempotencyKey = "integration-key", Status = "pending", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var claimResponse = await client.PostAsJsonAsync("/api/node/v1/claim", new { nodeId });
        claimResponse.EnsureSuccessStatusCode();
        var claim = (await claimResponse.Content.ReadFromJsonAsync<ExecutionClaim>())!;
        Assert.Equal(executionId, claim.ExecutionId); Assert.Equal(1, claim.Attempt);
        var report = new ExecutionReport(executionId, claim.IdempotencyKey, claim.Attempt, 0, "ok", "", false, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        (await client.PostAsJsonAsync("/api/node/v1/report", report)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/node/v1/report", report)).EnsureSuccessStatusCode();
        var get = await client.GetAsync($"/api/executions/{executionId}");
        get.EnsureSuccessStatusCode(); Assert.Contains("\"done\"", await get.Content.ReadAsStringAsync());
        var unauthorized = await client.PostAsJsonAsync("/api/node/v1/heartbeat", new NodeHeartbeat("other-node", NodeStatus.Online, 1, 1, 1, 1, null));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
    }

    [Fact]
    public async Task TaskVersionConflictIsRejected()
    {
        await using var factory = new HiveFactory();
        using var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "boss", password = "test-password" });
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        var created = await client.PostAsJsonAsync("/api/tasks", new { title = "Verify", description = "Test", assigneeId = (string?)null });
        created.EnsureSuccessStatusCode();
        var task = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = task.GetProperty("id").GetGuid(); var version = task.GetProperty("version").GetInt64();
        (await client.PatchAsync($"/api/tasks/{id}?version={version}", JsonContent.Create(new { status = "Working" }))).EnsureSuccessStatusCode();
        var conflict = await client.PatchAsync($"/api/tasks/{id}?version={version}", JsonContent.Create(new { status = "Working" }));
        Assert.Equal(HttpStatusCode.InternalServerError, conflict.StatusCode);
    }
}

public sealed class HiveFactory : WebApplicationFactory<Program>
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hive-integration-" + Guid.NewGuid());
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Hive:DataDirectory", _directory);
        builder.UseSetting("Hive:Database", Path.Combine(_directory, "test.db"));
        builder.UseSetting("Hive:AdminPassword", "test-password");
        builder.UseSetting("Hive:Jwt:Key", "integration-test-key-that-is-long-enough-for-hmac-sha256");
        builder.UseSetting("Hive:NodeEnrollmentToken", "enroll-test");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_directory))
        {
            try { foreach (var file in Directory.EnumerateFiles(_directory)) File.Delete(file); Directory.Delete(_directory); }
            catch (IOException) { }
        }
    }
}
