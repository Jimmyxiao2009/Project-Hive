using System.Text.Json;
using System.Text;
using System.Collections.Concurrent;
using Hive.Core;
using Hive.Node;

namespace Hive.Node;

/// <summary>Crash-safe local spool. Completion is durable before the final Hub report.</summary>
public sealed class SpoolStore : IAsyncDisposable
{
    private readonly string _directory;
    private readonly ConcurrentDictionary<string, string> _leases = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    public SpoolStore(string dataDirectory)
    {
        _directory = Path.Combine(dataDirectory, "spool"); Directory.CreateDirectory(_directory);
    }
    public Task<bool> ExistsAsync(string key) => Task.FromResult(File.Exists(PathFor(key, ".done")));
        public async Task<ExecutionReport?> ReadAsync(string key) => File.Exists(PathFor(key, ".done"))
            ? JsonSerializer.Deserialize<ExecutionReport>(await File.ReadAllTextAsync(PathFor(key, ".done")), NodeConfig.JsonOptions) : null;
    public async Task SaveAsync(ExecutionReport report)
    {
        await _gate.WaitAsync();
        try
        {
            var tmp = PathFor(report.IdempotencyKey, ".tmp");
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(report, NodeConfig.JsonOptions));
            File.Move(tmp, PathFor(report.IdempotencyKey, ".done"), true);
        }
        finally { _gate.Release(); }
    }
    public async Task DeleteAsync(ExecutionReport report)
    {
        await _gate.WaitAsync();
        try { File.Delete(PathFor(report.IdempotencyKey, ".done")); File.Delete(PathFor(report.IdempotencyKey, ".tmp")); _leases.TryRemove(report.IdempotencyKey, out _); }
        finally { _gate.Release(); }
    }
    public async Task FlushPendingAsync(NodeClient client, CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(_directory, "*.done"))
        {
            var report = JsonSerializer.Deserialize<ExecutionReport>(await File.ReadAllTextAsync(file, ct), NodeConfig.JsonOptions);
            if (report is not null) await client.ReportAsync(report, ct);
        }
    }
    private string PathFor(string key, string extension) => Path.Combine(_directory, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key))) + extension);
    public ValueTask DisposeAsync() { _gate.Dispose(); return ValueTask.CompletedTask; }
}
