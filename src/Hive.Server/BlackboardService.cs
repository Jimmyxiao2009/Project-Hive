using Hive.Core;
using System.Text.Json;
using TaskStatus = Hive.Core.TaskStatus;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public sealed class BlackboardService(HiveDbContext db, EventStore events)
{
    public async Task<TaskItem> CreateAsync(TaskCreate request, string creatorId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Title)) throw new ArgumentException("Title is required");
        if (request.Dependencies is not null && await db.Tasks.AnyAsync(x => request.Dependencies.Contains(x.Id) && x.Status != TaskStatus.Done, ct))
            throw new InvalidOperationException("Unresolved task dependencies");
        var now = DateTimeOffset.UtcNow;
        var entity = new TaskEntity { Id = Guid.NewGuid(), Title = request.Title, Description = request.Description,
            CreatorId = creatorId, AssigneeId = request.AssigneeId, NodeId = request.NodeId,
            Status = TaskStatus.Pending, Priority = Math.Clamp(request.Priority, 0, 5),
            DependenciesJson = (request.Dependencies ?? []).Serialize(), ArtifactsJson = "[]",
            AcceptanceCriteria = request.AcceptanceCriteria, CreatedAt = now, UpdatedAt = now };
        db.Tasks.Add(entity);
        await events.AppendAsync("task.created", entity.Id, entity);
        await db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    public async Task<TaskItem> UpdateAsync(Guid id, TaskPatch patch, long expectedVersion, string actorId, CancellationToken ct)
    {
        var entity = await db.Tasks.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("Task not found");
        if (entity.Version != expectedVersion) throw new DbUpdateConcurrencyException("Task version conflict");
        if (patch.Status is { } target && !RuntimeGuards.IsAllowedTransition(entity.Status, target))
            throw new InvalidOperationException($"Invalid task transition {entity.Status} -> {target}");
        if (patch.Status is TaskStatus.Done && entity.AcceptanceCriteria is not null && patch.CheckpointJson is null)
            throw new InvalidOperationException("Completion requires an evidence checkpoint");
        if (patch.AssigneeId is not null) entity.AssigneeId = patch.AssigneeId;
        if (patch.NodeId is not null) entity.NodeId = patch.NodeId;
        if (patch.Priority is not null) entity.Priority = Math.Clamp(patch.Priority.Value, 0, 5);
        if (patch.CheckpointJson is not null) entity.CheckpointJson = patch.CheckpointJson;
        if (patch.Status is { } status) entity.Status = status;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        entity.Version++;
        await events.AppendAsync("task.updated", entity.Id, new { actorId, entity });
        await db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    public async Task<TaskItem?> GetAsync(Guid id, CancellationToken ct)
    {
        var entity = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return entity is null ? null : ToDto(entity);
    }

    public async Task<BoardSnapshot> QueryAsync(string? status, string? assigneeId, int page, int pageSize, CancellationToken ct)
    {
        var query = db.Tasks.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<TaskStatus>(status, true, out var parsed)) query = query.Where(x => x.Status == parsed);
        if (!string.IsNullOrWhiteSpace(assigneeId)) query = query.Where(x => x.AssigneeId == assigneeId);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.Priority).ThenBy(x => x.CreatedAt)
            .Skip((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 100)).Take(Math.Clamp(pageSize, 1, 100)).ToListAsync(ct);
        return new BoardSnapshot(total, items.Select(ToDto).ToArray());
    }

    public async Task<string> RelevantContextAsync(string agentId, Guid? taskId, CancellationToken ct)
    {
        var tasks = await db.Tasks.AsNoTracking().Where(x => x.AssigneeId == agentId && x.Status != TaskStatus.Done && x.Status != TaskStatus.Cancelled)
            .OrderByDescending(x => x.Priority).Take(10).ToListAsync(ct);
        if (taskId.HasValue)
        {
            var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(x => x.Id == taskId, ct);
            if (task is not null && tasks.All(x => x.Id != task.Id)) tasks.Insert(0, task);
        }
        var nodes = await db.Nodes.AsNoTracking().Where(x => x.Status != NodeStatus.Offline).Take(10).ToListAsync(ct);
        return JsonSerializer.Serialize(new { tasks = tasks.Select(ToDto), nodes = nodes.Select(x => new { x.NodeId, x.Name, x.Status, x.CapabilitiesJson }) });
    }

    public async Task<IReadOnlyList<HiveEvent>> HistoryAsync(Guid taskId, long afterVersion, CancellationToken ct) =>
        await events.ReadAsync(taskId, afterVersion, ct);

    private static TaskItem ToDto(TaskEntity t) => new(t.Id, t.Title, t.Description, t.CreatorId, t.AssigneeId,
        t.NodeId, t.Status, t.Priority, t.DependenciesJson.DeserializeOr<Guid[]>([]), t.CheckpointJson,
        t.ArtifactsJson.DeserializeOr<string[]>([]), t.AcceptanceCriteria, t.CreatedAt, t.UpdatedAt, t.Version);
}

public sealed record BoardSnapshot(int Total, IReadOnlyList<TaskItem> Items);
