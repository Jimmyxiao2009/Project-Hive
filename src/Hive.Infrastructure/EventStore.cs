using Hive.Core;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Hive.Infrastructure;

public sealed class EventStore(HiveDbContext db)
{
    public async Task<HiveEvent> AppendAsync(string type, Guid aggregateId, object payload,
        CancellationToken ct = default)
    {
        long version = 1;
        var previous = await db.Events.Where(x => x.AggregateId == aggregateId)
            .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
        if (previous is not null) version = previous.Version + 1;
        var evt = new HiveEvent(Guid.NewGuid(), type, aggregateId, version, DateTimeOffset.UtcNow,
            System.Text.Json.JsonSerializer.SerializeToElement(payload, JsonExtensions.Options));
        db.Events.Add(new HiveEventEntity
        {
            EventId = evt.EventId, Type = evt.Type, AggregateId = evt.AggregateId,
            Version = evt.Version, OccurredAt = evt.OccurredAt,
            PayloadJson = evt.Payload.GetRawText()
        });
        return evt;
    }

    public async Task<IReadOnlyList<HiveEvent>> ReadAsync(Guid aggregateId, long afterVersion = 0,
        CancellationToken ct = default)
    {
        var rows = await db.Events.AsNoTracking().Where(x => x.AggregateId == aggregateId && x.Version > afterVersion)
            .OrderBy(x => x.Version).Take(500).ToListAsync(ct);
        return rows.Select(x => new HiveEvent(x.EventId, x.Type, x.AggregateId, x.Version,
            x.OccurredAt, System.Text.Json.JsonSerializer.Deserialize<JsonElement>(x.PayloadJson))).ToArray();
    }
}
