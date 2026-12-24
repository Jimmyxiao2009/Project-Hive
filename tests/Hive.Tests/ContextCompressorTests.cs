using Hive.Core;
using Hive.Server.AgentRuntime;
using Xunit;

namespace Hive.Tests;

public class ContextCompressorTests
{
    [Fact]
    public void PreservesSystemAndRecentTurns()
    {
        var messages = new List<ModelMessage> { new("system", "rules"), new("user", new string('x', 3000)), new("assistant", "old"), new("user", "recent important") };
        var compressed = ContextCompressor.Compress(messages, 100);
        Assert.Equal("rules", compressed[0].Content);
        Assert.Contains(compressed, m => m.Content == "recent important");
        Assert.Contains(compressed, m => m.Content?.StartsWith("[上下文已压缩", StringComparison.Ordinal) == true);
        Assert.True(ContextCompressor.Estimate(compressed) < ContextCompressor.Estimate(messages));
    }
}
