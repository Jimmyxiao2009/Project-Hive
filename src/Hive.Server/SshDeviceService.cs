using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Hive.Server;

/// <summary>SSH-only devices use the same device facade as native Nodes; credentials stay in the Vault.</summary>
public sealed class SshDeviceService(HiveDbContext db, VaultService vault)
{
    public async Task<string> ReadAsync(NodeEntity node, string path, CancellationToken ct) =>
        (await RunFileAsync(node, "read_file", path, "{}", ct)).Stdout;

    public async Task WriteAsync(NodeEntity node, string path, string content, CancellationToken ct) =>
        Check(await RunFileAsync(node, "write_file", path, JsonSerializer.Serialize(new { content }), ct));

    public async Task<string> ListAsync(NodeEntity node, string path, CancellationToken ct) =>
        (await RunFileAsync(node, "list_files", path, "{}", ct)).Stdout;

    public async Task<byte[]> DownloadAsync(NodeEntity node, string path, CancellationToken ct)
    {
        var result = await RunFileAsync(node, "download_file", path, "{}", ct); Check(result);
        return Convert.FromBase64String(result.Stdout);
    }

    public async Task UploadAsync(NodeEntity node, string path, byte[] content, CancellationToken ct) =>
        Check(await RunFileAsync(node, "upload_file", path, JsonSerializer.Serialize(new { contentBase64 = Convert.ToBase64String(content) }), ct));

    public async Task<ExecutionReport> ExecuteCommandAsync(NodeEntity node, string command, string workingDirectory, int timeoutSeconds, CancellationToken ct)
    {
        var executionId = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;
        AddExecution(executionId, node.NodeId, command, "bash", "{}", timeoutSeconds, started);
        await db.SaveChangesAsync(ct);
        var report = await Task.Run(async () =>
        {
            var (credential, fingerprint) = await ResolveCredentialAsync(node, ct);
            using var client = Connect(node, credential, fingerprint);
            var workspace = Normalize(node.Workspace);
            var directory = Normalize(workingDirectory == "." ? workspace : Path.Combine(workspace, workingDirectory));
            if (!directory.StartsWith(workspace.TrimEnd('/') + "/", StringComparison.Ordinal) && directory != workspace)
                throw new UnauthorizedAccessException("Working directory escapes SSH workspace");
            using var sshCommand = client.CreateCommand($"cd -- {Quote(directory)} && {command}");
            sshCommand.CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds);
            await sshCommand.ExecuteAsync(ct);
            var stdout = sshCommand.Result;
            return new ExecutionReport(executionId, Stable(node.NodeId + command + executionId), 1, sshCommand.ExitStatus ?? -1,
                Tail(stdout), Tail(sshCommand.Error), false, false, started, DateTimeOffset.UtcNow, null);
        }, ct);
        await CompleteAsync(report, ct);
        return report;
    }

    private async Task<ExecutionReport> RunFileAsync(NodeEntity node, string operation, string path, string argsJson, CancellationToken ct)
    {
        var executionId = Guid.NewGuid(); var started = DateTimeOffset.UtcNow;
        AddExecution(executionId, node.NodeId, operation, operation, JsonSerializer.Serialize(new { path, extra = JsonSerializer.Deserialize<JsonElement>(argsJson) }), 60, started);
        await db.SaveChangesAsync(ct);
        var report = await Task.Run(async () =>
        {
            var (credential, fingerprint) = await ResolveCredentialAsync(node, ct);
            using var client = Connect(node, credential, fingerprint);
            var root = Normalize(node.Workspace);
            var full = Normalize(Path.Combine(root, path));
            if (full != root && !full.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)) throw new UnauthorizedAccessException("Path escapes SSH workspace");
            using var sftp = new SftpClient(client.ConnectionInfo);
            sftp.HostKeyReceived += (_, e) => e.CanTrust = string.Equals("SHA256:" + e.FingerPrintSHA256, fingerprint.TrimEnd('='), StringComparison.Ordinal);
            sftp.Connect();
            try
            {
                using var document = JsonDocument.Parse(argsJson); var extra = document.RootElement;
                switch (operation)
                {
                    case "read_file": return Result(sftp.ReadAllText(full, Encoding.UTF8));
                    case "write_file":
                        EnsureDirectory(sftp, Path.GetDirectoryName(full)!);
                        using (var stream = sftp.OpenWrite(full))
                        using (var writer = new StreamWriter(stream, Encoding.UTF8))
                            await writer.WriteAsync((extra.GetProperty("content").GetString() ?? "").AsMemory(), ct);
                        return Result("");
                    case "list_files":
                        var directory = sftp.Get(full)?.IsDirectory == true ? full : root;
                        return Result(string.Join('\n', sftp.ListDirectory(directory).Take(500).Select(x => x.FullName)));
                    case "download_file":
                        using (var stream = sftp.OpenRead(full))
                        using (var ms = new MemoryStream())
                        { await stream.CopyToAsync(ms); return Result(Convert.ToBase64String(ms.ToArray())); }
                    case "upload_file":
                        var bytes = Convert.FromBase64String(extra.GetProperty("contentBase64").GetString()!);
                        if (bytes.Length > 1024 * 1024) throw new ArgumentException("Inline upload limit exceeded");
                        EnsureDirectory(sftp, Path.GetDirectoryName(full)!);
                        using (var stream = sftp.OpenWrite(full)) await stream.WriteAsync(bytes, ct);
                        return Result("");
                    default: throw new ArgumentException("Unknown SSH file operation");
                }
            }
            finally { sftp.Disconnect(); }

            ExecutionReport Result(string stdout) => new(executionId, Stable(operation + full + executionId), 1, 0, stdout, "", false, false, started, DateTimeOffset.UtcNow, null);
        }, ct);
        await CompleteAsync(report, ct);
        return report;
    }

    private async Task<(string Credential, string Fingerprint)> ResolveCredentialAsync(NodeEntity node, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(node.SshSecretId)) throw new InvalidOperationException("SSH credential is not configured");
        var value = await vault.ResolveAsync(node.SshSecretId, "hub", "ssh", ct)
            ?? throw new UnauthorizedAccessException("Hub is not granted access to this SSH credential");
        const string marker = "HIVE_SSH_HOST_KEY_SHA256=";
        var newline = value.IndexOf('\n');
        if (!value.StartsWith(marker, StringComparison.Ordinal) || newline < 0)
            throw new InvalidOperationException("SSH secret must begin with HIVE_SSH_HOST_KEY_SHA256=<SHA256:...> followed by the key/password");
        var fingerprint = value[marker.Length..newline].Trim();
        if (!fingerprint.StartsWith("SHA256:", StringComparison.Ordinal) || fingerprint.Length < 20)
            throw new InvalidOperationException("Invalid SSH host key SHA256 fingerprint");
        return (value[(newline + 1)..].Trim(), fingerprint);
    }

    private static SshClient Connect(NodeEntity node, string credential, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(node.Host) || string.IsNullOrWhiteSpace(node.Username)) throw new InvalidOperationException("SSH host and username are required");
        var methods = credential.Contains("PRIVATE KEY", StringComparison.Ordinal)
            ? (IEnumerable<AuthenticationMethod>)[new PrivateKeyAuthenticationMethod(node.Username, new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(credential))))]
            : [new PasswordAuthenticationMethod(node.Username, credential)];
        var connection = new Renci.SshNet.ConnectionInfo(node.Host, node.Port, node.Username, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(15) };
        var client = new SshClient(connection);
        client.HostKeyReceived += (_, e) => e.CanTrust = string.Equals("SHA256:" + e.FingerPrintSHA256, fingerprint.TrimEnd('='), StringComparison.Ordinal);
        client.Connect(); return client;
    }

    private static void EnsureDirectory(SftpClient client, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || directory == "/" || client.Exists(directory)) return;
        EnsureDirectory(client, Path.GetDirectoryName(directory)!); client.CreateDirectory(directory);
    }

    private void AddExecution(Guid id, string nodeId, string command, string operation, string args, int timeout, DateTimeOffset started) =>
        db.Executions.Add(new ExecutionEntity { Id = id, TaskRunId = Guid.Empty, AgentId = "hub", NodeId = nodeId, Command = command,
            Operation = operation, ArgumentsJson = args, WorkingDirectory = ".", TimeoutSeconds = timeout,
            IdempotencyKey = Stable(command + id), Status = "leased", Attempt = 1, CreatedAt = started });

    private async Task CompleteAsync(ExecutionReport report, CancellationToken ct)
    {
        var execution = await db.Executions.FirstAsync(x => x.Id == report.ExecutionId, ct);
        execution.Status = "done"; execution.Stdout = report.Stdout; execution.Stderr = report.Stderr;
        execution.ExitCode = report.ExitCode; execution.CompletedAt = report.CompletedAt;
        execution.IdempotencyKey = report.IdempotencyKey;
        await db.SaveChangesAsync(ct);
    }

    private static void Check(ExecutionReport report) { if (report.ExitCode != 0) throw new IOException(report.Stderr); }
    private static string Stable(string value) => RuntimeGuards.StableHash(value);
    private static string Tail(string value) => value.Length <= 200_000 ? value : value[^200_000..];
    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
