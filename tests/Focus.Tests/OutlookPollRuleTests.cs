using FocusApp.Outlook;
using Xunit;
using static FocusApp.Outlook.OutlookPollRule;

namespace Focus.Tests;

public class OutlookPollRuleTests
{
    const long Now = 1_000_000;

    [Fact]
    public void SlowWhenNothingHappened()
    {
        Assert.Equal(SlowMs, IntervalMs(connected: true, denied: false, Now, hurryUntil: 0));
        Assert.Equal(SlowMs, IntervalMs(connected: false, denied: false, Now, hurryUntil: 0));
    }

    [Fact]
    public void FastUntilTheHurryEnds()
    {
        Assert.Equal(FastMs, IntervalMs(connected: false, denied: false, Now, hurryUntil: Now + 1));
        Assert.Equal(FastMs, IntervalMs(connected: true, denied: false, Now, hurryUntil: Now + 1));
        Assert.Equal(SlowMs, IntervalMs(connected: true, denied: false, Now, hurryUntil: Now));
    }

    [Fact]
    public void ARefusingOutlookStaysSlow()
    {
        Assert.Equal(SlowMs, IntervalMs(connected: false, denied: true, Now, hurryUntil: Now + AttachHurryMs));
    }

    [Fact]
    public void AnOutlookWindowStartsAnAttachUnlessRefusedByThatOutlook()
    {
        Assert.True(AttachOnWindow(connected: false, pid: 42, connectedPid: 0, deniedPid: 0));
        Assert.True(AttachOnWindow(connected: false, pid: 42, connectedPid: 0, deniedPid: 7)); // restarted: a new process
        Assert.False(AttachOnWindow(connected: false, pid: 42, connectedPid: 0, deniedPid: 42));
        Assert.False(AttachOnWindow(connected: false, pid: 0, connectedPid: 0, deniedPid: 0));
    }

    [Fact]
    public void WhileConnectedOnlyAnotherOutlooksWindowCounts()
    {
        Assert.False(AttachOnWindow(connected: true, pid: 42, connectedPid: 42, deniedPid: 0));
        Assert.True(AttachOnWindow(connected: true, pid: 43, connectedPid: 42, deniedPid: 0)); // ours crashed, a new one started
    }

    [Fact]
    public void AStartingOutlookIsHurriedForOnce()
    {
        Assert.True(HurryWhileStarting(starting: true, pid: 42, hurriedPid: 0));
        Assert.False(HurryWhileStarting(starting: true, pid: 42, hurriedPid: 42));
        Assert.True(HurryWhileStarting(starting: true, pid: 43, hurriedPid: 42));
        Assert.False(HurryWhileStarting(starting: false, pid: 42, hurriedPid: 0));
        Assert.False(HurryWhileStarting(starting: true, pid: 0, hurriedPid: 0));
    }

    [Fact]
    public void OutlookService_NeverLogsRawEmailSubject()
    {
        var svc = SourceText.Read("Outlook/OutlookService.cs");
        var pollShown = SourceText.Body(svc, "void PollShown()");
        Assert.DoesNotContain("Subject", pollShown);
        foreach (var line in svc.Split('\n'))
            if (line.Contains("Store.Log(", StringComparison.Ordinal))
                Assert.DoesNotContain("Subject", line);
    }
}
