using System.Text.Json;
using Hive.Core;
using Hive.Server.AgentRuntime;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public interface IChatEnqueuer
{
    void Enqueue(AgentRunRequest request);
}

public sealed class ChatService(HiveDbContext db, EventStore events, AgentRunQueue queue,
    SpeechScheduler scheduler, ILogger<ChatService> logger)
{
    public async Task<ChatMessage> SendAsync(Guid roomId, string senderId, string senderName,
        string content, Guid? replyToId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(content)) throw new ArgumentException("Message cannot be empty");
        if (content.Length > 16_000) throw new ArgumentException("Message exceeds 16000 characters");
        var mentions = ParseMentions(content, await db.Agents.Select(x => new { x.Id, x.Name, x.Role }).ToListAsync(ct));
        var now = DateTimeOffset.UtcNow;
        var message = new MessageEntity { Id = Guid.NewGuid(), RoomId = roomId, SenderId = senderId,
            SenderName = senderName, Kind = MessageKind.Text, Content = content, ReplyToId = replyToId,
            MentionsJson = mentions.Serialize(), CreatedAt = now };
        db.Messages.Add(message);
        await events.AppendAsync("chat.message", message.Id, new { roomId, senderId, senderName, content, replyToId, mentions });
        await db.SaveChangesAsync(ct);
        var dto = ToDto(message);
        if (senderId != "user")
        {
            scheduler.RecordSpeech(senderId, now, automatic: true);
            return dto;
        }
        var agents = await db.Agents.AsNoTracking().Where(x => !x.IsTerminated).ToListAsync(ct);
        var definitions = agents.Select(ToDefinition).ToArray();
        var replied = replyToId is null ? new HashSet<string>() :
            new HashSet<string> { (await db.Messages.AsNoTracking().Where(x => x.Id == replyToId).Select(x => x.SenderId).FirstOrDefaultAsync(ct))! };
        var selected = scheduler.Select(dto, definitions, mentions.ToHashSet(), replied, now);
        foreach (var candidate in selected)
        {
            queue.Enqueue(new AgentRunRequest(candidate.AgentId, roomId, message.Id,
                BuildPrompt(dto, agents.First(x => x.Id == candidate.AgentId).Name, candidate.Reason)));
            logger.LogDebug("Scheduled {Agent} due to {Reason}", candidate.AgentId, candidate.Reason);
        }
        return dto;
    }

    public async Task<IReadOnlyList<ChatMessage>> HistoryAsync(Guid roomId, Guid? before, int limit, CancellationToken ct)
    {
        var query = db.Messages.AsNoTracking().Where(x => x.RoomId == roomId);
        if (before.HasValue) query = query.Where(x => x.CreatedAt < db.Messages.Where(y => y.Id == before).Select(y => y.CreatedAt).First());
        var rows = await query.OrderByDescending(x => x.CreatedAt).Take(Math.Clamp(limit, 1, 100)).ToListAsync(ct);
        return rows.AsEnumerable().Reverse().Select(ToDto).ToArray();
    }

    public async Task SaveStreamChunkAsync(Guid messageId, string content, CancellationToken ct)
    {
        var message = await db.Messages.FirstAsync(x => x.Id == messageId, ct);
        message.Content = content;
        await db.SaveChangesAsync(ct);
    }

    public async Task<ChatMessage> FinishStreamAsync(Guid messageId, string agentId, string content, CancellationToken ct)
    {
        var message = await db.Messages.FirstAsync(x => x.Id == messageId, ct);
        message.Content = content;
        await db.SaveChangesAsync(ct);
        var dto = ToDto(message);
        await PublishAsync(dto, agentId, ct);
        return dto;
    }

    public async Task PublishAsync(ChatMessage message, string senderId, CancellationToken ct)
    {
        await PublishAsync(new { message, senderId }, ct);
    }

    private async Task PublishAsync(object payload, CancellationToken ct)
    {
        await events.AppendAsync("chat.message.finalized", Guid.NewGuid(), payload, ct);
        await db.SaveChangesAsync(ct);
    }

    private static ChatMessage ToDto(MessageEntity m) => new(m.Id, m.RoomId, m.SenderId, m.SenderName, m.Kind,
        m.Content, m.ReplyToId, m.MentionsJson.DeserializeOr<string[]>([]), m.CreatedAt, m.StreamId);

    internal static AgentDefinition ToDefinition(AgentEntity a) => new(a.Id, a.Name, a.Role, a.Personality,
        a.SystemPrompt, a.ModelProfileId, a.AllowedToolsJson.DeserializeOr<string[]>([]), a.PrivateMemoryPath,
        a.IsResident, a.SubscribedToGeneral);

    private static List<string> ParseMentions(string text, IEnumerable<dynamic> agents)
    {
        var found = new List<string>();
        foreach (var a in agents)
        {
            string id = a.Id; string name = a.Name; string role = a.Role;
            if (text.Contains('@' + id, StringComparison.OrdinalIgnoreCase) ||
                text.Contains('@' + name, StringComparison.OrdinalIgnoreCase) ||
                text.Contains('@' + role, StringComparison.OrdinalIgnoreCase)) found.Add(id);
        }
        return found;
    }

    private static string BuildPrompt(ChatMessage message, string agentName, string reason) =>
        $"[调度原因: {reason}; 你是 {agentName}]\n{message.SenderName}: {message.Content}";
}
