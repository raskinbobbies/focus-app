using FocusApp;
using Xunit;

namespace Focus.Tests;

public class OfficeHangRuleTests
{
    [Fact]
    public void AHungAppIsLeftAloneForTheCooldown()
    {
        var r = new OfficeHangRule();
        Assert.True(r.MayAsk(10, 0));
        r.Hung(10, 1_000);
        Assert.False(r.MayAsk(10, 1_000 + OfficeHangRule.CooldownMs - 1));
        Assert.True(r.MayAsk(20, 2_000)); // another app is still asked
        Assert.True(r.MayAsk(10, 1_000 + OfficeHangRule.CooldownMs));
    }

    [Fact]
    public void TooManyStuckThreadsStopEveryCallUntilOneEnds()
    {
        var r = new OfficeHangRule();
        for (var i = 0; i < OfficeHangRule.MaxAbandoned; i++) r.GaveUpThread();
        Assert.False(r.MayAsk(30, 0));
        r.AbandonedEnded();
        Assert.True(r.MayAsk(30, 0));
    }

    [Fact]
    public void EndedThreadsNeverCountBelowZero()
    {
        var r = new OfficeHangRule();
        r.AbandonedEnded();
        Assert.Equal(0, r.Abandoned);
        r.GaveUpThread();
        Assert.Equal(1, r.Abandoned);
    }
}
