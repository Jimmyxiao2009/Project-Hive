using Hive.Core;
using Xunit;
using TaskStatus = Hive.Core.TaskStatus;

namespace Hive.Tests;

public class RuntimeGuardTests
{
    [Theory]
    [InlineData(TaskStatus.Pending, TaskStatus.Working, true)]
    [InlineData(TaskStatus.Working, TaskStatus.Done, true)]
    [InlineData(TaskStatus.Working, TaskStatus.Pending, false)]
    [InlineData(TaskStatus.Done, TaskStatus.Working, false)]
    [InlineData(TaskStatus.AwaitingApproval, TaskStatus.Working, true)]
    public void TaskTransitionsAreExplicit(TaskStatus from, TaskStatus to, bool expected) =>
        Assert.Equal(expected, RuntimeGuards.IsAllowedTransition(from, to));

    [Theory]
    [InlineData("src/file.txt", true)]
    [InlineData("../../etc/passwd", false)]
    [InlineData("src/../secret", false)]
    [InlineData("/absolute/file", true)]
    [InlineData("bad\0path", false)]
    public void NodePathsRejectTraversal(string path, bool expected) => Assert.Equal(expected, RuntimeGuards.IsSafeNodePath(path));

    [Fact]
    public void RedactionCoversSecrets()
    {
        var redacted = RuntimeGuards.Redact("token sk-secret", ["sk-secret"]);
        Assert.DoesNotContain("sk-secret", redacted);
        Assert.Contains("[REDACTED]", redacted);
    }

    [Fact]
    public void StableHashIsDeterministic() => Assert.Equal(RuntimeGuards.StableHash("abc"), RuntimeGuards.StableHash("abc"));
}
