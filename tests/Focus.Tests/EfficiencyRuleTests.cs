using FocusApp;
using Xunit;
using static FocusApp.EfficiencyRule;

namespace Focus.Tests;

public class EfficiencyRuleTests
{
    const long Since = 100_000;

    [Fact]
    public void DueOnceTheDelayHasPassed()
    {
        Assert.False(IsDue(Since + DelayMs - 1, Since, slow: false, liftedAt: null));
        Assert.True(IsDue(Since + DelayMs, Since, slow: false, liftedAt: null));
    }

    [Fact]
    public void MinimisedViewWaitsTheSlowDelay()
    {
        Assert.False(IsDue(Since + DelayMs, Since, slow: true, liftedAt: null));
        Assert.False(IsDue(Since + SlowDelayMs - 1, Since, slow: true, liftedAt: null));
        Assert.True(IsDue(Since + SlowDelayMs, Since, slow: true, liftedAt: null));
    }

    [Fact]
    public void NotAgainSoonAfterALift()
    {
        var lifted = Since;
        Assert.False(IsDue(lifted + AfterLiftMs - 1, Since, slow: false, liftedAt: lifted));
        Assert.True(IsDue(lifted + AfterLiftMs, Since, slow: false, liftedAt: lifted));
    }

    [Fact]
    public void ThrottledCheckEveryFewSecondsOnlyWhileSomethingIsThrottled()
    {
        Assert.False(ThrottledCheckDue(0, 1_000_000, 0));
        Assert.True(ThrottledCheckDue(1, ThrottledCheckMs, 0));
        Assert.False(ThrottledCheckDue(1, ThrottledCheckMs - 1, 0));
    }

    [Theory]
    [InlineData(true, 0, 0, false)]  // nothing held: the timer stops
    [InlineData(true, 2, 0, true)]
    [InlineData(false, 2, 0, false)] // setting off: nothing to do
    [InlineData(false, 0, 1, true)]  // a failed restore is still retried
    [InlineData(true, 0, 1, true)]
    public void KeepsCheckingOnlyWhenThereIsSomethingToDo(bool settingOn, int held, int throttled, bool expected) =>
        Assert.Equal(expected, KeepChecking(settingOn, held, throttled));

    [Fact]
    public void StillInUseWaitsLongerEachTime()
    {
        Assert.Equal(DelayMs, BusyDelayMs(0));
        Assert.Equal(30_000, BusyDelayMs(1));
        Assert.Equal(60_000, BusyDelayMs(2));
        Assert.Equal(60_000, BusyDelayMs(10));
        Assert.True(IsDue(Since + DelayMs, Since, slow: false, liftedAt: null, busy: 0));
        Assert.False(IsDue(Since + DelayMs, Since, slow: false, liftedAt: null, busy: 1));
        Assert.True(IsDue(Since + 30_000, Since, slow: false, liftedAt: null, busy: 1));
        Assert.False(IsDue(Since + 60_000 - 1, Since, slow: false, liftedAt: null, busy: 2));
        Assert.True(IsDue(Since + 60_000, Since, slow: false, liftedAt: null, busy: 2));
    }

    [Fact]
    public void BusyNeverShortensTheSlowDelay()
    {
        Assert.False(IsDue(Since + 30_000, Since, slow: true, liftedAt: null, busy: 1));
        Assert.True(IsDue(Since + SlowDelayMs, Since, slow: true, liftedAt: null, busy: 1));
    }
}
