using Hive.Core;
using Hive.Node;
using Xunit;

namespace Hive.Tests;

public class NodeExecutionTests
{
    [Fact]
    public async Task ShellRunnerExecutesRealCommand()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "hive-node-test-" + Guid.NewGuid());
        Directory.CreateDirectory(workspace);
        try
        {
            var claim = new ExecutionClaim(Guid.NewGuid(), Guid.NewGuid(), "worker", "test", OperatingSystem.IsWindows() ? "echo hive-ok" : "printf hive-ok", ".", 10, "test-key", 1, null);
            var report = await ShellRunner.RunAsync(claim, workspace, (_, _, _, _) => Task.CompletedTask, CancellationToken.None);
            Assert.Equal(0, report.ExitCode); Assert.Contains("hive-ok", report.Stdout);
        }
        finally { Directory.Delete(workspace, true); }
    }

    [Fact]
    public async Task FileOperationRejectsWorkspaceEscape()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "hive-node-test-" + Guid.NewGuid());
        Directory.CreateDirectory(workspace);
        try
        {
            var claim = new ExecutionClaim(Guid.NewGuid(), Guid.NewGuid(), "worker", "test", "", ".", 10, "test-key", 1, null,
                Operation: "read_file", ArgumentsJson: System.Text.Json.JsonSerializer.Serialize(new { path = "../secret.txt", extra = new { } }));
            var report = await ShellRunner.RunAsync(claim, workspace, (_, _, _, _) => Task.CompletedTask, CancellationToken.None);
            Assert.NotEqual(0, report.ExitCode); Assert.Contains("escapes", report.Stderr);
        }
        finally { Directory.Delete(workspace, true); }
    }
}
