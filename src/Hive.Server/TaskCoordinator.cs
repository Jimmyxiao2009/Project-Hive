using Hive.Core;
using Hive.Server.AgentRuntime;
using TaskStatus = Hive.Core.TaskStatus;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

/// <summary>Deterministic task dispatcher; Queen is not called for state transitions.</summary>
public sealed class TaskCoordinator(IServiceScopeFactory scopes, AgentRunQueue queue, ILogger<TaskCoordinator> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
                var pending = await db.Tasks.Where(x => x.Status == TaskStatus.Pending && x.AssigneeId != null)
                    .OrderByDescending(x => x.Priority).Take(20).ToListAsync(ct);
                foreach (var task in pending)
                {
                    if (task.AssigneeId is not { } assignee) continue;
                    if (task.DependenciesJson.DeserializeOr<Guid[]>([]).Length > 0 &&
                        await db.Tasks.AnyAsync(x => task.DependenciesJson.Contains(x.Id.ToString()) && x.Status != TaskStatus.Done, ct)) continue;
                    var nodeAvailable = task.NodeId is null || await db.Nodes.AnyAsync(x => x.NodeId == task.NodeId && x.Status != NodeStatus.Offline, ct);
                    if (!nodeAvailable) continue;
                    var active = await db.AgentRuns.AnyAsync(x => x.TaskId == task.Id && (x.Status == AgentRunStatus.Running || x.Status == AgentRunStatus.Queued), ct);
                    if (active) continue;
                    task.Status = TaskStatus.Working; task.Version++; task.UpdatedAt = DateTimeOffset.UtcNow;
                    queue.Enqueue(new AgentRunRequest(assignee, Guid.Parse("11111111-1111-1111-1111-111111111111"), null,
                        $"[任务 {task.Id} / v{task.Version}]\n标题: {task.Title}\n描述: {task.Description}\n验收: {task.AcceptanceCriteria}", task.Id));
                    logger.LogInformation("Dispatched task {Task} to {Agent} on {Node}", task.Id, task.AssigneeId, task.NodeId ?? "hub");
                }
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Task coordination failed"); }
            await Task.Delay(1000, ct);
        }
    }
}
