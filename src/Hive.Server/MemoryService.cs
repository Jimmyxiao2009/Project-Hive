using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public sealed class MemoryService(HiveDbContext db)
{
    public async Task<string> GetAsync(string agentId, string key, CancellationToken ct) =>
        (await db.Memories.FirstOrDefaultAsync(x => x.AgentId == agentId && x.Key == key, ct))?.Value ?? "";

    public async Task SetAsync(string agentId, string key, string value, CancellationToken ct)
    {
        var row = await db.Memories.FirstOrDefaultAsync(x => x.AgentId == agentId && x.Key == key, ct);
        if (row is null) db.Memories.Add(new MemoryEntity { AgentId = agentId, Key = key, Value = value, UpdatedAt = DateTimeOffset.UtcNow });
        else { row.Value = value; row.UpdatedAt = DateTimeOffset.UtcNow; }
        await db.SaveChangesAsync(ct);
    }
}
