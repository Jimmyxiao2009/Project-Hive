using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public sealed class NodeMonitor(IServiceScopeFactory scopes, ILogger<NodeMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
                var cutoff = DateTimeOffset.UtcNow.AddSeconds(-35);
                var offline = await db.Nodes.Where(x => x.NodeId != "hub" && x.Transport == "native" && x.Status != NodeStatus.Offline && x.LastSeenAt < cutoff).ToListAsync(ct);
                foreach (var node in offline)
                {
                    node.Status = NodeStatus.Offline;
                    logger.LogWarning("Node {Node} missed heartbeat; pausing dependent runs", node.NodeId);
                }
                if (offline.Count > 0) await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Node monitor tick failed"); }
            await Task.Delay(5000, ct);
        }
    }
}
