using System.Text.Json;
using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;
using TaskStatus = Hive.Core.TaskStatus;

namespace Hive.Server.AgentRuntime;

public sealed class ToolRegistry
{
    private readonly Dictionary<string, IHiveTool> _tools;
    private readonly McpClientManager _mcp;
    public ToolRegistry(IEnumerable<IHiveTool> tools, McpClientManager mcp)
    {
        _mcp = mcp;
        _tools = tools.ToDictionary(x => x.Definition.Name);
    }

    private IEnumerable<KeyValuePair<string, IHiveTool>> AllTools()
    {
        foreach (var tool in _tools) yield return tool;
        foreach (var info in _mcp.Tools)
        {
            var name = "mcp_" + info.Server + "_" + info.Name;
            yield return new(name, new McpInvokeTool(_mcp, info, name));
        }
    }

    public IReadOnlyList<ToolDefinition> ForAgent(AgentDefinition agent, string? nodeId = null)
    {
        var map = AllTools().ToDictionary(x => x.Key, x => x.Value);
        return agent.AllowedTools.Where(name => name == "mcp:*" || map.ContainsKey(name)).SelectMany(name =>
        {
            var definitions = name == "mcp:*" ? map.Where(x => x.Key.StartsWith("mcp_", StringComparison.Ordinal)).Select(x => x.Value.Definition) : [map[name].Definition];
            return definitions;
        }).ToArray();
    }

    public IHiveTool Get(string name) => AllTools().FirstOrDefault(x => x.Key == name).Value
        ?? throw new InvalidOperationException($"Unknown tool: {name}");

    public bool IsAllowed(AgentDefinition agent, string name) =>
        (agent.AllowedTools.Contains(name) || (name.StartsWith("mcp_", StringComparison.Ordinal) && agent.AllowedTools.Contains("mcp:*"))) && GetOrDefault(name) is not null;

    private IHiveTool? GetOrDefault(string name) { try { return Get(name); } catch (InvalidOperationException) { return null; } }
}

public sealed class BlackboardQueryTool(BlackboardService board) : IHiveTool
{
    public ToolDefinition Definition => new("blackboard_query", "Query relevant task board and live node context. Returns only scoped state.",
        """{"type":"object","properties":{"taskId":{"type":"string"},"status":{"type":"string"}},"additionalProperties":false}""", false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        Guid? taskId = null;
        using (var doc = JsonDocument.Parse(argumentsJson))
            if (doc.RootElement.TryGetProperty("taskId", out var id) && Guid.TryParse(id.GetString(), out var parsed)) taskId = parsed;
        if (taskId.HasValue)
        {
            var task = await board.GetAsync(taskId.Value, ct);
            if (task is null || (task.AssigneeId != context.AgentId && task.CreatorId != context.AgentId && context.AgentId != "queen"))
                return "{\"error\":\"not found or outside task scope\"}";
            return JsonSerializer.Serialize(task);
        }
        return await board.RelevantContextAsync(context.AgentId, null, ct);
    }
}

public sealed class TaskCreateTool(BlackboardService board, HiveDbContext db) : IHiveTool
{
    public ToolDefinition Definition => new("task_create", "Create a structured task with dependencies and acceptance criteria.",
        """{"type":"object","required":["title","description"],"properties":{"title":{"type":"string"},"description":{"type":"string"},"assigneeId":{"type":"string"},"nodeId":{"type":"string"},"priority":{"type":"integer","minimum":0,"maximum":5},"acceptanceCriteria":{"type":"string"}},"additionalProperties":false}""", false);
    public Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        var request = argumentsJson.DeserializeOr<TaskCreate>(new TaskCreate("", ""));
        if (request.AssigneeId is not null && !db.Agents.Any(x => x.Id == request.AssigneeId && !x.IsTerminated))
            throw new InvalidOperationException("Unknown assignee");
        return board.CreateAsync(request, context.AgentId, ct).ContinueWith(t => JsonSerializer.Serialize(t.Result));
    }
}

public sealed class TaskUpdateTool(BlackboardService board) : IHiveTool
{
    public ToolDefinition Definition => new("task_update", "Update task state, checkpoint or assignment. Version is required for optimistic concurrency.",
        """{"type":"object","required":["id","version"],"properties":{"id":{"type":"string"},"version":{"type":"integer"},"status":{"type":"string","enum":["Pending","Working","Blocked","AwaitingApproval","Done","Cancelled"]},"checkpointJson":{"type":"string"},"nodeId":{"type":"string"},"assigneeId":{"type":"string"},"priority":{"type":"integer"}},"additionalProperties":false}""", false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("id", out var id) || !Guid.TryParse(id.GetString(), out var taskId)) throw new ArgumentException("Valid task id required");
        if (!root.TryGetProperty("version", out var ver)) throw new ArgumentException("Task version required");
        var status = root.TryGetProperty("status", out var s) && Enum.TryParse<TaskStatus>(s.GetString(), true, out var parsed) ? parsed : (TaskStatus?)null;
        var patch = new TaskPatch(status, root.TryGetProperty("assigneeId", out var a) ? a.GetString() : null,
            root.TryGetProperty("nodeId", out var n) ? n.GetString() : null,
            root.TryGetProperty("priority", out var p) ? p.GetInt32() : null,
            root.TryGetProperty("checkpointJson", out var c) ? c.GetString() : null);
        var task = await board.GetAsync(taskId, ct) ?? throw new KeyNotFoundException("Task not found");
        if (context.AgentId != "queen" && task.AssigneeId != context.AgentId) throw new UnauthorizedAccessException("Task is outside agent scope");
        return JsonSerializer.Serialize(await board.UpdateAsync(taskId, patch, ver.GetInt64(), context.AgentId, ct));
    }
}

public sealed class SendMessageTool(ChatService chat, HiveDbContext db) : IHiveTool
{
    public ToolDefinition Definition => new("send_message", "Send a natural collaboration message to a room, optionally mentioning another agent.",
        """{"type":"object","required":["roomId","content"],"properties":{"roomId":{"type":"string"},"content":{"type":"string"}},"additionalProperties":false}""", false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var room = doc.RootElement.GetProperty("roomId").GetString();
        if (!Guid.TryParse(room, out var roomId)) throw new ArgumentException("Invalid room id");
        var agent = await db.Agents.AsNoTracking().FirstAsync(x => x.Id == context.AgentId, ct);
        var message = await chat.SendAsync(roomId, agent.Id, agent.Name, doc.RootElement.GetProperty("content").GetString()!, null, ct);
        return JsonSerializer.Serialize(new { sent = message.Id });
    }
}

public sealed class ListNodeTool(DeviceService devices) : IHiveTool
{
    public ToolDefinition Definition => new("list_nodes", "List available execution nodes and capabilities.", "{\"type\":\"object\",\"properties\":{}}", false);
    public Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct) =>
        devices.ListAsync(ct).ContinueWith(t => JsonSerializer.Serialize(t.Result));
}

public sealed class SelectNodeTool(HiveDbContext db) : IHiveTool
{
    public ToolDefinition Definition => new("select_node", "Select execution node for the current agent/task only.",
        """{"type":"object","required":["nodeId"],"properties":{"nodeId":{"type":"string"}},"additionalProperties":false}""", false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var nodeId = doc.RootElement.GetProperty("nodeId").GetString()!;
        var node = await db.Nodes.AsNoTracking().FirstOrDefaultAsync(x => x.NodeId == nodeId && x.Status != NodeStatus.Offline, ct)
            ?? throw new InvalidOperationException("Node is unavailable");
        if (context.TaskId.HasValue)
        {
            var task = await db.Tasks.FirstAsync(x => x.Id == context.TaskId, ct);
            task.NodeId = nodeId; task.UpdatedAt = DateTimeOffset.UtcNow; task.Version++;
        }
        await db.SaveChangesAsync(ct);
        return JsonSerializer.Serialize(new { selected = nodeId });
    }
}

public sealed class MemoryTool(MemoryService memory) : IHiveTool
{
    public ToolDefinition Definition => new("memory", "Read or write your private persistent memory. Values never become shared automatically.",
        """{"type":"object","required":["action","key"],"properties":{"action":{"type":"string","enum":["get","set"]},"key":{"type":"string"},"value":{"type":"string"}},"additionalProperties":false}""", false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var action = doc.RootElement.GetProperty("action").GetString();
        var key = doc.RootElement.GetProperty("key").GetString()!;
        if (action == "get") return await memory.GetAsync(context.AgentId, key, ct);
        await memory.SetAsync(context.AgentId, key, doc.RootElement.GetProperty("value").GetString() ?? "", ct);
        return "{\"saved\":true}";
    }
}

public sealed class SpawnAgentTool(HiveDbContext db, AgentRunQueue queue) : IHiveTool
{
    public ToolDefinition Definition => new("spawn_agent", "Create a temporary sub-agent for a scoped task. It joins the current room and can be promoted later.",
        """{"type":"object","required":["name","role","task"],"properties":{"name":{"type":"string"},"role":{"type":"string"},"task":{"type":"string"}},"additionalProperties":false}""", false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var id = "sub-" + Guid.NewGuid().ToString("N")[..8];
        var parent = await db.Agents.FirstAsync(x => x.Id == context.AgentId, ct);
        db.Agents.Add(new AgentEntity { Id = id, Name = doc.RootElement.GetProperty("name").GetString()!, Role = doc.RootElement.GetProperty("role").GetString()!,
            Personality = "临时专项助手", SystemPrompt = $"你是 {parent.Name} 创建的临时 SubAgent。只执行明确范围的专项任务，完成后在工作群汇报。",
            ModelProfileId = parent.ModelProfileId, AllowedToolsJson = parent.AllowedToolsJson, IsResident = false, SubscribedToGeneral = false });
        await db.SaveChangesAsync(ct);
        queue.Enqueue(new AgentRunRequest(id, context.RoomId, null, doc.RootElement.GetProperty("task").GetString()!));
        return JsonSerializer.Serialize(new { agentId = id });
    }
}

public abstract class BaseDeviceTool
{
    protected static string ResolvePath(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var path = doc.RootElement.GetProperty("path").GetString()!;
        if (!RuntimeGuards.IsSafeNodePath(path)) throw new ArgumentException("Unsafe path");
        return path;
    }
}

public sealed class BashTool(HiveDbContext db, IDeviceExecutor local, NodeDeviceService device) : BaseDeviceTool, IHiveTool
{
    public ToolDefinition Definition => new("bash", "Execute a shell command on the selected Node. Hub-local commands are recorded with execution IDs.",
        """{"type":"object","required":["command"],"properties":{"command":{"type":"string"},"timeoutSeconds":{"type":"integer","minimum":1,"maximum":3600}},"additionalProperties":false}""", true);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var command = doc.RootElement.GetProperty("command").GetString()!;
        var timeout = doc.RootElement.TryGetProperty("timeoutSeconds", out var t) ? Math.Clamp(t.GetInt32(), 1, 3600) : 120;
        string? taskNode = context.TaskId.HasValue
            ? await db.Tasks.AsNoTracking().Where(x => x.Id == context.TaskId).Select(x => x.NodeId).FirstOrDefaultAsync(ct)
            : null;
        var nodeId = context.NodeId ?? taskNode ?? "hub";
        if (nodeId == "hub")
        {
            var executionId = Guid.NewGuid();
            var report = await local.ExecuteAsync(new ExecutionClaim(executionId, Guid.NewGuid(), context.AgentId, "hub", command,
                Environment.CurrentDirectory, timeout, RuntimeGuards.StableHash(command + executionId), 1, null), ct);
            db.Executions.Add(new ExecutionEntity { Id = executionId, TaskRunId = Guid.NewGuid(), AgentId = context.AgentId,
                NodeId = "hub", Command = command, WorkingDirectory = Environment.CurrentDirectory, TimeoutSeconds = timeout,
                IdempotencyKey = report.IdempotencyKey, Attempt = 1, Status = "done", Stdout = report.Stdout, Stderr = report.Stderr,
                ExitCode = report.ExitCode, CompletedAt = report.CompletedAt, CreatedAt = report.StartedAt });
            await db.SaveChangesAsync(ct);
            return JsonSerializer.Serialize(report);
        }
        var result = await device.ExecuteCommandAsync(nodeId, command, ".", timeout, ct);
        return JsonSerializer.Serialize(result);
    }
}

public sealed class ReadFileTool(NodeDeviceService device) : BaseDeviceTool, IHiveTool
{
    public ToolDefinition Definition => new("read_file", "Read a UTF-8 file from the selected Node workspace.",
        """{"type":"object","required":["path"],"properties":{"path":{"type":"string"}},"additionalProperties":false}""", false);
    public Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct) => device.ReadAsync(context.NodeId ?? "hub", ResolvePath(argumentsJson), ct);
}

public sealed class WriteFileTool(NodeDeviceService device) : BaseDeviceTool, IHiveTool
{
    public ToolDefinition Definition => new("write_file", "Write a UTF-8 file on the selected Node workspace.",
        """{"type":"object","required":["path","content"],"properties":{"path":{"type":"string"},"content":{"type":"string"}},"additionalProperties":false}""", true);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        await device.WriteAsync(context.NodeId ?? "hub", ResolvePath(argumentsJson), doc.RootElement.GetProperty("content").GetString() ?? "", ct);
        return "{\"written\":true}";
    }
}

public sealed class EditFileTool(NodeDeviceService device) : BaseDeviceTool, IHiveTool
{
    public ToolDefinition Definition => new("edit_file", "Replace an exact unique string in a file.",
        """{"type":"object","required":["path","oldText","newText"],"properties":{"path":{"type":"string"},"oldText":{"type":"string"},"newText":{"type":"string"}},"additionalProperties":false}""", true);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var path = ResolvePath(argumentsJson);
        var content = await device.ReadAsync(context.NodeId ?? "hub", path, ct);
        var oldText = doc.RootElement.GetProperty("oldText").GetString() ?? throw new ArgumentException("oldText required");
        if (content.IndexOf(oldText, StringComparison.Ordinal) < 0 || content.IndexOf(oldText, content.IndexOf(oldText, StringComparison.Ordinal) + 1, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException("oldText must exist exactly once");
        await device.WriteAsync(context.NodeId ?? "hub", path, content.Replace(oldText, doc.RootElement.GetProperty("newText").GetString() ?? "", StringComparison.Ordinal), ct);
        return "{\"edited\":true}";
    }
}

public sealed class ListFilesTool(NodeDeviceService device) : BaseDeviceTool, IHiveTool
{
    public ToolDefinition Definition => new("list_files", "List files and directories on the selected Node.",
        """{"type":"object","required":["path"],"properties":{"path":{"type":"string"}},"additionalProperties":false}""", false);
    public Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct) => device.ListAsync(context.NodeId ?? "hub", ResolvePath(argumentsJson), ct);
}

public sealed class UploadTool(NodeDeviceService device) : BaseDeviceTool, IHiveTool
{
    public ToolDefinition Definition => new("upload_file", "Upload base64 content to selected Node workspace (max 1 MiB).",
        """{"type":"object","required":["path","contentBase64"],"properties":{"path":{"type":"string"},"contentBase64":{"type":"string"}},"additionalProperties":false}""", true);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var bytes = Convert.FromBase64String(doc.RootElement.GetProperty("contentBase64").GetString()!);
        if (bytes.Length > 1024 * 1024) throw new ArgumentException("Maximum inline upload is 1 MiB");
        await device.UploadAsync(context.NodeId ?? "hub", ResolvePath(argumentsJson), bytes, ct);
        return "{\"uploaded\":true}";
    }
}

public sealed class DownloadTool(NodeDeviceService device) : BaseDeviceTool, IHiveTool
{
    public ToolDefinition Definition => new("download_file", "Download a Node workspace file as base64 (max 1 MiB inline).",
        """{"type":"object","required":["path"],"properties":{"path":{"type":"string"}},"additionalProperties":false}""", false);
    public async Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct)
    {
        var bytes = await device.DownloadAsync(context.NodeId ?? "hub", ResolvePath(argumentsJson), ct);
        if (bytes.Length > 1024 * 1024) throw new ArgumentException("Use artifact API for files larger than 1 MiB");
        return JsonSerializer.Serialize(new { contentBase64 = Convert.ToBase64String(bytes) });
    }
}
