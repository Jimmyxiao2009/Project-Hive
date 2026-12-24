using System.Text.Json;
using Hive.Core;
using TaskStatus = Hive.Core.TaskStatus;
using Microsoft.EntityFrameworkCore;

namespace Hive.Infrastructure;

public sealed class HiveDbContext(DbContextOptions<HiveDbContext> options) : DbContext(options)
{
    public DbSet<AgentEntity> Agents => Set<AgentEntity>();
    public DbSet<ModelProfileEntity> ModelProfiles => Set<ModelProfileEntity>();
    public DbSet<RoomEntity> Rooms => Set<RoomEntity>();
    public DbSet<MessageEntity> Messages => Set<MessageEntity>();
    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();
    public DbSet<NodeEntity> Nodes => Set<NodeEntity>();
    public DbSet<ExecutionEntity> Executions => Set<ExecutionEntity>();
    public DbSet<AgentRunEntity> AgentRuns => Set<AgentRunEntity>();
    public DbSet<HiveEventEntity> Events => Set<HiveEventEntity>();
    public DbSet<SecretEntity> Secrets => Set<SecretEntity>();
    public DbSet<SecretGrantEntity> SecretGrants => Set<SecretGrantEntity>();
    public DbSet<SecretAuditEntity> SecretAudits => Set<SecretAuditEntity>();
    public DbSet<MemoryEntity> Memories => Set<MemoryEntity>();
    public DbSet<AutomationEntity> Automations => Set<AutomationEntity>();
    public DbSet<AutomationFireEntity> AutomationFires => Set<AutomationFireEntity>();
    public DbSet<ToolPermissionEntity> ToolPermissions => Set<ToolPermissionEntity>();
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<RefreshTokenEntity> RefreshTokens => Set<RefreshTokenEntity>();
    public DbSet<SharedNoteEntity> Notes => Set<SharedNoteEntity>();
    public DbSet<ArtifactEntity> Artifacts => Set<ArtifactEntity>();
    public DbSet<ApprovalEntity> Approvals => Set<ApprovalEntity>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var dateTimeConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long>(
            value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
        var nullableDateTimeConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.UtcTicks : (long?)null,
            value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : (DateTimeOffset?)null);
        foreach (var entity in b.Model.GetEntityTypes())
        foreach (var property in entity.GetProperties())
        {
            if (property.ClrType == typeof(DateTimeOffset)) property.SetValueConverter(dateTimeConverter);
            else if (property.ClrType == typeof(DateTimeOffset?)) property.SetValueConverter(nullableDateTimeConverter);
        }
        b.Entity<AgentEntity>().HasIndex(x => x.Name).IsUnique();
        b.Entity<AgentEntity>().HasOne(x => x.ModelProfile).WithMany().HasForeignKey(x => x.ModelProfileId);
        b.Entity<RoomEntity>().HasIndex(x => x.Name).IsUnique();
        b.Entity<MessageEntity>().HasIndex(x => new { x.RoomId, x.CreatedAt });
        b.Entity<MessageEntity>().HasIndex(x => x.StreamId);
        b.Entity<TaskEntity>().HasIndex(x => new { x.Status, x.Priority });
        b.Entity<TaskEntity>().Property(x => x.DependenciesJson).HasDefaultValue("[]");
        b.Entity<TaskEntity>().Property(x => x.ArtifactsJson).HasDefaultValue("[]");
        b.Entity<TaskEntity>().Property(x => x.Version).IsConcurrencyToken();
        b.Entity<NodeEntity>().HasKey(x => x.NodeId);
        b.Entity<ExecutionEntity>().HasIndex(x => new { x.NodeId, x.Status });
        b.Entity<ExecutionEntity>().HasIndex(x => new { x.Id, x.Attempt });
        b.Entity<HiveEventEntity>().HasIndex(x => x.Published);
        b.Entity<HiveEventEntity>().HasKey(x => x.EventId);
        b.Entity<SecretGrantEntity>().HasKey(x => new { x.SecretId, x.PrincipalId, x.Purpose });
        b.Entity<MemoryEntity>().HasIndex(x => new { x.AgentId, x.Key }).IsUnique();
        b.Entity<AutomationFireEntity>().HasIndex(x => new { x.AutomationId, x.ScheduledFor }).IsUnique();
        b.Entity<UserEntity>().HasIndex(x => x.Username).IsUnique();
        b.Entity<RefreshTokenEntity>().HasKey(x => x.TokenHash);
        b.Entity<ToolPermissionEntity>().HasKey(x => new { x.AgentId, x.ToolName });
        b.Entity<ArtifactEntity>().HasIndex(x => x.TaskId);
        b.Entity<ApprovalEntity>().HasIndex(x => new { x.AgentId, x.ArgumentsHash, x.Status });
    }
}

public sealed class AgentEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string Personality { get; set; } = "";
    public string SystemPrompt { get; set; } = "";
    public string ModelProfileId { get; set; } = "";
    public ModelProfileEntity? ModelProfile { get; set; }
    public string AllowedToolsJson { get; set; } = "[]";
    public string PrivateMemoryPath { get; set; } = "";
    public bool IsResident { get; set; }
    public bool SubscribedToGeneral { get; set; } = true;
    public string? CurrentTaskId { get; set; }
    public string? CurrentRoomId { get; set; }
    public bool IsTerminated { get; set; }
}

public sealed class ModelProfileEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ModelProvider Provider { get; set; }
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string? ApiKeySecretId { get; set; }
    public double Temperature { get; set; }
    public int MaxTokens { get; set; } = 4096;
    public string? ReasoningEffort { get; set; }
    public decimal BudgetUsd { get; set; } = 10;
}

public sealed class RoomEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "group";
    public string MemberIdsJson { get; set; } = "[]";
    public string? Topic { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class MessageEntity
{
    public Guid Id { get; set; }
    public Guid RoomId { get; set; }
    public string SenderId { get; set; } = "";
    public string SenderName { get; set; } = "";
    public MessageKind Kind { get; set; }
    public string Content { get; set; } = "";
    public Guid? ReplyToId { get; set; }
    public string MentionsJson { get; set; } = "[]";
    public Guid? StreamId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class TaskEntity
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string CreatorId { get; set; } = "";
    public string? AssigneeId { get; set; }
    public string? NodeId { get; set; }
    public TaskStatus Status { get; set; }
    public int Priority { get; set; }
    public string DependenciesJson { get; set; } = "[]";
    public string? CheckpointJson { get; set; }
    public string ArtifactsJson { get; set; } = "[]";
    public string? AcceptanceCriteria { get; set; }
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class NodeEntity
{
    public string NodeId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Os { get; set; } = "";
    public string Arch { get; set; } = "";
    public string AgentVersion { get; set; } = "";
    public string CapabilitiesJson { get; set; } = "[]";
    public NodeStatus Status { get; set; }
    public double CpuPercent { get; set; }
    public long MemoryTotalBytes { get; set; }
    public long MemoryFreeBytes { get; set; }
    public long DiskFreeBytes { get; set; }
    public string? CurrentExecutionId { get; set; }
    public string TokenHash { get; set; } = "";
    public string Transport { get; set; } = "native";
    public string? Host { get; set; }
    public int Port { get; set; } = 22;
    public string? Username { get; set; }
    public string? SshSecretId { get; set; }
    public string Workspace { get; set; } = ".";
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
}

public sealed class ExecutionEntity
{
    public Guid Id { get; set; }
    public Guid TaskRunId { get; set; }
    public string AgentId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string Command { get; set; } = "";
    public string Operation { get; set; } = "bash";
    public string ArgumentsJson { get; set; } = "{}";
    public string WorkingDirectory { get; set; } = "";
    public int TimeoutSeconds { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public int Attempt { get; set; }
    public string Status { get; set; } = "pending";
    public string? Stdout { get; set; }
    public string? Stderr { get; set; }
    public int? ExitCode { get; set; }
    public string? CheckpointJson { get; set; }
    public string? LeaseToken { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class AgentRunEntity
{
    public Guid Id { get; set; }
    public string AgentId { get; set; } = "";
    public Guid RoomId { get; set; }
    public Guid? TriggerMessageId { get; set; }
    public Guid? TaskId { get; set; }
    public string Input { get; set; } = "";
    public AgentRunStatus Status { get; set; }
    public string? OutputMessageId { get; set; }
    public string? Error { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public decimal EstimatedCostUsd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class HiveEventEntity
{
    public Guid EventId { get; set; }
    public string Type { get; set; } = "";
    public Guid AggregateId { get; set; }
    public long Version { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string PayloadJson { get; set; } = "null";
    public bool Published { get; set; }
}

public sealed class SecretEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "custom";
    public string Ciphertext { get; set; } = "";
    public string Nonce { get; set; } = "";
    public string Tag { get; set; } = "";
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class SecretGrantEntity
{
    public string SecretId { get; set; } = "";
    public string PrincipalId { get; set; } = "";
    public string Purpose { get; set; } = "";
}

public sealed class SecretAuditEntity
{
    public long Id { get; set; }
    public string SecretId { get; set; } = "";
    public string PrincipalId { get; set; } = "";
    public string Purpose { get; set; } = "";
    public bool Allowed { get; set; }
    public DateTimeOffset At { get; set; }
}

public sealed class MemoryEntity
{
    public long Id { get; set; }
    public string AgentId { get; set; } = "";
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AutomationEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string AgentId { get; set; } = "";
    public TriggerKind TriggerKind { get; set; }
    public string? CronExpression { get; set; }
    public int? IntervalSeconds { get; set; }
    public string? EventType { get; set; }
    public string Prompt { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AutomationFireEntity
{
    public long Id { get; set; }
    public Guid AutomationId { get; set; }
    public DateTimeOffset ScheduledFor { get; set; }
    public Guid RunId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ToolPermissionEntity
{
    public string AgentId { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string Scope { get; set; } = "own-tasks";
    public bool RequiresApproval { get; set; }
    public string AllowedNodeIdsJson { get; set; } = "[]";
}

public sealed class UserEntity
{
    public string Id { get; set; } = "user";
    public string Username { get; set; } = "boss";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = "Owner";
}

public sealed class RefreshTokenEntity
{
    public string TokenHash { get; set; } = "";
    public string UserId { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class SharedNoteEntity
{
    public Guid Id { get; set; }
    public string AuthorId { get; set; } = "";
    public string Content { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ArtifactEntity
{
    public Guid Id { get; set; }
    public Guid? TaskId { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ApprovalEntity
{
    public Guid Id { get; set; }
    public Guid? RunId { get; set; }
    public Guid? TaskId { get; set; }
    public string AgentId { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string ArgumentsJson { get; set; } = "{}";
    public string ArgumentsHash { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public string RequestedBy { get; set; } = "";
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
}

public static class JsonExtensions
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Serialize<T>(this T value) => JsonSerializer.Serialize(value, Options);
    public static T? Deserialize<T>(this string value) => JsonSerializer.Deserialize<T>(value, Options);
    public static T DeserializeOr<T>(this string value, T fallback) => Deserialize<T>(value) ?? fallback;
}
