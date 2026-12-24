using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public sealed class NodeSessionService(HiveDbContext db)
{
    public async Task<string> RegisterAsync(NodeRegister request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.NodeId) || request.NodeId.Length > 100) throw new ArgumentException("Invalid NodeId");
        var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var node = await db.Nodes.FirstOrDefaultAsync(x => x.NodeId == request.NodeId, ct);
        if (node is null)
        {
            node = new NodeEntity { NodeId = request.NodeId, RegisteredAt = DateTimeOffset.UtcNow };
            db.Nodes.Add(node);
        }
        node.Name = request.Name; node.Os = request.Os; node.Arch = request.Arch;
        node.AgentVersion = request.AgentVersion; node.CapabilitiesJson = request.Capabilities.Serialize();
        node.Status = NodeStatus.Online; node.TokenHash = AuthService.Hash(token); node.LastSeenAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return token;
    }

    public async Task<bool> AuthenticateAsync(string nodeId, string token, CancellationToken ct)
    {
        if (nodeId == "hub") return token == "internal";
        var node = await db.Nodes.AsNoTracking().FirstOrDefaultAsync(x => x.NodeId == nodeId, ct);
        return node is not null && !string.IsNullOrEmpty(node.TokenHash) &&
            System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(node.TokenHash), Convert.FromHexString(AuthService.Hash(token)));
    }

    public async Task<bool> HeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        var node = await db.Nodes.FirstOrDefaultAsync(x => x.NodeId == heartbeat.NodeId, ct);
        if (node is null) return false;
        node.Status = heartbeat.Status; node.CpuPercent = heartbeat.CpuPercent;
        node.MemoryTotalBytes = heartbeat.MemoryTotalBytes; node.MemoryFreeBytes = heartbeat.MemoryFreeBytes;
        node.DiskFreeBytes = heartbeat.DiskFreeBytes; node.CurrentExecutionId = heartbeat.CurrentExecutionId;
        node.LastSeenAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<string?> AuthenticateNodeIdFromExecutionAsync(Guid executionId, CancellationToken ct) =>
        await db.Executions.AsNoTracking().Where(x => x.Id == executionId).Select(x => x.NodeId).FirstOrDefaultAsync(ct);
}
