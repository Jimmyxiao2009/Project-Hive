using System.Net;
using System.Text;
using Hive.Core;
using Hive.Server.AgentRuntime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hive.Tests;

public class ModelProviderTests
{
    [Fact]
    public async Task OpenAiCompatibleParsesStreamedTextAndToolCall()
    {
        var sse = """
            data: {"choices":[{"delta":{"content":"hello"}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-1","function":{"name":"list_nodes","arguments":"{\"x\":"}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"1}"}}]},"finish_reason":"tool_calls"}]}

            data: [DONE]

            """;
        using var http = new HttpClient(new FakeHandler(sse));
        var provider = new OpenAiCompatibleProvider(http, NullLogger<OpenAiCompatibleProvider>.Instance);
        var chunks = new List<ModelChunk>();
        await foreach (var chunk in provider.StreamAsync(Profile(), "test-key", Request(), CancellationToken.None)) chunks.Add(chunk);
        Assert.Equal("hello", chunks.Single(x => x.Kind == "text").Text);
        var call = Assert.Single(chunks, x => x.Kind == "tool_call");
        Assert.Equal("call-1", call.ToolCall!.Id); Assert.Equal("list_nodes", call.ToolCall.Name); Assert.Equal("{\"x\":1}", call.ToolCall.ArgumentsJson);
    }

    [Fact]
    public async Task AnthropicAggregatesToolUseAndUsage()
    {
        var sse = """
            event: message_start
            data: {"message":{"usage":{"input_tokens":12}}}

            event: content_block_start
            data: {"content_block":{"type":"tool_use","id":"tool-1","name":"blackboard_query"}}

            event: content_block_delta
            data: {"delta":{"partial_json":"{\"taskId\":"}}

            event: content_block_delta
            data: {"delta":{"partial_json":"\"abc\"}"}}

            event: message_delta
            data: {"usage":{"output_tokens":7}}

            """;
        using var http = new HttpClient(new FakeHandler(sse));
        var provider = new AnthropicProvider(http, NullLogger<AnthropicProvider>.Instance);
        var chunks = new List<ModelChunk>();
        await foreach (var chunk in provider.StreamAsync(Profile() with { Provider = ModelProvider.Anthropic }, "test-key", Request(), CancellationToken.None)) chunks.Add(chunk);
        Assert.Equal("", chunks.Single(x => x.Kind == "tool_call").ToolCall!.ArgumentsJson);
        Assert.Equal(["{\"taskId\":", "\"abc\"}"], chunks.Where(x => x.Kind == "tool_args").Select(x => x.Text));
        Assert.Equal(12, chunks.Single(x => x.InputTokens == 12).InputTokens);
        Assert.Equal(7, chunks.Single(x => x.OutputTokens == 7).OutputTokens);
    }

    [Fact]
    public async Task ProviderErrorsDoNotLeakApiKey()
    {
        using var http = new HttpClient(new FakeHandler("sk-super-secret", HttpStatusCode.Unauthorized));
        var provider = new OpenAiCompatibleProvider(http, NullLogger<OpenAiCompatibleProvider>.Instance);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(Profile(), "sk-super-secret", Request(), CancellationToken.None)) { }
        });
        Assert.DoesNotContain("sk-super-secret", ex.Message);
    }

    private static ModelProfile Profile() => new("default", "Test", ModelProvider.OpenAiCompatible, "https://provider.test/v1", "model", null, 0.2, 1000, null, 10);
    private static ModelRequest Request() => new([new ModelMessage("user", "hello")], [], true);

    private sealed class FakeHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });
    }
}
