using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hive.Core;

public sealed record HiveEvent(Guid EventId, string Type, Guid AggregateId, long Version,
    DateTimeOffset OccurredAt, JsonElement Payload);

public enum TaskStatus { Pending, Working, Blocked, AwaitingApproval, Done, Cancelled }
public enum NodeStatus { Offline, Online, Busy, Draining }
public enum AgentRunStatus { Queued, Running, WaitingNode, AwaitingApproval, Paused, Completed, Failed, Cancelled }
public enum MessageKind { Text, Tool, System, File }
public enum ModelProvider { OpenAI, Anthropic, OpenAiCompatible }
public enum TriggerKind { Cron, Interval, Event }

public sealed record NodeDescriptor(string NodeId, string Name, string Os, string Arch,
    IReadOnlyList<string> Capabilities, NodeStatus Status);

public sealed record ChatMessage(Guid Id, Guid RoomId, string SenderId, string SenderName,
    MessageKind Kind, string Content, Guid? ReplyToId, IReadOnlyList<string> Mentions,
    DateTimeOffset CreatedAt, Guid? StreamId = null);

public sealed record TaskItem(Guid Id, string Title, string Description, string CreatorId,
    string? AssigneeId, string? NodeId, TaskStatus Status, int Priority,
    IReadOnlyList<Guid> Dependencies, string? CheckpointJson, IReadOnlyList<string> Artifacts,
    string? AcceptanceCriteria, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, long Version);

public sealed record AgentDefinition(string Id, string Name, string Role, string Personality,
    string SystemPrompt, string ModelProfileId, IReadOnlyList<string> AllowedTools,
    string PrivateMemoryPath, bool IsResident, bool SubscribedToGeneral = true);

public sealed record ModelProfile(string Id, string Name, ModelProvider Provider, string BaseUrl,
    string Model, string? ApiKeySecretId, double Temperature, int MaxTokens,
    string? ReasoningEffort, decimal BudgetUsd);

public sealed record ToolPermission(string ToolName, string Scope, bool RequiresApproval,
    IReadOnlyList<string> AllowedNodeIds);

public sealed record SecretRef(string Id);

public sealed record ChatSend(Guid RoomId, string Content, Guid? ReplyToId = null);
public sealed record TaskCreate(string Title, string Description, string? AssigneeId = null,
    string? NodeId = null, int Priority = 2, IReadOnlyList<Guid>? Dependencies = null,
    string? AcceptanceCriteria = null);
public sealed record TaskPatch(TaskStatus? Status = null, string? AssigneeId = null,
    string? NodeId = null, int? Priority = null, string? CheckpointJson = null);

public sealed record NodeRegister(string NodeId, string Name, string Os, string Arch,
    string AgentVersion, IReadOnlyList<string> Capabilities, string? EnrollmentToken = null);
public sealed record NodeHeartbeat(string NodeId, NodeStatus Status, double CpuPercent,
    long MemoryTotalBytes, long MemoryFreeBytes, long DiskFreeBytes, string? CurrentExecutionId);
public sealed record ExecutionClaim(Guid ExecutionId, Guid TaskRunId, string AgentId,
    string NodeId, string Command, string WorkingDirectory, int TimeoutSeconds,
    string IdempotencyKey, int Attempt, string? CheckpointJson, string LeaseToken = "",
    string Operation = "bash", string ArgumentsJson = "{}");
public sealed record ExecutionReport(Guid ExecutionId, string IdempotencyKey, int Attempt,
    int ExitCode, string Stdout, string Stderr, bool TimedOut, bool Cancelled,
    DateTimeOffset StartedAt, DateTimeOffset CompletedAt, string? CheckpointJson);
public sealed record FileTransferRequest(string NodeId, string Path, long? Offset = null, long? Length = null);

public sealed record ToolDefinition(string Name, string Description, string ParametersJson, bool RequiresApproval);
public sealed record ToolCall(string Id, string Name, string ArgumentsJson);
public sealed record ModelMessage(string Role, string? Content, IReadOnlyList<ToolCall>? ToolCalls = null,
    string? ToolCallId = null);
public sealed record ModelRequest(IReadOnlyList<ModelMessage> Messages, IReadOnlyList<ToolDefinition> Tools,
    bool Stream, int? MaxTokens = null);
public sealed record ModelChunk(string Kind, string Text, ToolCall? ToolCall = null,
    int? InputTokens = null, int? OutputTokens = null, string? FinishReason = null);
public sealed record ModelResponse(string Content, IReadOnlyList<ToolCall> ToolCalls,
    int InputTokens, int OutputTokens, string? FinishReason);

public interface IModelProvider
{
    string Name { get; }
    IAsyncEnumerable<ModelChunk> StreamAsync(ModelProfile profile, string apiKey,
        ModelRequest request, CancellationToken ct);
}

public interface IHiveTool
{
    ToolDefinition Definition { get; }
    Task<string> InvokeAsync(ToolContext context, string argumentsJson, CancellationToken ct);
}

public sealed record ToolContext(string AgentId, Guid RoomId, Guid? TaskId, string? NodeId,
    CancellationToken CancellationToken);

public sealed record AgentRunRequest(string AgentId, Guid RoomId, Guid? TriggerMessageId,
    string Input, Guid? TaskId = null);
