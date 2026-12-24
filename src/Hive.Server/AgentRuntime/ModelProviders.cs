using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hive.Core;

namespace Hive.Server.AgentRuntime;

public sealed class ModelProviderFactory(IEnumerable<IModelProvider> providers) : IModelProvider
{
    private readonly IReadOnlyDictionary<string, IModelProvider> _map = providers.ToDictionary(x => x.Name);
    public string Name => "factory";
    public IModelProvider Resolve(ModelProfile profile) => _map[profile.Provider switch
    {
        ModelProvider.Anthropic => "anthropic",
        _ => profile.Provider == ModelProvider.OpenAI ? "openai" : "openai-compatible"
    }];
    public IAsyncEnumerable<ModelChunk> StreamAsync(ModelProfile profile, string apiKey, ModelRequest request, CancellationToken ct) =>
        Resolve(profile).StreamAsync(profile, apiKey, request, ct);
}

public class OpenAiCompatibleProvider(HttpClient http, ILogger<OpenAiCompatibleProvider> logger) : IModelProvider
{
    public string Name => "openai-compatible";
    public virtual async IAsyncEnumerable<ModelChunk> StreamAsync(ModelProfile profile, string apiKey,
        ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = new
        {
            model = profile.Model, messages = request.Messages.Select(ToOpenAiMessage), stream = request.Stream,
            stream_options = new { include_usage = true }, max_tokens = request.MaxTokens ?? profile.MaxTokens,
            temperature = profile.ReasoningEffort is null ? profile.Temperature : (double?)null,
            reasoning_effort = profile.ReasoningEffort,
            tools = request.Tools.Select(t => new { type = "function", function = new { name = t.Name, description = t.Description, parameters = JsonSerializer.Deserialize<JsonElement>(t.ParametersJson) } }).ToArray()
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(profile.BaseUrl, "chat/completions"));
        req.Headers.Authorization = new("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            logger.LogError("Model endpoint returned {Status}: {Error}", response.StatusCode, Redact(error, apiKey));
            throw new HttpRequestException($"Model endpoint returned {(int)response.StatusCode}", null, response.StatusCode);
        }
        if (!request.Stream)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var message = root.GetProperty("choices")[0].GetProperty("message");
            var calls = ParseCompleteCalls(message);
            var usage = root.TryGetProperty("usage", out var u) ? u : default;
            yield return new("done", message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "",
                ToolCall: null, InputTokens: TokenCount(usage, "prompt_tokens"), OutputTokens: TokenCount(usage, "completion_tokens"),
                FinishReason: root.GetProperty("choices")[0].TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null);
            foreach (var call in calls) yield return new("tool_call", "", call);
            yield break;
        }
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var partials = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':')) continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") yield break;
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out _)) throw new HttpRequestException("Provider stream returned an error");
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                if (root.TryGetProperty("usage", out var usageOnly))
                    yield return new("usage", "", InputTokens: TokenCount(usageOnly, "prompt_tokens"), OutputTokens: TokenCount(usageOnly, "completion_tokens"));
                continue;
            }
            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta))
            {
                if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    yield return new("text", content.GetString() ?? "");
                if (delta.TryGetProperty("tool_calls", out var calls))
                    foreach (var call in calls.EnumerateArray())
                    {
                        var index = call.GetProperty("index").GetInt32();
                        if (!partials.TryGetValue(index, out var partial)) partial = ("", "", new());
                        if (call.TryGetProperty("id", out var callId) && callId.ValueKind == JsonValueKind.String) partial.Id = callId.GetString()!;
                        if (call.TryGetProperty("function", out var fn))
                        {
                            if (fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) partial.Name += name.GetString();
                            if (fn.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String) partial.Args.Append(args.GetString());
                        }
                        partials[index] = partial;
                    }
            }
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
            {
                foreach (var (_, partial) in partials.OrderBy(x => x.Key))
                    yield return new("tool_call", "", new ToolCall(partial.Id, partial.Name, partial.Args.ToString()));
                partials.Clear();
            }
        }
    }

    internal static string Endpoint(string baseUrl, string path) => baseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
    private static object ToOpenAiMessage(ModelMessage m)
    {
        var map = new Dictionary<string, object?> { ["role"] = m.Role, ["content"] = m.Content };
        if (m.ToolCalls is { Count: > 0 })
            map["tool_calls"] = m.ToolCalls.Select(c => new { id = c.Id, type = "function", function = new { name = c.Name, arguments = c.ArgumentsJson } }).ToArray();
        if (m.ToolCallId is not null) map["tool_call_id"] = m.ToolCallId;
        return map;
    }

    private static ToolCall[] ParseCompleteCalls(JsonElement message)
    {
        if (!message.TryGetProperty("tool_calls", out var calls)) return [];
        return calls.EnumerateArray().Select(c => new ToolCall(c.GetProperty("id").GetString()!,
            c.GetProperty("function").GetProperty("name").GetString()!,
            c.GetProperty("function").GetProperty("arguments").GetString() ?? "{}")).ToArray();
    }

    private static int TokenCount(JsonElement usage, string name) => usage.ValueKind == JsonValueKind.Object &&
        usage.TryGetProperty(name, out var token) && token.ValueKind == JsonValueKind.Number ? token.GetInt32() : 0;

    internal static string Redact(string value, string secret) => string.IsNullOrEmpty(secret) ? value : value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
}

public sealed class OpenAIProvider(HttpClient http, ILogger<OpenAiCompatibleProvider> logger)
    : OpenAiCompatibleProvider(http, logger), IModelProvider
{
    public new string Name => "openai";
}

public sealed class AnthropicProvider(HttpClient http, ILogger<AnthropicProvider> logger) : IModelProvider
{
    public string Name => "anthropic";
    public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelProfile profile, string apiKey,
        ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var system = string.Join("\n", request.Messages.Where(m => m.Role == "system").Select(m => m.Content));
        var messages = request.Messages.Where(m => m.Role != "system").Select(m =>
        {
            if (m.ToolCalls is { Count: > 0 }) return (object)new { role = m.Role, content = m.ToolCalls.Select(c => new { type = "tool_use", id = c.Id, name = c.Name, input = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(c.ArgumentsJson) ? "{}" : c.ArgumentsJson) }) };
            if (m.ToolCallId is not null) return new { role = m.Role, content = new[] { new { type = "tool_result", tool_use_id = m.ToolCallId, content = m.Content } } };
            return new { role = m.Role, content = m.Content };
        }).ToArray();
        var payload = new
        {
            model = profile.Model, system, messages, stream = request.Stream, max_tokens = request.MaxTokens ?? profile.MaxTokens,
            temperature = profile.Temperature,
            tools = request.Tools.Select(t => new { name = t.Name, description = t.Description, input_schema = JsonSerializer.Deserialize<JsonElement>(t.ParametersJson) }).ToArray()
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, OpenAiCompatibleProvider.Endpoint(profile.BaseUrl, "messages"));
        req.Headers.Add("x-api-key", apiKey); req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            logger.LogError("Anthropic endpoint returned {Status}: {Error}", response.StatusCode, OpenAiCompatibleProvider.Redact(error, apiKey));
            throw new HttpRequestException($"Model endpoint returned {(int)response.StatusCode}", null, response.StatusCode);
        }
        if (!request.Stream)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var text = new StringBuilder(); var calls = new List<ToolCall>();
            foreach (var block in doc.RootElement.GetProperty("content").EnumerateArray())
                if (block.GetProperty("type").GetString() == "text") text.Append(block.GetProperty("text").GetString());
                else if (block.GetProperty("type").GetString() == "tool_use") calls.Add(new(block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!, block.GetProperty("input").GetRawText()));
            yield return new("text", text.ToString());
            foreach (var call in calls) yield return new("tool_call", "", call);
            yield return new("usage", "", InputTokens: Tokens(doc.RootElement), OutputTokens: OutTokens(doc.RootElement));
            yield break;
        }
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? eventName = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal)) eventName = line[6..].Trim();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line[5..].Trim());
            var root = doc.RootElement;
            switch (eventName)
            {
                case "content_block_start" when root.TryGetProperty("content_block", out var block) && block.GetProperty("type").GetString() == "tool_use":
                    yield return new("tool_call", "", new ToolCall(block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!, ""));
                    break;
                case "content_block_delta" when root.TryGetProperty("delta", out var delta):
                    if (delta.TryGetProperty("text", out var text)) yield return new("text", text.GetString() ?? "");
                    if (delta.TryGetProperty("partial_json", out var json)) yield return new("tool_args", json.GetString() ?? "");
                    break;
                case "message_delta" when root.TryGetProperty("usage", out var usage):
                    yield return new("usage", "", OutputTokens: OutTokens(usage)); break;
                case "message_start" when root.TryGetProperty("message", out var message):
                    yield return new("usage", "", InputTokens: Tokens(message)); break;
                case "error": throw new HttpRequestException("Anthropic stream returned an error");
            }
            eventName = null;
        }
    }
    private static int Tokens(JsonElement root) => root.TryGetProperty("usage", out var u) && u.TryGetProperty("input_tokens", out var t) ? t.GetInt32() : 0;
    private static int OutTokens(JsonElement root) => root.TryGetProperty("output_tokens", out var t) ? t.GetInt32() : 0;
}
