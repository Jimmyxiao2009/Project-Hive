using System.Text.Json;
using Hive.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hive.Infrastructure;

public interface IEventPublisher
{
    Task PublishAsync(string type, Guid aggregateId, object payload, CancellationToken ct = default);
}

public sealed class EventPublisher(EventStore store, HiveDbContext db) : IEventPublisher
{
    public async Task PublishAsync(string type, Guid aggregateId, object payload, CancellationToken ct = default)
    {
        await store.AppendAsync(type, aggregateId, payload, ct);
        await db.SaveChangesAsync(ct);
    }
}

public interface IEventDispatcher
{
    event Func<HiveEvent, CancellationToken, Task>? OnEvent;
}

/// <summary>Transactional outbox. Events are committed with state, then dispatched at least once.</summary>
public sealed class EventDispatcher(IServiceScopeFactory scopes,
    ILogger<EventDispatcher> logger) : BackgroundService, IEventDispatcher
{
    public event Func<HiveEvent, CancellationToken, Task>? OnEvent;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
                await using var transaction = await db.Database.BeginTransactionAsync(stoppingToken);
                var row = await db.Events.Where(x => !x.Published).OrderBy(x => x.OccurredAt)
                    .FirstOrDefaultAsync(stoppingToken);
                if (row is null)
                {
                    transaction.Commit();
                    await Task.Delay(500, stoppingToken);
                }
                else
                {
                    var evt = new HiveEvent(row.EventId, row.Type, row.AggregateId, row.Version,
                        row.OccurredAt, JsonSerializer.Deserialize<JsonElement>(row.PayloadJson));
                    if (OnEvent is not null)
                    {
                        try { await OnEvent(evt, stoppingToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        { logger.LogWarning(ex, "Outbox subscriber failed for {Type}; retrying", row.Type); transaction.Rollback(); }
                    }
                    if (row.Published == false && OnEvent is not null)
                    {
                        row.Published = true;
                        await db.SaveChangesAsync(stoppingToken);
                        await transaction.CommitAsync(stoppingToken);
                    }
                    else if (row.Published == false)
                    {
                        transaction.Rollback();
                        await Task.Delay(500, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Outbox dispatch failed"); await Task.Delay(2000, stoppingToken); }
        }
    }
}
