using Hive.Core;
using Hive.Infrastructure;
using Hive.Server;
using Microsoft.EntityFrameworkCore;
using Xunit;
using TaskStatus = Hive.Core.TaskStatus;

namespace Hive.Tests;

public class BlackboardTests
{
    [Fact]
    public async Task TasksRequireEvidenceAndRejectStaleVersions()
    {
        var options = new DbContextOptionsBuilder<HiveDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new HiveDbContext(options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var board = new BlackboardService(db, new EventStore(db));
        var task = await board.CreateAsync(new TaskCreate("Restore drill", "Verify backup", "worker", null, 2, null, "Exit code 0 and restored file exists"), "user", CancellationToken.None);
        var stale = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => board.UpdateAsync(task.Id, new TaskPatch(TaskStatus.Working), task.Version - 1, "worker", CancellationToken.None));
        Assert.Contains("version", stale.Message);
        var working = await board.UpdateAsync(task.Id, new TaskPatch(TaskStatus.Working), task.Version, "worker", CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => board.UpdateAsync(task.Id, new TaskPatch(TaskStatus.Done), working.Version, "worker", CancellationToken.None));
        var done = await board.UpdateAsync(task.Id, new TaskPatch(TaskStatus.Done, CheckpointJson: "{\"exitCode\":0,\"restored\":true}"), working.Version, "worker", CancellationToken.None);
        Assert.Equal(TaskStatus.Done, done.Status);
        Assert.True((await board.HistoryAsync(task.Id, 0, CancellationToken.None)).Count >= 3);
    }

    [Fact]
    public async Task QueryIsScopedAndPaginated()
    {
        var options = new DbContextOptionsBuilder<HiveDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new HiveDbContext(options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var board = new BlackboardService(db, new EventStore(db));
        await board.CreateAsync(new TaskCreate("A", "a", "worker"), "user", CancellationToken.None);
        await board.CreateAsync(new TaskCreate("B", "b", "queen"), "user", CancellationToken.None);
        var page = await board.QueryAsync(null, "worker", 1, 10, CancellationToken.None);
        Assert.Equal(1, page.Total); Assert.Equal("A", page.Items[0].Title);
        var context = await board.RelevantContextAsync("worker", null, CancellationToken.None);
        Assert.Contains("A", context); Assert.DoesNotContain("\"B\"", context);
    }
}
