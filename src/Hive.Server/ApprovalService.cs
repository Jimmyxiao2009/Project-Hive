using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public sealed class ApprovalService(HiveDbContext db)
{
    public async Task<ApprovalEntity> DecideAsync(Guid id, bool approved, string actor, CancellationToken ct)
    {
        var approval = await db.Approvals.FirstOrDefaultAsync(x => x.Id == id && x.Status == "Pending", ct)
            ?? throw new InvalidOperationException("Pending approval not found");
        approval.Status = approved ? "Approved" : "Rejected"; approval.DecidedAt = DateTimeOffset.UtcNow; approval.DecisionNote = actor;
        if (!approved)
        {
            var run = await db.AgentRuns.FirstOrDefaultAsync(x => x.Id == approval.RunId, ct);
            if (run is not null) { run.Status = AgentRunStatus.Cancelled; run.Error = "Tool approval rejected"; run.CompletedAt = DateTimeOffset.UtcNow; }
        }
        await db.SaveChangesAsync(ct);
        return approval;
    }
}
