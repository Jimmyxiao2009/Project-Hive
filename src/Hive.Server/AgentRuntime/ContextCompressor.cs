using Hive.Core;

namespace Hive.Server.AgentRuntime;

/// <summary>Deterministic compression: preserve system instructions and the newest tool/user turns.</summary>
public static class ContextCompressor
{
    public static List<ModelMessage> Compress(List<ModelMessage> messages, int maxEstimatedTokens = 24_000)
    {
        var result = messages.ToList();
        var removed = 0;
        while (Estimate(result) > maxEstimatedTokens && result.Count > 2)
        {
            var index = result.FindIndex(m => m.Role != "system");
            if (index < 0) break;
            result.RemoveAt(index);
            removed++;
        }
        if (removed > 0)
            result.Insert(1, new ModelMessage("system", $"[上下文已压缩：移除了较早的 {removed} 条消息。结构化任务状态以 Blackboard 为准。]"));
        return result;
    }

    public static int Estimate(IEnumerable<ModelMessage> messages) =>
        messages.Sum(m => ((m.Content?.Length ?? 0) + (m.ToolCalls?.Sum(c => c.ArgumentsJson.Length + c.Name.Length) ?? 0)) / 3);
}
