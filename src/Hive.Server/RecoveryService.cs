using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public sealed class RecoveryService(IServiceScopeFactory scopes, ILogger<RecoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
        var interrupted = await db.AgentRuns.Where(x => x.Status == AgentRunStatus.Running || x.Status == AgentRunStatus.WaitingNode).ToListAsync(ct);
        foreach (var run in interrupted)
        {
            run.Status = AgentRunStatus.Paused;
            run.Error = "Hub restarted; explicit resume required to prevent duplicate side effects";
            run.CompletedAt = DateTimeOffset.UtcNow;
        }
        if (interrupted.Count > 0) { await db.SaveChangesAsync(ct); logger.LogWarning("Paused {Count} interrupted agent runs for safe resume", interrupted.Count); }
        var leased = await db.Executions.Where(x => x.Status == "leased").ToListAsync(ct);
        var stale = leased.Where(x => x.LeaseExpiresAt < DateTimeOffset.UtcNow).ToList();
        foreach (var execution in stale)
        {
            execution.Status = "pending"; execution.LeaseToken = null; execution.LeaseExpiresAt = null;
        }
        if (stale.Count > 0) { await db.SaveChangesAsync(ct); logger.LogWarning("Released {Count} expired execution leases; idempotency keys retained", stale.Count); }
        await Task.CompletedTask;
    }
}
