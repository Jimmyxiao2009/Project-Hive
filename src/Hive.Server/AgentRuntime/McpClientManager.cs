using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text;
using Hive.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hive.Server.AgentRuntime;

public sealed record McpServerConfiguration(string Name, string Command, string[] Arguments, Dictionary<string, string>? Environment);
public sealed record McpToolInfo(string Server, string Name, string Description, string InputSchema);

/// <summary>Minimal MCP stdio client: initialize, tools/list and tools/call over newline-delimited JSON-RPC.</summary>
public sealed class McpClientManager : BackgroundService, IAsyncDisposable
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<McpClientManager> _logger;
    private readonly ConcurrentDictionary<string, McpConnection> _connections = new();
    public IReadOnlyList<McpToolInfo> Tools => _connections.Values.SelectMany(c => c.Tools).ToArray();

    public McpClientManager(IConfiguration configuration, ILogger<McpClientManager> logger)
    { _configuration = configuration; _logger = logger; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var servers = _configuration.GetSection("Hive:Mcp").Get<List<McpServerConfiguration>>() ?? [];
        await Task.WhenAll(servers.Select(server => ConnectAsync(server, stoppingToken)));
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private async Task ConnectAsync(McpServerConfiguration config, CancellationToken ct)
    {
        try
        {
            var connection = new McpConnection(config, _logger);
            await connection.InitializeAsync(ct);
            _connections[config.Name] = connection;
            _logger.LogInformation("MCP server {Server} exposed {Count} tools", config.Name, connection.Tools.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogError(ex, "MCP server {Server} failed to initialize", config.Name); }
    }

    public async Task<string> CallAsync(string server, string tool, JsonElement arguments, CancellationToken ct)
    {
        if (!_connections.TryGetValue(server, out var connection)) throw new InvalidOperationException("MCP server is not connected");
        return await connection.CallAsync(tool, arguments, ct);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        foreach (var connection in _connections.Values) await connection.DisposeAsync();
        _connections.Clear();
    }

    public async ValueTask DisposeAsync() { await StopAsync(CancellationToken.None); GC.SuppressFinalize(this); }

    private sealed class McpConnection : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StreamWriter _writer;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private int _nextId;
        private readonly Task _reader;
        private readonly string ServerName;
        public IReadOnlyList<McpToolInfo> Tools { get; private set; } = [];

        public McpConnection(McpServerConfiguration config, ILogger logger)
        {
            var psi = new ProcessStartInfo(config.Command) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in config.Arguments ?? []) psi.ArgumentList.Add(arg);
            if (config.Environment is not null) foreach (var (key, value) in config.Environment) psi.Environment[key] = value;
            _process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start MCP server");
            ServerName = config.Name;
            _writer = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            _reader = ReadLoopAsync();
            _ = Task.Run(async () => { while (await _process.StandardError.ReadLineAsync() is { } line) logger.LogDebug("MCP stderr: {Line}", line); });
        }

        public async Task InitializeAsync(CancellationToken ct)
        {
            var init = await RequestAsync("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "project-hive", version = "1.0.0" } }, ct);
            await NotifyAsync("notifications/initialized");
            var result = await RequestAsync("tools/list", new { }, ct);
            Tools = result.GetProperty("tools").EnumerateArray().Select(t => new McpToolInfo(ServerName, t.GetProperty("name").GetString()!,
                t.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                t.TryGetProperty("inputSchema", out var schema) ? schema.GetRawText() : "{\"type\":\"object\",\"properties\":{}}")).ToArray();
            _ = init.TryGetProperty("serverInfo", out _);
        }

        public async Task<string> CallAsync(string tool, JsonElement arguments, CancellationToken ct)
        {
            var result = await RequestAsync("tools/call", new { name = tool, arguments }, ct);
            if (result.TryGetProperty("isError", out var error) && error.GetBoolean()) throw new InvalidOperationException("MCP tool returned an error: " + result.GetRawText());
            return result.TryGetProperty("content", out var content) ? content.GetRawText() : result.GetRawText();
        }

        private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _nextId);
            var source = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = source;
            await _writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
            using var registration = ct.Register(() => source.TrySetCanceled(ct));
            return await source.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        }

        private async Task NotifyAsync(string method) => await _writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method }));

        private async Task ReadLoopAsync()
        {
            try
            {
                while (await _process.StandardOutput.ReadLineAsync() is { } line)
                {
                    using var doc = JsonDocument.Parse(line); var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var id) && _pending.TryRemove(id.GetInt32(), out var source))
                    {
                        if (root.TryGetProperty("error", out var error)) source.TrySetException(new InvalidOperationException(error.GetRawText()));
                        else source.TrySetResult(root.GetProperty("result").Clone());
                    }
                }
                foreach (var source in _pending.Values) source.TrySetException(new IOException("MCP server closed stdout"));
            }
            catch (Exception ex) { foreach (var source in _pending.Values) source.TrySetException(ex); }
        }

        public async ValueTask DisposeAsync()
        {
            try { if (!_process.HasExited) { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); } } catch { }
            _writer.Dispose(); _process.Dispose();
            try { await _reader; } catch { }
            GC.SuppressFinalize(this);
        }
    }
}

public sealed class McpInvokeTool(McpClientManager manager, McpToolInfo info, string publicName) : IHiveTool
{
    public ToolDefinition Definition => new(publicName, $"[MCP {info.Server}] {info.Description}", info.InputSchema, false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        return await manager.CallAsync(info.Server, info.Name, doc.RootElement.Clone(), ct);
    }
}
