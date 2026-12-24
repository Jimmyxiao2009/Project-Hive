using Hive.Core;
using Hive.Infrastructure;
using Hive.Server;
using Hive.Server.Realtime;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hive.Tests;

public class ExecutionRecoveryTests
{
    [Fact]
    public async Task ReportsAreIdempotentAndLeasesAreBoundToExecution()
    {
        var options = new DbContextOptionsBuilder<HiveDbContext>().UseSqlite("Data Source=:memory:").Options;
        await WithDb(options, async db =>
        {
            db.Nodes.Add(new NodeEntity { NodeId = "node-1", Name = "Test", Status = NodeStatus.Online, LastSeenAt = DateTimeOffset.UtcNow });
            var execution = new ExecutionEntity { Id = Guid.NewGuid(), TaskRunId = Guid.NewGuid(), AgentId = "worker", NodeId = "node-1", Command = "echo ok", WorkingDirectory = ".", TimeoutSeconds = 10, IdempotencyKey = "key-1", Status = "pending", CreatedAt = DateTimeOffset.UtcNow };
            db.Executions.Add(execution); await db.SaveChangesAsync();
            var service = new ExecutionService(db, new RealTimePublisher(new NullHubContext()));
            var claim = await service.ClaimAsync("node-1", CancellationToken.None);
            Assert.NotNull(claim); Assert.Equal(1, claim!.Attempt); Assert.NotEmpty(claim.LeaseToken);
            Assert.False(await service.RenewAsync(claim.ExecutionId, "wrong-token", CancellationToken.None));
            Assert.True(await service.RenewAsync(claim.ExecutionId, claim.LeaseToken, CancellationToken.None));
            var report = new ExecutionReport(claim.ExecutionId, claim.IdempotencyKey, claim.Attempt, 0, "ok", "", false, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
            Assert.True(await service.ReportAsync(report, CancellationToken.None));
            Assert.True(await service.ReportAsync(report, CancellationToken.None));
            Assert.Single(await db.Executions.Where(x => x.Id == claim.ExecutionId).ToListAsync());
            Assert.Equal("done", (await db.Executions.FindAsync(claim.ExecutionId))!.Status);
        });
    }

    private static async Task WithDb(DbContextOptions<HiveDbContext> options, Func<HiveDbContext, Task> action)
    {
        await using var db = new HiveDbContext(options); await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync(); await action(db);
    }

    private sealed class NullHubContext : IHubContext<ObserverHub>
    {
        public IHubClients Clients { get; } = new NullHubClients();
        public IGroupManager Groups { get; } = new NullGroupManager();
    }

    private sealed class NullHubClients : IHubClients
    {
        private static readonly IClientProxy Proxy = new NullClientProxy();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class NullClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NullGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
