using Hive.Server;
using Hive.Core;
using Xunit;

namespace Hive.Tests;

public class AutomationTests
{
    [Fact]
    public void CronUsesFiveFields()
    {
        var now = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        var next = AutomationScheduler.Next(TriggerKind.Cron, "*/5 * * * *", null, now) ?? throw new InvalidOperationException("Cron did not produce next occurrence");
        Assert.Equal(now.AddMinutes(5).UtcDateTime, next.UtcDateTime);
    }

    [Fact]
    public void IntervalAndEventValidation()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(now.AddSeconds(60), AutomationScheduler.Next(TriggerKind.Interval, null, 60, now));
        Assert.Null(AutomationScheduler.Next(TriggerKind.Interval, null, 0, now));
        Assert.Null(AutomationScheduler.Next(TriggerKind.Event, null, null, now));
    }
}
