using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Text;
using System.Text.Json;
using Hive.Core;
using Hive.Infrastructure;
using Hive.Server.Realtime;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server.AgentRuntime;

public sealed class AgentRunQueue
{
    private readonly Channel<AgentRunRequest> _channel = Channel.CreateBounded<AgentRunRequest>(new BoundedChannelOptions(500)
    { FullMode = BoundedChannelFullMode.Wait, SingleReader = false });
    public void Enqueue(AgentRunRequest request) => _channel.Writer.TryWrite(request);
    public ValueTask<AgentRunRequest> ReadAsync(CancellationToken ct) => _channel.Reader.ReadAsync(ct);
}

public sealed class AgentRuntimeService(AgentRunQueue queue, RealTimePublisher realtime, SkillService skills,
    ServiceScopeFactory scopeFactory, ILogger<AgentRuntimeService> logger) : BackgroundService, IChatEnqueuer
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _cancellations = new();
    private readonly SemaphoreSlim _concurrency = new(4);
    public const int MaxToolRounds = 12;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumers = Enumerable.Range(0, 4).Select(_ => ConsumeAsync(stoppingToken)).ToArray();
        await Task.WhenAll(consumers);
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        while (await queue.ReadAsync(ct) is { } request)
        {
            _ = RunAsync(request, ct);
        }
    }

    public void Enqueue(AgentRunRequest request) => queue.Enqueue(request);

    public async Task<Guid> ResumeAsync(Guid runId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
        var run = await db.AgentRuns.FirstAsync(x => x.Id == runId, ct);
        if (run.Status is not (AgentRunStatus.Paused or AgentRunStatus.Failed)) throw new InvalidOperationException("Only paused/failed runs can resume");
        if (run.Status == AgentRunStatus.Failed && run.Error?.StartsWith("Approval required", StringComparison.Ordinal) == true)
            run.Status = AgentRunStatus.Paused;
        var request = new AgentRunRequest(run.AgentId, run.RoomId, run.TriggerMessageId, run.Input, run.TaskId);
        Enqueue(request);
        return runId;
    }

    public void Cancel(Guid runId)
    {
        if (_cancellations.TryGetValue(runId, out var cts)) cts.Cancel();
    }

    private async Task RunAsync(AgentRunRequest request, CancellationToken hostCt)
    {
        await _concurrency.WaitAsync(hostCt);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HiveDbContext>();
        var tools = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        var providers = scope.ServiceProvider.GetRequiredService<ModelProviderFactory>();
        var vault = scope.ServiceProvider.GetRequiredService<VaultService>();
        var blackboard = scope.ServiceProvider.GetRequiredService<BlackboardService>();
        var chat = scope.ServiceProvider.GetRequiredService<ChatService>();
        var run = new AgentRunEntity { Id = Guid.NewGuid(), AgentId = request.AgentId, RoomId = request.RoomId,
            TriggerMessageId = request.TriggerMessageId, TaskId = request.TaskId, Input = request.Input,
            Status = AgentRunStatus.Running, CreatedAt = DateTimeOffset.UtcNow };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        _cancellations[run.Id] = cts;
        var ct = cts.Token;
        try
        {
            var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.AgentId && !x.IsTerminated, ct)
                ?? throw new InvalidOperationException("Agent does not exist or is terminated");
            var profile = await db.ModelProfiles.AsNoTracking().FirstAsync(x => x.Id == agent.ModelProfileId, ct);
            var apiKey = profile.ApiKeySecretId is null ? Environment.GetEnvironmentVariable("HIVE_MODEL_API_KEY") ?? "" :
                await vault.ResolveAsync(profile.ApiKeySecretId, agent.Id, "model", ct) ?? "";
            if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Model API key is not configured. Add it to the Vault and grant model access, or set HIVE_MODEL_API_KEY.");
            var spent = await db.AgentRuns.Where(x => x.AgentId == agent.Id && x.CreatedAt >= DateTimeOffset.UtcNow.AddDays(-30))
                .SumAsync(x => x.EstimatedCostUsd, ct);
            if (spent >= profile.BudgetUsd) throw new InvalidOperationException($"Monthly model budget exhausted ({spent:C} >= {profile.BudgetUsd:C})");
            var messages = new List<ModelMessage>
            {
                new("system", agent.SystemPrompt + "\n\n只通过结构化工具更新系统状态。协作消息应自然、简洁。不要虚构工具执行结果。" + skills.PromptSummary()),
                new("user", request.Input)
            };
            var boardContext = await blackboard.RelevantContextAsync(agent.Id, request.TaskId, ct);
            messages.Insert(1, new("system", "[当前任务相关 Blackboard 注入]\n" + boardContext));
            var definition = ChatService.ToDefinition(agent);
            var approvedHashes = await db.Approvals.AsNoTracking().Where(x => x.AgentId == agent.Id && x.Status == "Approved" &&
                (x.TaskId == request.TaskId || (x.TaskId == null && request.TaskId == null))).Select(x => x.ArgumentsHash).ToListAsync(ct);
            var nodeId = request.TaskId.HasValue ? (await db.Tasks.AsNoTracking().Where(x => x.Id == request.TaskId).Select(x => x.NodeId).FirstOrDefaultAsync(ct)) : "hub";
            var toolContext = new ToolContext(agent.Id, request.RoomId, request.TaskId, nodeId, ct);
            db.AgentRuns.Add(run);
            var output = new MessageEntity { Id = Guid.NewGuid(), RoomId = request.RoomId, SenderId = agent.Id,
                SenderName = agent.Name, Kind = MessageKind.Text, Content = "", MentionsJson = "[]",
                StreamId = run.Id, CreatedAt = DateTimeOffset.UtcNow };
            db.Messages.Add(output);
            await db.SaveChangesAsync(ct);
            run.OutputMessageId = output.Id.ToString();
            var text = new StringBuilder();
            var lastFlush = DateTimeOffset.MinValue;
            for (var round = 0; round < MaxToolRounds; round++)
            {
                var calls = new List<ToolCall>();
                var args = new Dictionary<string, StringBuilder>();
                messages = ContextCompressor.Compress(messages);
                var modelRequest = new ModelRequest(messages, tools.ForAgent(definition, nodeId), Stream: true);
                await foreach (var chunk in StreamWithRetryAsync(providers, profile, apiKey, modelRequest, ct))
                {
                    run.InputTokens += chunk.InputTokens ?? 0; run.OutputTokens += chunk.OutputTokens ?? 0;
                    if (chunk.Kind == "text") text.Append(chunk.Text);
                    if (chunk.Kind == "tool_call")
                    {
                        calls.Add(chunk.ToolCall!); args[chunk.ToolCall!.Id] = new();
                    }
                    if (chunk.Kind == "tool_args" && calls.Count > 0) args[calls[^1].Id].Append(chunk.Text);
                    if (chunk.Kind == "usage") continue;
                    if (DateTimeOffset.UtcNow - lastFlush > TimeSpan.FromMilliseconds(120))
                    {
                        await realtime.SendAsync("MessageStream", new { messageId = output.Id, streamId = run.Id, content = text.ToString() }, ct);
                        lastFlush = DateTimeOffset.UtcNow;
                    }
                }
                foreach (var call in calls)
                    if (!args.TryGetValue(call.Id, out var builder) || string.IsNullOrWhiteSpace(call.ArgumentsJson))
                        calls[calls.IndexOf(call)] = call with { ArgumentsJson = builder?.ToString() ?? "{}" };
                if (calls.Count == 0) break;
                messages.Add(new("assistant", text.ToString(), calls));
                text.Clear();
                foreach (var call in calls)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!tools.IsAllowed(definition, call.Name))
                    {
                        messages.Add(new("tool", "{\"error\":\"tool not permitted\"}", ToolCallId: call.Id));
                        continue;
                    }
                    string result;
                    try
                    {
                        var toolDefinition = tools.Get(call.Name).Definition;
                        if (toolDefinition.RequiresApproval && !approvedHashes.Contains(RuntimeGuards.StableHash(call.ArgumentsJson)))
                        {
                            var approval = new ApprovalEntity { Id = Guid.NewGuid(), RunId = run.Id, TaskId = toolContext.TaskId,
                                AgentId = toolContext.AgentId, ToolName = call.Name, ArgumentsJson = call.ArgumentsJson,
                                ArgumentsHash = RuntimeGuards.StableHash(call.ArgumentsJson), Status = "Pending",
                                RequestedBy = toolContext.AgentId, RequestedAt = DateTimeOffset.UtcNow };
                            db.Approvals.Add(approval); await db.SaveChangesAsync(ct);
                            throw new PendingApprovalException($"Approval required: {call.Name} (approval {approval.Id})");
                        }
                        using var toolScope = scopeFactory.CreateScope();
                        var scopedTool = toolScope.ServiceProvider.GetRequiredService<ToolRegistry>().Get(call.Name);
                        result = await scopedTool.InvokeAsync(toolContext, call.ArgumentsJson, ct);
                        if (call.Name == "select_node" && request.TaskId.HasValue)
                        {
                            nodeId = await db.Tasks.AsNoTracking().Where(x => x.Id == request.TaskId).Select(x => x.NodeId).FirstOrDefaultAsync(ct) ?? nodeId;
                            toolContext = toolContext with { NodeId = nodeId };
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Tool {Tool} failed in run {Run}", call.Name, run.Id);
                        result = JsonSerializer.Serialize(new { error = ex.Message });
                    }
                    if (result.Length > 32_000) result = result[..32_000] + "\n[truncated]";
                    messages.Add(new("tool", result, ToolCallId: call.Id));
                }
                await db.SaveChangesAsync(ct);
                run.EstimatedCostUsd = (run.InputTokens * 3m + run.OutputTokens * 15m) / 1_000_000m;
            }
            output.Content = text.ToString();
            if (string.IsNullOrWhiteSpace(output.Content)) output.Content = "任务已处理。";
            run.Status = AgentRunStatus.Completed; run.CompletedAt = DateTimeOffset.UtcNow;
            run.EstimatedCostUsd = (run.InputTokens * 3m + run.OutputTokens * 15m) / 1_000_000m;
            await db.SaveChangesAsync(ct);
            await chat.PublishAsync(ChatMessageFrom(output), agent.Id, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = AgentRunStatus.Cancelled; run.CompletedAt = DateTimeOffset.UtcNow; run.Error = "Cancelled";
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (PendingApprovalException ex)
        {
            run.Status = AgentRunStatus.AwaitingApproval; run.Error = ex.Message; run.CompletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Agent run {Run} failed for {Agent}", run.Id, request.AgentId);
            run.Status = AgentRunStatus.Failed; run.CompletedAt = DateTimeOffset.UtcNow; run.Error = RuntimeGuards.Redact(ex.Message, [Environment.GetEnvironmentVariable("HIVE_MODEL_API_KEY") ?? ""]);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        finally { _cancellations.TryRemove(run.Id, out _); _concurrency.Release(); }
    }

    private static ChatMessage ChatMessageFrom(MessageEntity m) => new(m.Id, m.RoomId, m.SenderId, m.SenderName, m.Kind,
        m.Content, m.ReplyToId, m.MentionsJson.DeserializeOr<string[]>([]), m.CreatedAt, m.StreamId);

    private static ModelProfile ToProfile(ModelProfileEntity p) => new(p.Id, p.Name, p.Provider, p.BaseUrl, p.Model,
        p.ApiKeySecretId, p.Temperature, p.MaxTokens, p.ReasoningEffort, p.BudgetUsd);

    private async IAsyncEnumerable<ModelChunk> StreamWithRetryAsync(ModelProviderFactory providers, ModelProfileEntity profile, string apiKey,
        ModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            var received = false;
            await using var enumerator = providers.StreamAsync(ToProfile(profile), apiKey, request, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                bool moved;
                try { moved = await enumerator.MoveNextAsync(); }
                catch (Exception ex) when (!received && attempt < 2 && !ct.IsCancellationRequested && ex is HttpRequestException or IOException)
                {
                    logger.LogWarning(ex, "Transient model failure before first token; retry {Attempt}", attempt + 1);
                    attempt++;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), ct);
                    continue;
                }
                if (!moved) yield break;
                received = true;
                yield return enumerator.Current;
            }
        }
    }
}

public sealed class PendingApprovalException(string message) : Exception(message);

public sealed class ServiceScopeFactory(IServiceScopeFactory scopes)
{
    public IServiceScope CreateScope() => scopes.CreateScope();
}
