using Hive.Core;
using Xunit;

namespace Hive.Tests;

public class SpeechSchedulerTests
{
    private static AgentDefinition Agent(string id, bool subscribed = true) => new(id, id, id, "", "", "", [], "", true, subscribed);
    private static ChatMessage Message(string sender, params string[] mentions) => new(Guid.NewGuid(), Guid.NewGuid(), sender, sender, MessageKind.Text, "hello", null, mentions, DateTimeOffset.UtcNow);

    [Fact]
    public void DoesNotWakeAllAgentsForGeneralUserMessage()
    {
        var scheduler = new SpeechScheduler();
        Assert.Empty(scheduler.Select(Message("user"), [Agent("queen"), Agent("worker")], [], [], DateTimeOffset.UtcNow));
    }

    [Fact]
    public void ExplicitMentionWakesOnlyMentionedAgents()
    {
        var scheduler = new SpeechScheduler(); var now = DateTimeOffset.UtcNow;
        var selected = scheduler.Select(Message("user", "worker"), [Agent("queen"), Agent("worker")], ["worker"], [], now);
        Assert.Equal(["worker"], selected.Select(x => x.AgentId));
    }

    [Fact]
    public void AgentsDoNotReplyToThemselvesOrLoopForever()
    {
        var scheduler = new SpeechScheduler(maxAutomaticRounds: 2); var now = DateTimeOffset.UtcNow;
        var agents = new[] { Agent("a"), Agent("b") };
        scheduler.RecordSpeech("a", now); scheduler.RecordSpeech("a", now);
        Assert.Empty(scheduler.Select(Message("b", "a"), agents, ["a"], [], now));
        scheduler.RecordSpeech("a", now, automatic: false);
        Assert.Equal("b", Assert.Single(scheduler.Select(Message("a", "b"), agents, ["b"], [], now)).AgentId);
    }

    [Fact]
    public void ReplyTargetGetsPriorityButBudgetStillApplies()
    {
        var scheduler = new SpeechScheduler(maxAutomaticRounds: 1); var now = DateTimeOffset.UtcNow;
        scheduler.RecordSpeech("b", now);
        Assert.Empty(scheduler.Select(Message("user"), [Agent("a"), Agent("b")], [], ["b"], now));
    }
}
