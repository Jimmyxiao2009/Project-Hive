using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hive.Core;
using Hive.Node;

namespace Hive.Node;

public static class ShellRunner
{
    public static async Task<ExecutionReport> RunAsync(ExecutionClaim claim, string workspace,
        Func<Guid, string, string, CancellationToken, Task> onOutput, CancellationToken ct)
    {
        if (claim.Operation != "bash") return await FileOperations.RunAsync(claim, workspace, ct);
        var started = DateTimeOffset.UtcNow;
        var stdout = new StringBuilder(); var stderr = new StringBuilder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(claim.TimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (OperatingSystem.IsWindows()) { psi.FileName = "cmd.exe"; psi.ArgumentList.Add("/c"); }
        else { psi.FileName = "/bin/sh"; psi.ArgumentList.Add("-c"); }
        psi.ArgumentList.Add(claim.Command);
        var fullWorkspace = Path.GetFullPath(workspace);
        psi.WorkingDirectory = Path.GetFullPath(Path.IsPathRooted(claim.WorkingDirectory) ? claim.WorkingDirectory : Path.Combine(fullWorkspace, claim.WorkingDirectory));
        if (psi.WorkingDirectory != fullWorkspace && !psi.WorkingDirectory.StartsWith(fullWorkspace + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Working directory escapes Node workspace");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start process");
        var stdoutTask = ReadAsync(process.StandardOutput, stdout, claim.ExecutionId, onOutput, CancellationToken.None);
        var stderrTask = ReadAsync(process.StandardError, stderr, claim.ExecutionId, onOutput, CancellationToken.None);
        var timedOut = false;
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            timedOut = timeout.IsCancellationRequested;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }
        await Task.WhenAll(stdoutTask, stderrTask);
        return new(claim.ExecutionId, claim.IdempotencyKey, claim.Attempt, process.HasExited ? process.ExitCode : -1,
            Tail(stdout.ToString()), Tail(stderr.ToString()), timedOut, ct.IsCancellationRequested, started, DateTimeOffset.UtcNow, null);
    }

    private static async Task ReadAsync(StreamReader reader, StringBuilder target, Guid id,
        Func<Guid, string, string, CancellationToken, Task> output, CancellationToken ct)
    {
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer, ct) is { } count && count > 0)
        {
            var text = new string(buffer, 0, count); target.Append(text);
            if (target.Length > 200_000) target.Remove(0, target.Length - 200_000);
            try { await output(id, target.ToString(), "", ct); } catch { /* final spool remains authoritative */ }
        }
    }

    private static string Tail(string value) => value.Length <= 200_000 ? value : value[^200_000..];
}

internal static class FileOperations
{
    public static async Task<ExecutionReport> RunAsync(ExecutionClaim claim, string workspace, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            using var doc = JsonDocument.Parse(claim.ArgumentsJson);
            var root = doc.RootElement;
            var workspaceRoot = Path.GetFullPath(workspace);
            var path = Path.GetFullPath(Path.Combine(workspaceRoot, root.GetProperty("path").GetString()!));
            if (path != workspaceRoot && !path.StartsWith(workspaceRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Path escapes Node workspace");
            var extra = root.GetProperty("extra");
            string stdout = ""; string stderr = "";
            switch (claim.Operation)
            {
                case "read_file": stdout = await File.ReadAllTextAsync(path, ct); break;
                case "write_file":
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllTextAsync(path, extra.GetProperty("content").GetString() ?? "", ct); break;
                case "edit_file":
                    var text = await File.ReadAllTextAsync(path, ct); var oldText = extra.GetProperty("oldText").GetString()!;
                    var index = text.IndexOf(oldText, StringComparison.Ordinal);
                    if (index < 0 || text.IndexOf(oldText, index + 1, StringComparison.Ordinal) >= 0) throw new InvalidOperationException("oldText must exist exactly once");
                    await File.WriteAllTextAsync(path, text.Replace(oldText, extra.GetProperty("newText").GetString() ?? "", StringComparison.Ordinal), ct); break;
                case "list_files":
                    var directory = Directory.Exists(path) ? path : workspace;
                    stdout = string.Join('\n', Directory.EnumerateFileSystemEntries(directory).Take(500).Select(x => Path.GetRelativePath(workspace, x))); break;
                case "download_file": stdout = Convert.ToBase64String(await File.ReadAllBytesAsync(path, ct)); break;
                case "upload_file":
                    var bytes = Convert.FromBase64String(extra.GetProperty("contentBase64").GetString()!);
                    if (bytes.Length > 1024 * 1024) throw new ArgumentException("Inline upload limit exceeded");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllBytesAsync(path, bytes, ct); break;
                default: throw new ArgumentException("Unknown file operation");
            }
            return new(claim.ExecutionId, claim.IdempotencyKey, claim.Attempt, 0, stdout, stderr, false, false, started, DateTimeOffset.UtcNow, null);
        }
        catch (Exception ex)
        {
            return new(claim.ExecutionId, claim.IdempotencyKey, claim.Attempt, 1, "", ex.Message, false, false, started, DateTimeOffset.UtcNow, null);
        }
    }
}
