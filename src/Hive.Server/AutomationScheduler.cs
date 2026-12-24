using Cronos;
using Hive.Core;
using Hive.Server.AgentRuntime;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public sealed record AutomationCreate(string Name, string AgentId, TriggerKind TriggerKind,
    string? CronExpression, int? IntervalSeconds, string? EventType, string Prompt);

public sealed class AutomationScheduler(IServiceScopeFactory scopes, AgentRunQueue queue,
    ILogger<AutomationScheduler> logger) : BackgroundService
{
    public static DateTimeOffset? Next(TriggerKind kind, string? cron, int? interval, DateTimeOffset from)
    {
        if (kind == TriggerKind.Interval) return interval is > 0 ? from.AddSeconds(interval.Value) : null;
        if (kind == TriggerKind.Cron && !string.IsNullOrWhiteSpace(cron))
        {
            var expression = CronExpression.Parse(cron);
            return expression.GetNextOccurrence(from.UtcDateTime, TimeZoneInfo.Utc) is { } next ? new DateTimeOffset(next) : null;
        }
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
                var candidates = await db.Automations.Where(x => x.Enabled && x.TriggerKind != TriggerKind.Event).Take(200).ToListAsync(ct);
                var due = candidates.Where(x => x.NextRunAt <= DateTimeOffset.UtcNow).Take(20).ToList();
                foreach (var automation in due)
                {
                    var existing = await db.AutomationFires.AnyAsync(x => x.AutomationId == automation.Id && x.ScheduledFor == automation.NextRunAt, ct);
                    if (!existing)
                    {
                        var runId = Guid.NewGuid();
                        db.AutomationFires.Add(new AutomationFireEntity { AutomationId = automation.Id, ScheduledFor = automation.NextRunAt!.Value,
                            RunId = runId, CreatedAt = DateTimeOffset.UtcNow });
                        queue.Enqueue(new AgentRunRequest(automation.AgentId, Guid.Parse("11111111-1111-1111-1111-111111111111"), null, automation.Prompt));
                        logger.LogInformation("Automation {Name} fired at {At}", automation.Name, automation.NextRunAt);
                    }
                    automation.LastRunAt = DateTimeOffset.UtcNow;
                    automation.NextRunAt = Next(automation.TriggerKind, automation.CronExpression, automation.IntervalSeconds, DateTimeOffset.UtcNow);
                }
                var uninitialized = await db.Automations.Where(x => x.Enabled && x.TriggerKind != TriggerKind.Event && x.NextRunAt == null).ToListAsync(ct);
                foreach (var automation in uninitialized)
                    automation.NextRunAt = Next(automation.TriggerKind, automation.CronExpression, automation.IntervalSeconds, DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Automation tick failed"); }
            await Task.Delay(1000, ct);
        }
    }

    public async Task FireEventAsync(HiveEvent evt, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
        var automations = await db.Automations.Where(x => x.Enabled && x.TriggerKind == TriggerKind.Event && x.EventType == evt.Type).ToListAsync(ct);
        foreach (var automation in automations)
        {
            if (!await db.AutomationFires.AnyAsync(x => x.AutomationId == automation.Id && x.RunId == evt.EventId, ct))
            {
                db.AutomationFires.Add(new AutomationFireEntity { AutomationId = automation.Id, ScheduledFor = evt.OccurredAt,
                    RunId = evt.EventId, CreatedAt = DateTimeOffset.UtcNow });
                queue.Enqueue(new AgentRunRequest(automation.AgentId, Guid.Parse("11111111-1111-1111-1111-111111111111"), evt.EventId, automation.Prompt));
            }
        }
        await db.SaveChangesAsync(ct);
    }
}
