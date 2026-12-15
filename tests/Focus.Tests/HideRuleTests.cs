using FocusApp;
using Xunit;
using static FocusApp.HideEnd;

namespace Focus.Tests;

/// The checks before Focus hides a held window. Names use the real rule (ZRules.Seen), as HandsOff.LookPid does. Each
/// test compares every call Run made, so nothing may run after a refusal.
public class HideRuleTests
{
    const uint Mine = 50, Other = 60;
    const string Up = "given back?,pid,name,pid,given back?", Hide = Up + ",hide";

    HandsOffList _list = new(["game.exe"]);
    string? _name = "notepad.exe";
    uint _saved = Mine;
    uint[] _pids = [Mine, Mine];
    bool[] _givenBack = [false, false];
    bool _admin, _releasing, _given, _byApp;
    readonly List<string> _calls = [];

    /// The next answer. The last one repeats, so a removed check fails on what Run did, not on a missing answer.
    T Next<T>(string call, T[] answers)
    {
        var i = _calls.Count(c => c == call);
        _calls.Add(call);
        return answers[Math.Min(i, answers.Length - 1)];
    }

    ZSeen? Seen(uint pid)
    {
        _calls.Add("name");
        return !_list.Any ? ZSeen.Fine : pid == 0 ? null : ZRules.Seen(_list, _name, pid, _saved);
    }

    void Check(HideEnd end, string calls)
    {
        var got = HideRule.Run(() => Next("given back?", _givenBack), _admin, _saved, () => Next("pid", _pids), Seen,
            () => _calls.Add("hide"), () => Next("releasing?", [_releasing]), () => Next("given?", [_given]),
            () => Next("by app?", [_byApp]), () => _calls.Add("show again"));
        Assert.Equal((end, calls), (got, string.Join(",", _calls)));
    }

    [Fact]
    public void TheWindowItAttachedIsHidden() => Check(Hidden, Hide + ",releasing?");

    [Theory]
    [InlineData(Other)]
    [InlineData(0u)] // no window has the handle now, which still doesn't prove the tab's window has gone
    public void AnotherPidAtTheFirstReadIsRefusedBeforeItsNameIsLookedUp(uint pid)
    {
        _pids = [pid, Mine]; // the second read would pass
        Check(OtherPid, "given back?,pid");
    }

    [Theory]
    [InlineData(Other)]
    [InlineData(0u)]
    public void AnotherPidAtTheSecondReadIsRefused(uint pid)
    {
        _pids = [Mine, pid];
        Check(OtherPid, "given back?,pid,name,pid");
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(Mine)]
    public void ASavedPidOf0NeverMatches(uint pid)
    {
        (_saved, _pids) = (0, [pid]);
        Check(OtherPid, "given back?,pid");
    }

    [Fact]
    public void AListedAppIsRefusedEvenWhenHeldWithItsSavedPid()
    {
        _name = "game.exe";
        Check(HideEnd.HandsOff, "given back?,pid,name");
    }

    [Theory]
    [InlineData(ZSeen.Unknown)]
    [InlineData(null)] // gone
    public void AnyAnswerThatMayNotBeAskedIsRefused(ZSeen? seen)
    {
        var end = HideRule.Run(() => false, false, Mine, () => Mine, _ => seen, () => Assert.Fail("hid it"),
            () => true, () => true, () => false, () => Assert.Fail("showed it"));
        Assert.Equal(HideEnd.HandsOff, end);
    }

    [Fact]
    public void AnUnknownNameIsHiddenOnlyWithItsSavedPid()
    {
        _name = null;
        Check(Hidden, Hide + ",releasing?");
        _calls.Clear();
        _pids = [Other];
        Check(OtherPid, "given back?,pid");
    }

    [Fact]
    public void AnEmptyListStillNeedsTheSavedPid()
    {
        _list = new([]);
        Check(Hidden, Hide + ",releasing?");
        _calls.Clear();
        _pids = [Other];
        Check(OtherPid, "given back?,pid");
        _calls.Clear();
        _pids = [Mine, Other];
        Check(OtherPid, "given back?,pid,name,pid");
    }

    [Fact]
    public void AnAdminWindowIsNeverReadHiddenOrShown()
    {
        (_admin, _releasing, _given) = (true, true, true);
        Check(Admin, "given back?");
    }

    [Fact]
    public void AGivenBackWindowIsLeftAloneAtTheStartAndJustBeforeTheHide()
    {
        (_releasing, _given) = (true, true);
        _givenBack = [true];
        Check(GivenBack, "given back?");
        _calls.Clear();
        _givenBack = [false, true];
        Check(GivenBack, Up);
    }

    [Theory]
    [InlineData(Other, Mine, "notepad.exe", OtherPid, "given back?,pid")]
    [InlineData(Mine, Mine, "game.exe", HideEnd.HandsOff, "given back?,pid,name")]
    [InlineData(Mine, Other, "notepad.exe", OtherPid, "given back?,pid,name,pid")]
    public void ARefusalNeverShowsTheWindowAgain(uint first, uint second, string name, HideEnd end, string calls)
    {
        (_pids, _name, _releasing, _given) = ([first, second], name, true, true);
        Check(end, calls);
    }

    [Theory]
    [InlineData(true, true, false, ",releasing?,given?,by app?,show again")]
    [InlineData(true, true, true, ",releasing?,given?,by app?")] // its app hid it
    [InlineData(true, false, false, ",releasing?,given?")] // the crash give-back is still to come, and shows it
    [InlineData(false, true, false, ",releasing?")]
    public void AfterAHideOnlyACrashGiveBackShowsItAgain(bool releasing, bool given, bool byApp, string after)
    {
        (_releasing, _given, _byApp) = (releasing, given, byApp);
        Check(Hidden, Hide + after);
    }

    [Fact]
    public void RefusalsAreLoggedAtALimitedRate()
    {
        var limit = new LogLimit(1, 1000);
        Assert.All(new[] { GivenBack, Admin, Hidden }, end => Assert.Null(HideRule.LogLine(end, false, limit, 0)));
        var first = HideRule.LogLine(OtherPid, false, limit, 0);
        Assert.NotNull(first);
        Assert.Null(HideRule.LogLine(HideEnd.HandsOff, false, limit, 999));
        var next = HideRule.LogLine(HideEnd.HandsOff, false, limit, 1000);
        Assert.EndsWith("(1 lines before it left out)", next);
        Assert.NotEqual(first, HideRule.LogLine(HideEnd.HandsOff, false, limit, 2000));
    }

    [Theory]
    [InlineData(OtherPid)]
    [InlineData(HideEnd.HandsOff)]
    public void NothingIsLoggedOnceACrashGiveBackHasStarted(HideEnd end)
    {
        var limit = new LogLimit(1, 1000);
        Assert.Null(HideRule.LogLine(end, releasing: true, limit, 0));
        Assert.NotNull(HideRule.LogLine(end, releasing: false, limit, 0)); // nor was it counted
    }
}
