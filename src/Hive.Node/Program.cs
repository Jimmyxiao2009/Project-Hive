using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hive.Core;
using Hive.Node;

var config = NodeConfig.Load(args);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
await using var store = new SpoolStore(config.DataDirectory);
await using var client = new NodeClient(config, store);
await client.RunAsync(cancellation.Token);

namespace Hive.Node
{
    public sealed class NodeConfig
    {
        public string HubUrl { get; set; } = "http://localhost:5080";
        public string NodeId { get; set; } = Environment.MachineName.ToLowerInvariant();
        public string Name { get; set; } = Environment.MachineName;
        public string DataDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hive-node");
        public string Workspace { get; set; } = Directory.GetCurrentDirectory();
        public int MaxParallel { get; set; } = 2;
        public string[] Capabilities { get; set; } = ["bash", "files", "http"];
        public string EnrollmentToken { get; set; } = Environment.GetEnvironmentVariable("HIVE_NODE_ENROLLMENT_TOKEN") ?? "";
        public static NodeConfig Load(string[] args)
        {
            NodeConfig? config = null;
            var path = args.FirstOrDefault(a => a.StartsWith("--config="))?[9..];
            if (path is not null && File.Exists(path)) config = JsonSerializer.Deserialize<NodeConfig>(File.ReadAllText(path), JsonOptions);
            config ??= new NodeConfig();
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith("--hub=", StringComparison.Ordinal)) config.HubUrl = args[i][6..];
                if (args[i].StartsWith("--id=", StringComparison.Ordinal)) config.NodeId = args[i][5..];
                if (args[i].StartsWith("--workspace=", StringComparison.Ordinal)) config.Workspace = args[i][12..];
                if (args[i].StartsWith("--data=", StringComparison.Ordinal)) config.DataDirectory = args[i][7..];
            }
            config.Workspace = Path.GetFullPath(config.Workspace);
            Directory.CreateDirectory(config.Workspace); Directory.CreateDirectory(config.DataDirectory);
            return config;
        }
        public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    }

    public sealed class NodeClient : IAsyncDisposable
    {
        private readonly NodeConfig _config;
        private readonly SpoolStore _spool;
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _slots;
        private string? _token;
        private string? _activeExecution;

        public NodeClient(NodeConfig config, SpoolStore spool)
        {
            _config = config; _spool = spool; _slots = new SemaphoreSlim(config.MaxParallel);
            _http = new HttpClient { BaseAddress = new Uri(config.HubUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
        }

        public async Task RunAsync(CancellationToken ct)
        {
            await _spool.FlushPendingAsync(this, ct);
            while (!ct.IsCancellationRequested)
            {
                CancellationTokenSource? heartbeatStop = null;
                try
                {
                    await EnsureRegisteredAsync(ct);
                    heartbeatStop = new CancellationTokenSource();
                    _ = HeartbeatLoopAsync(heartbeatStop.Token);
                    await PollLoopAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    heartbeatStop?.Cancel();
                    Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] 连接中断：{ex.Message}；本地结果已保留，等待重连…");
                    _activeExecution = null;
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
            }
            Console.WriteLine("Node 已停止。");
        }

        private async Task EnsureRegisteredAsync(CancellationToken ct)
        {
            var statePath = Path.Combine(_config.DataDirectory, "node.json");
            if (_token is null && File.Exists(statePath))
            {
                var state = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(statePath, ct), NodeConfig.JsonOptions);
                if (state?.TryGetValue("token", out var token) == true) _token = token;
            }
            if (_token is not null)
            {
                using var response = await _http.PostAsJsonAsync("api/node/v1/heartbeat", Heartbeat(), ct);
                if (response.IsSuccessStatusCode) return;
            }
            var request = new NodeRegister(_config.NodeId, _config.Name, RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString(), "1.0.0", _config.Capabilities, _config.EnrollmentToken);
            using var registered = await _http.PostAsJsonAsync("api/node/v1/register", request, ct);
            registered.EnsureSuccessStatusCode();
            var result = await registered.Content.ReadFromJsonAsync<RegisterResult>(NodeConfig.JsonOptions, ct) ?? throw new InvalidOperationException("Empty registration response");
            _token = result.Token;
            _http.DefaultRequestHeaders.Remove("X-Hive-Node-Token");
            _http.DefaultRequestHeaders.Add("X-Hive-Node-Token", _token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { nodeId = _config.NodeId, token = _token }, NodeConfig.JsonOptions), ct);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                var configPath = Path.Combine(_config.DataDirectory, "node.json");
                File.SetUnixFileMode(configPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            Console.WriteLine($"已注册 Node {_config.NodeId} → {_config.HubUrl}，工作目录 {_config.Workspace}");
        }

        private async Task HeartbeatLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                _http.Timeout = TimeSpan.FromSeconds(5);
                using var response = await _http.PostAsJsonAsync("api/node/v1/heartbeat", Heartbeat(), ct);
                response.EnsureSuccessStatusCode();
                await Task.Delay(10_000, ct);
            }
        }

        private async Task PollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                using var response = await _http.PostAsJsonAsync("api/node/v1/claim", new { nodeId = _config.NodeId }, ct);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == System.Net.HttpStatusCode.NoContent) { await Task.Delay(750, ct); continue; }
                var claim = await response.Content.ReadFromJsonAsync<ExecutionClaim>(NodeConfig.JsonOptions, ct) ?? throw new InvalidOperationException("Invalid execution claim");
                _ = ExecuteTrackedAsync(claim, ct);
                await Task.Delay(100, ct);
            }
        }

        private async Task ExecuteTrackedAsync(ExecutionClaim claim, CancellationToken ct)
        {
            await _slots.WaitAsync(ct);
            try
            {
                if (await _spool.ExistsAsync(claim.IdempotencyKey))
                {
                    var replay = await _spool.ReadAsync(claim.IdempotencyKey);
                    if (replay is not null) await ReportAsync(replay, ct);
                    return;
                }
                _activeExecution = claim.ExecutionId.ToString();
                using var leaseStop = new CancellationTokenSource();
                var renew = RenewLeaseLoopAsync(claim, leaseStop.Token);
                var report = await ShellRunner.RunAsync(claim, _config.Workspace, ReportOutputAsync, ct);
                leaseStop.Cancel();
                try { await renew; } catch (OperationCanceledException) { }
                await _spool.SaveAsync(report);
                await ReportAsync(report, ct);
            }
            finally { _activeExecution = null; _slots.Release(); }
        }

        private async Task RenewLeaseLoopAsync(ExecutionClaim claim, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(20_000, ct);
                using var response = await _http.PostAsJsonAsync("api/node/v1/lease/renew", new { nodeId = _config.NodeId, executionId = claim.ExecutionId, leaseToken = CurrentLease(claim) }, ct);
                response.EnsureSuccessStatusCode();
            }
        }

        private string CurrentLease(ExecutionClaim claim) => claim.LeaseToken;

        public Task ReportOutputAsync(Guid executionId, string stdout, string stderr, CancellationToken ct) =>
            _http.PostAsJsonAsync("api/node/v1/output", new { nodeId = _config.NodeId, executionId, stdout, stderr }, ct);

        public async Task ReportAsync(ExecutionReport report, CancellationToken ct)
        {
            if (_token is null) return;
            _http.DefaultRequestHeaders.Remove("X-Hive-Node-Token");
            _http.DefaultRequestHeaders.Add("X-Hive-Node-Token", _token);
            using var response = await _http.PostAsJsonAsync("api/node/v1/report", report, ct);
            if (response.IsSuccessStatusCode) { await _spool.DeleteAsync(report); Console.WriteLine($"[完成] {report.ExecutionId} exit={report.ExitCode}"); }
            else Console.WriteLine($"[结果待同步] HTTP {(int)response.StatusCode}，保留本地 spool");
        }

        private NodeHeartbeat Heartbeat() => new(_config.NodeId, NodeStatus.Online, Cpu(), TotalMemory(), FreeMemory(), DiskFree(), _activeExecution);
        private static long TotalMemory() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        private static long FreeMemory() => TotalMemory() - GC.GetTotalMemory(false);
        private static double Cpu() => Environment.ProcessorCount > 0 ? Math.Round(100.0 / Environment.ProcessorCount, 1) : 0;
        private static long DiskFree() { try { return new DriveInfo(Path.GetPathRoot(Directory.GetCurrentDirectory()) ?? "/").AvailableFreeSpace; } catch { return 0; } }

        public async ValueTask DisposeAsync() { _http.Dispose(); await _spool.DisposeAsync(); GC.SuppressFinalize(this); }
    }

    public sealed record RegisterResult(string Token);
}
