using System.Diagnostics;
using System.Text.Json;
using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public interface IDeviceExecutor
{
    Task<ExecutionReport> ExecuteAsync(ExecutionClaim command, CancellationToken ct = default);
    Task<string> ReadFileAsync(string path, CancellationToken ct);
    Task WriteFileAsync(string path, string content, CancellationToken ct);
    Task<string> ListFilesAsync(string path, CancellationToken ct);
    Task<byte[]> DownloadAsync(string path, CancellationToken ct);
    Task UploadAsync(string path, byte[] content, CancellationToken ct);
}

public sealed class LocalDeviceExecutor(ILogger<LocalDeviceExecutor> logger) : IDeviceExecutor
{
    private static readonly string Workspace = Path.GetFullPath(Environment.GetEnvironmentVariable("HIVE_LOCAL_WORKSPACE") ?? Directory.GetCurrentDirectory());

    public async Task<ExecutionReport> ExecuteAsync(ExecutionClaim command, CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(command.TimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (OperatingSystem.IsWindows()) { psi.FileName = "cmd.exe"; psi.ArgumentList.Add("/c"); }
        else { psi.FileName = "/bin/sh"; psi.ArgumentList.Add("-c"); }
        psi.ArgumentList.Add(command.Command);
        psi.WorkingDirectory = SafePath(command.WorkingDirectory);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start shell");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            logger.LogWarning("Local execution {Id} cancelled or timed out", command.ExecutionId);
        }
        var timedOut = timeout.IsCancellationRequested;
        return new(command.ExecutionId, command.IdempotencyKey, command.Attempt, process.HasExited ? process.ExitCode : -1,
            Tail(await stdoutTask), Tail(await stderrTask), timedOut, ct.IsCancellationRequested, started, DateTimeOffset.UtcNow, null);
    }

    public Task<string> ReadFileAsync(string path, CancellationToken ct) => File.ReadAllTextAsync(SafePath(path), ct);
    public Task WriteFileAsync(string path, string content, CancellationToken ct)
    {
        var full = SafePath(path); Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return File.WriteAllTextAsync(full, content, ct);
    }
    public Task<string> ListFilesAsync(string path, CancellationToken ct)
    {
        var full = SafePath(path); var root = Directory.Exists(full) ? full : Workspace;
        return Task.FromResult(string.Join('\n', Directory.EnumerateFileSystemEntries(root).Take(500).Select(x => Path.GetRelativePath(Workspace, x))));
    }
    public Task<byte[]> DownloadAsync(string path, CancellationToken ct) => File.ReadAllBytesAsync(SafePath(path), ct);
    public Task UploadAsync(string path, byte[] content, CancellationToken ct)
    {
        var full = SafePath(path); Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return File.WriteAllBytesAsync(full, content, ct);
    }

    private string SafePath(string path)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Workspace, path));
        if (!full.StartsWith(Workspace + Path.DirectorySeparatorChar, StringComparison.Ordinal) && full != Workspace)
            throw new UnauthorizedAccessException("Path escapes local workspace");
        return full;
    }

    private static string Tail(string text) => text.Length <= 200_000 ? text : text[^200_000..];
}

public sealed class DeviceService(HiveDbContext db)
{
    public async Task<IReadOnlyList<NodeDescriptor>> ListAsync(CancellationToken ct) =>
        (await db.Nodes.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct)).Select(x => new NodeDescriptor(
            x.NodeId, x.Name, x.Os, x.Arch, x.CapabilitiesJson.DeserializeOr<string[]>([]), x.Status)).ToArray();
}

/// <summary>Uniform device facade. Remote operations are durable queued executions, never inline model SSH.</summary>
public sealed class NodeDeviceService(HiveDbContext db, ExecutionService executions, IDeviceExecutor local, SshDeviceService ssh)
{
    public async Task<string> ReadAsync(string nodeId, string path, CancellationToken ct)
    {
        if (nodeId == "hub") return await local.ReadFileAsync(path, ct);
        var node = await NodeAsync(nodeId, ct); if (node.Transport == "ssh") return await ssh.ReadAsync(node, path, ct);
        return (await RunAsync(nodeId, "read_file", path, "{}", ct)).Stdout;
    }

    public async Task WriteAsync(string nodeId, string path, string content, CancellationToken ct)
    {
        if (nodeId == "hub") { await local.WriteFileAsync(path, content, ct); return; }
        var node = await NodeAsync(nodeId, ct); if (node.Transport == "ssh") { await ssh.WriteAsync(node, path, content, ct); return; }
        var result = await RunAsync(nodeId, "write_file", path, JsonSerializer.Serialize(new { content }), ct);
        if (result.ExitCode != 0) throw new IOException(result.Stderr);
    }

    public async Task<string> ListAsync(string nodeId, string path, CancellationToken ct)
    {
        if (nodeId == "hub") return await local.ListFilesAsync(path, ct);
        var node = await NodeAsync(nodeId, ct); if (node.Transport == "ssh") return await ssh.ListAsync(node, path, ct);
        return (await RunAsync(nodeId, "list_files", path, "{}", ct)).Stdout;
    }

    public async Task<byte[]> DownloadAsync(string nodeId, string path, CancellationToken ct)
    {
        if (nodeId == "hub") return await local.DownloadAsync(path, ct);
        var node = await NodeAsync(nodeId, ct); if (node.Transport == "ssh") return await ssh.DownloadAsync(node, path, ct);
        var result = await RunAsync(nodeId, "download_file", path, "{}", ct);
        return result.ExitCode == 0 ? Convert.FromBase64String(result.Stdout) : throw new IOException(result.Stderr);
    }

    public async Task UploadAsync(string nodeId, string path, byte[] content, CancellationToken ct)
    {
        if (nodeId == "hub") { await local.UploadAsync(path, content, ct); return; }
        var node = await NodeAsync(nodeId, ct); if (node.Transport == "ssh") { await ssh.UploadAsync(node, path, content, ct); return; }
        var result = await RunAsync(nodeId, "upload_file", path, JsonSerializer.Serialize(new { contentBase64 = Convert.ToBase64String(content) }), ct);
        if (result.ExitCode != 0) throw new IOException(result.Stderr);
    }

    public async Task<ExecutionReport> RunAsync(string nodeId, string operation, string path, string args, CancellationToken ct)
    {
        var execution = new ExecutionClaim(Guid.NewGuid(), Guid.NewGuid(), "hub-tool", nodeId, operation, ".", 60,
            RuntimeGuards.StableHash(operation + path + args + Guid.NewGuid()), 1, null, Operation: operation,
            ArgumentsJson: JsonSerializer.Serialize(new { path, extra = JsonSerializer.Deserialize<JsonElement>(args) }));
        await executions.EnqueueRemoteAsync(execution, ct);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var row = await db.Executions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == execution.ExecutionId, ct);
            if (row?.Status == "done")
                return new(row.Id, row.IdempotencyKey, row.Attempt, row.ExitCode ?? -1, row.Stdout ?? "", row.Stderr ?? "", false, false,
                    row.CreatedAt, row.CompletedAt ?? DateTimeOffset.UtcNow, row.CheckpointJson);
            await Task.Delay(300, ct);
        }
        throw new TimeoutException($"Remote execution {execution.ExecutionId} exceeded wait deadline");
    }

    public async Task<ExecutionReport> ExecuteCommandAsync(string nodeId, string command, string workingDirectory, int timeoutSeconds, CancellationToken ct)
    {
        var node = await NodeAsync(nodeId, ct); if (node.Transport == "ssh") return await ssh.ExecuteCommandAsync(node, command, workingDirectory, timeoutSeconds, ct);
        var execution = new ExecutionClaim(Guid.NewGuid(), Guid.NewGuid(), "hub-tool", nodeId, command, workingDirectory, timeoutSeconds,
            RuntimeGuards.StableHash(command + Guid.NewGuid()), 1, null);
        await executions.EnqueueRemoteAsync(execution, ct);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds + 30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var row = await db.Executions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == execution.ExecutionId, ct);
            if (row?.Status == "done")
                return new(row.Id, row.IdempotencyKey, row.Attempt, row.ExitCode ?? -1, row.Stdout ?? "", row.Stderr ?? "", false, false,
                    row.CreatedAt, row.CompletedAt ?? DateTimeOffset.UtcNow, row.CheckpointJson);
            await Task.Delay(300, ct);
        }
        throw new TimeoutException($"Remote execution {execution.ExecutionId} exceeded wait deadline");
    }

    private async Task<NodeEntity> NodeAsync(string nodeId, CancellationToken ct) =>
        await db.Nodes.AsNoTracking().FirstAsync(x => x.NodeId == nodeId, ct);
}
