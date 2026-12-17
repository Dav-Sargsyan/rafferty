using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class CheckQueueTests
{
    [Fact]
    public void SwitchingOneAltChecksOnlyItsService()
    {
        var queue = new CheckQueue();
        queue.Interrupt();
        Assert.Equal(["discord"], queue.Take(queue.Schedule(["discord"]))!);
    }

    [Fact]
    public void QuickSwitchesEndInOneCheck()
    {
        var queue = new CheckQueue();
        var first = queue.Schedule(["discord"]);
        queue.Interrupt();
        var second = queue.Schedule(["voice"]);
        Assert.Null(queue.Take(first));
        Assert.Equal(["discord", "voice"], queue.Take(second)!.Order());
    }

    [Fact]
    public void AnInterruptedCheckIsDroppedAndRepeated()
    {
        var queue = new CheckQueue();
        var run = queue.Begin(["youtube", "internet"]);
        queue.Interrupt();
        Assert.True(run.Token.IsCancellationRequested);
        Assert.False(queue.IsCurrent(run));
        Assert.False(queue.End(run));
        Assert.Empty(queue.Running);
        Assert.Equal(["discord", "internet", "youtube"], queue.Take(queue.Schedule(["discord"]))!.Order());
    }

    [Fact]
    public void PartialCheckKeepsOtherResults()
    {
        TargetReport Report(string id, ServiceHealth health) => new(id, id, health, []);
        var known = new[] { Report("youtube", ServiceHealth.Working), Report("discord", ServiceHealth.Blocked), Report("internet", ServiceHealth.Working) };
        var merged = RaffertyCore.MergeReports(known, [Report("discord", ServiceHealth.Working)]);
        Assert.Equal(["youtube", "discord", "internet"], merged.Select(r => r.Id));
        Assert.All(merged, r => Assert.Equal(ServiceHealth.Working, r.Health));
    }
}
