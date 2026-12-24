namespace Hive.Core;

/// <summary>Deterministic admission control. The model is never consulted for fan-out.</summary>
public sealed class SpeechScheduler
{
    public sealed record Candidate(string AgentId, int Score, string Reason);
    private readonly Dictionary<string, DateTimeOffset> _lastSpeech = new();
    private readonly Dictionary<string, int> _roundCounts = new();
    private readonly TimeSpan _cooldown;
    private readonly int _maxAutomaticRounds;

    public SpeechScheduler(TimeSpan? cooldown = null, int maxAutomaticRounds = 12)
    {
        _cooldown = cooldown ?? TimeSpan.FromSeconds(20);
        _maxAutomaticRounds = maxAutomaticRounds;
    }

    public IReadOnlyList<Candidate> Select(ChatMessage message, IReadOnlyList<AgentDefinition> agents,
        IReadOnlyCollection<string> explicitMentions, IReadOnlyCollection<string> repliedSenderIds,
        DateTimeOffset now)
    {
        if (message.SenderId == "user" && message.Mentions.Count == 0) return [];
        var result = new List<Candidate>();
        foreach (var agent in agents)
        {
            if (agent.Id == message.SenderId) continue;
            var score = 0;
            var reason = "subscription";
            if (explicitMentions.Contains(agent.Id)) { score += 100; reason = "explicit-mention"; }
            if (repliedSenderIds.Contains(agent.Id)) { score += 90; reason = "reply"; }
            if (message.Mentions.Any(m => string.Equals(m, agent.Role, StringComparison.OrdinalIgnoreCase)))
            { score += 70; reason = "role"; }
            if (agent.SubscribedToGeneral) score += 1;
            if (score < 70) continue;
            if (_lastSpeech.TryGetValue(agent.Id, out var last) && now - last < _cooldown)
            {
                if (score < 90) continue;
                score -= 20;
            }
            if (_roundCounts.TryGetValue(agent.Id, out var rounds) && rounds >= _maxAutomaticRounds)
                continue;
            result.Add(new(agent.Id, score, reason));
        }
        return result.OrderByDescending(x => x.Score).Take(4).ToArray();
    }

    public void RecordSpeech(string agentId, DateTimeOffset now, bool automatic = true)
    {
        _lastSpeech[agentId] = now;
        if (automatic) _roundCounts[agentId] = _roundCounts.GetValueOrDefault(agentId) + 1;
    }

    public void ResetRound() => _roundCounts.Clear();
}
