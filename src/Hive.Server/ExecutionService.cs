using Hive.Core;
using Hive.Server.Realtime;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

/// <summary>Lease-based remote execution. Reports are idempotent by execution + attempt + idempotency key.</summary>
public sealed class ExecutionService(HiveDbContext db, RealTimePublisher realtime)
{
    public async Task<string> EnqueueRemoteAsync(ExecutionClaim command, CancellationToken ct)
    {
        if (await db.Nodes.AnyAsync(x => x.NodeId == command.NodeId && x.Status == NodeStatus.Offline, ct))
            throw new InvalidOperationException("Node is offline; task is paused instead of issuing duplicate work");
        db.Executions.Add(new ExecutionEntity { Id = command.ExecutionId, TaskRunId = command.TaskRunId,
            AgentId = command.AgentId, NodeId = command.NodeId, Command = command.Command,
            WorkingDirectory = command.WorkingDirectory, TimeoutSeconds = command.TimeoutSeconds,
            IdempotencyKey = command.IdempotencyKey, Attempt = command.Attempt, Status = "pending",
            CheckpointJson = command.CheckpointJson, Operation = command.Operation,
            ArgumentsJson = command.ArgumentsJson, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        return System.Text.Json.JsonSerializer.Serialize(new { executionId = command.ExecutionId, status = "queued", poll = "Use GET /api/executions/{id}" });
    }

    public async Task<ExecutionClaim?> ClaimAsync(string nodeId, CancellationToken ct)
    {
        var node = await db.Nodes.FirstAsync(x => x.NodeId == nodeId, ct);
        if (node.Status is NodeStatus.Offline or NodeStatus.Draining) return null;
        var now = DateTimeOffset.UtcNow;
        var candidates = await db.Executions.Where(x => x.NodeId == nodeId && (x.Status == "pending" || x.Status == "leased"))
            .OrderBy(x => x.CreatedAt).Take(100).ToListAsync(ct);
        var execution = candidates.FirstOrDefault(x => x.Status == "pending" || x.LeaseExpiresAt < now);
        if (execution is null) return null;
        execution.Status = "leased"; execution.Attempt++;
        execution.LeaseToken = Guid.NewGuid().ToString("N");
        execution.LeaseExpiresAt = now.AddSeconds(execution.TimeoutSeconds + 90);
        await db.SaveChangesAsync(ct);
        return new(execution.Id, execution.TaskRunId, execution.AgentId, execution.NodeId, execution.Command,
            execution.WorkingDirectory, execution.TimeoutSeconds, execution.IdempotencyKey, execution.Attempt, execution.CheckpointJson, execution.LeaseToken!,
            execution.Operation, execution.ArgumentsJson);
    }

    public async Task<bool> RenewAsync(Guid executionId, string leaseToken, CancellationToken ct)
    {
        var execution = await db.Executions.FirstOrDefaultAsync(x => x.Id == executionId && x.Status == "leased", ct);
        if (execution is null || execution.LeaseToken != leaseToken) return false;
        execution.LeaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(90);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> ReportAsync(ExecutionReport report, CancellationToken ct)
    {
        var execution = await db.Executions.FirstOrDefaultAsync(x => x.Id == report.ExecutionId && x.Attempt == report.Attempt && x.IdempotencyKey == report.IdempotencyKey, ct);
        if (execution is null) return false;
        if (execution.Status == "done") return true; // duplicate replay after reconnect
        execution.Status = "done"; execution.Stdout = report.Stdout; execution.Stderr = report.Stderr;
        execution.ExitCode = report.ExitCode; execution.CheckpointJson = report.CheckpointJson;
        execution.CompletedAt = report.CompletedAt; execution.LeaseToken = null; execution.LeaseExpiresAt = null;
        if (execution.TaskRunId != Guid.Empty)
        {
            var task = await db.Tasks.FirstOrDefaultAsync(x => x.Id == execution.TaskRunId, ct);
            if (task is not null)
            {
                task.CheckpointJson = System.Text.Json.JsonSerializer.Serialize(new { executionId = report.ExecutionId,
                    exitCode = report.ExitCode, stdout = report.Stdout[^Math.Min(8000, report.Stdout.Length)..], stderr = report.Stderr, completedAt = report.CompletedAt });
                task.UpdatedAt = DateTimeOffset.UtcNow; task.Version++;
            }
        }
        await db.SaveChangesAsync(ct);
        await realtime.SendAsync("ExecutionReport", report);
        return true;
    }

    public async Task<object?> GetAsync(Guid id, CancellationToken ct)
    {
        var execution = await db.Executions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return execution is null ? null : new { execution.Id, execution.Status, execution.Attempt, execution.ExitCode,
            execution.Stdout, execution.Stderr, execution.CompletedAt, execution.LeaseExpiresAt };
    }
}
