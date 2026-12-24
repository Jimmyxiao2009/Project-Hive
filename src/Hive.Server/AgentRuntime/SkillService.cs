using Hive.Core;

namespace Hive.Server.AgentRuntime;

public sealed record SkillDocument(string Name, string Description, string Instructions);

/// <summary>File-based progressive disclosure. Only summaries enter every prompt; full skill loads on demand.</summary>
public sealed class SkillService
{
    private readonly Lazy<IReadOnlyList<SkillDocument>> _skills = new(Load);
    public IReadOnlyList<SkillDocument> All => _skills.Value;

    private static IReadOnlyList<SkillDocument> Load()
    {
        var directory = Environment.GetEnvironmentVariable("HIVE_SKILLS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.md", SearchOption.AllDirectories).Take(100).Select(path =>
        {
            var text = File.ReadAllText(path);
            var lines = text.Split('\n');
            var title = lines.FirstOrDefault()?.TrimStart('#', ' ') ?? Path.GetFileNameWithoutExtension(path);
            var description = lines.Skip(1).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? title;
            return new SkillDocument(Path.GetFileNameWithoutExtension(path), description, text);
        }).ToArray();
    }

    public string PromptSummary() => All.Count == 0 ? "" : "\n\n可用 Skills（按需调用 load_skill）:\n" +
        string.Join("\n", All.Select(s => $"- {s.Name}: {s.Description}"));
}

public sealed class LoadSkillTool(SkillService skills) : IHiveTool
{
    public ToolDefinition Definition => new("load_skill", "Load full instructions for an available skill by name.",
        """{"type":"object","required":["name"],"properties":{"name":{"type":"string"}},"additionalProperties":false}""", false);
    public Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(argumentsJson);
        var name = doc.RootElement.GetProperty("name").GetString() ?? "";
        return Task.FromResult(skills.All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))?.Instructions ?? "Skill not found");
    }
}
