using System.Collections.ObjectModel;
using FocusApp;
using Xunit;
using static FocusApp.CloseEnd;

namespace Focus.Tests;

/// The red ✕'s real steps (RedX) with the real checks (CloseRule), and fakes for every call outside them. The view
/// and tab lists are the kinds the app uses, but hold fake views and tabs. Each test compares every call made.
public class RedXTests
{
    const string Checks = "given back?,pid,name,pid,start,name,pid,given back?", Full = Checks + ",show," + Checks + ",now,post",
        App = "Notes";
    const int ShowAt = 8, NowAt = 17; // in Full
    static readonly IntPtr Window = 1, Another = 2;

    sealed class View { public ObservableCollection<object> Tabs { get; } = []; }

    readonly object _tab = new(), _otherTab = new();
    readonly View _view = new(), _otherView = new();
    readonly ObservableCollection<View> _views;
    readonly Dictionary<IntPtr, long> _closing = new() { [Window] = 1000, [Another] = 1500 };
    readonly List<string> _calls = [], _told = [];
    readonly Dictionary<int, Action> _at = []; // what happens during a call, by its number
    bool _quitting, _releasing, _givenBack, _appListed, _noTray;
    Func<bool>? _readStop; // instead of _releasing
    Action? _onTabs; // what happens when a view's tabs are read
    uint _pid = 50;
    long _start = 7;
    ZSeen? _seen = ZSeen.Fine;

    public RedXTests()
    {
        _views = [_otherView, _view];
        _view.Tabs.Add(_otherTab);
        _view.Tabs.Add(_tab);
    }

    void Called(string call)
    {
        _calls.Add(call);
        if (_at.Remove(_calls.Count - 1, out var act)) act();
    }

    T Called<T>(string call, Func<T> answer)
    {
        Called(call);
        return answer();
    }

    /// Only Hint counts as telling the owner. Any other balloon fails CheckTold, whatever its click does.
    sealed class Balloons(RedXTests t) : IBalloons
    {
        public void Hint(string text) { t._told.Add(text); t.Called("tell"); }
        public bool HintIfFree(string text) => t.Called("hint if free", () => true);
        public void Plain(string text) => t.Called("plain");
        public bool Notify(string text, string clickTo, Action onClick, TimeSpan within, bool prompts, string? withoutClick) =>
            t.Called("notify", () => true);
    }

    RedXState<View, object> State() => new(_views, v => { _onTabs?.Invoke(); return v.Tabs; }, _closing,
        () => _quitting, () => _readStop?.Invoke() ?? _releasing);

    void Click()
    {
        var target = new CloseTarget(Window, 50, 7, () => Called("given back?", () => _givenBack));
        var calls = new CloseCalls(
            h => Called(h == Window ? "pid" : "another window's pid", () => _pid),
            (pid, held, age) => Called((pid, held, age) == (50, 50, 0) ? "name" : "another name", () => _seen),
            pid => Called(pid == 50 ? "start" : "another start", () => _start),
            h => Called(h == Window ? "post" : "post to another window"));
        RedX.Close(State(), _tab, Window, App, new(
            inView => CloseRule.Check(target, inView, calls), () => Called("show"),
            (inView, mark) => CloseRule.Run(target, inView, mark, calls),
            () => Called("now", () => 2000L), line => Called("log: " + line),
            app => Called("listed? " + app, () => _appListed), () => _noTray ? null : new Balloons(this)));
    }

    string Calls => string.Join(",", _calls);

    /// Everything a refusal must leave alone.
    string Kept() => string.Join(",", _views.Select(v => $"{(v == _view ? "view" : "other view")}:"
        + string.Concat(v.Tabs.Select(t => t == _tab ? "tab " : "other tab "))))
        + string.Concat(_closing.OrderBy(c => c.Key).Select(c => $" {c.Key}={c.Value}"));

    /// What a refusal for this reason looks like, the first time it's checked after Change.
    static string Refused(string change) => change switch
    {
        "given back" => "given back?",
        "tab gone" or "tab moved" or "view gone" => "given back?",
        "no pid" or "other pid" => "given back?,pid",
        "other start" => "given back?,pid,name,pid,start",
        _ => "given back?,pid,name",
    };

    void Change(string change)
    {
        switch (change)
        {
            case "given back": _givenBack = true; break;
            case "tab gone": _view.Tabs.Remove(_tab); break;
            case "tab moved": _view.Tabs.Remove(_tab); _otherView.Tabs.Add(_tab); break;
            case "view gone": _views.Remove(_view); break;
            case "no pid": _pid = 0; break;
            case "other pid": _pid = 60; break;
            case "other start": _start = 8; break;
            case "listed": _seen = ZSeen.Listed; break;
            case "unknown": _seen = ZSeen.Unknown; break;
            case "held unknown": _seen = ZSeen.HeldUnknown; break;
            case "no name": _seen = null; break;
            default: throw new ArgumentException(change);
        }
    }

    public static TheoryData<string, CloseEnd> Changes => new()
    {
        { "given back", GivenBack }, { "tab gone", NotInView }, { "tab moved", NotInView }, { "view gone", NotInView },
        { "no pid", NoPid }, { "other pid", OtherPid }, { "other start", OtherStart }, { "listed", Listed },
        { "unknown", UnknownName }, { "held unknown", UnknownName }, { "no name", UnknownName },
    };

    void CheckTold(CloseEnd end)
    {
        Assert.Equal([$"log: {CloseRule.LogLine(end)}", $"listed? {App}", "tell"], _calls[^3..]);
        Assert.Equal([CloseRule.Message([new(App, end, _appListed)])!], _told);
    }

    [Fact]
    public void ItChecksThenShowsThenChecksAgainThenMarksThenPosts()
    {
        string? atShow = null, atPost = null;
        var before = Kept();
        _at[ShowAt] = () => atShow = Kept();
        _at[NowAt + 1] = () => atPost = Kept();
        Click();
        Assert.Equal(Full, Calls);
        Assert.Equal(before, atShow);
        Assert.Equal(before.Replace("1=1000", "1=2000"), atPost); // marked before it's asked, and nothing else changed
        Assert.Equal(atPost, Kept());
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public void ARefusalAtTheFirstCheckShowsAndChangesNothing(string change, CloseEnd end)
    {
        var kept = "";
        _at[0] = () => { Change(change); kept = Kept(); }; // after the click has found the tab's view
        Click();
        Assert.StartsWith(Refused(change) + ",log: ", Calls);
        Assert.Equal(Refused(change).Split(',').Length + 3, _calls.Count);
        Assert.Equal(kept, Kept());
        CheckTold(end);
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public void AChangeWhileItShowsIsRefusedAndLeftAsItIs(string change, CloseEnd end)
    {
        var kept = "";
        _at[ShowAt] = () => { Change(change); kept = Kept(); };
        Click();
        Assert.StartsWith($"{Checks},show,{Refused(change)},log: ", Calls);
        Assert.Equal(ShowAt + 1 + Refused(change).Split(',').Length + 3, _calls.Count);
        Assert.Equal(kept, Kept());
        CheckTold(end);
    }

    [Theory]
    [InlineData("tab gone")]
    [InlineData("tab moved")]
    [InlineData("view gone")]
    public void ATabThatLeavesItsViewAtTheLastReadIsRefused(string change)
    {
        _at[NowAt - 1] = () => Change(change);
        Click();
        Assert.StartsWith($"{Checks},show,{Checks},log: ", Calls);
        CheckTold(NotInView);
    }

    [Fact]
    public void ATabInNoViewIsRefused()
    {
        _view.Tabs.Remove(_tab);
        Click();
        Assert.StartsWith("given back?,log: ", Calls);
        CheckTold(NotInView);
    }

    [Fact]
    public void AListedAppIsNamedOnlyWhenItsSavedNameIsListedToo()
    {
        (_seen, _appListed) = (ZSeen.Listed, true);
        Click();
        CheckTold(Listed);
        Assert.StartsWith("Notes is on the Hands off list", _told[0]);
    }

    [Fact]
    public void WithNoTrayARefusalIsOnlyLogged()
    {
        (_noTray, _pid) = (true, 60);
        Click();
        Assert.Equal(["given back?", "pid", $"log: {CloseRule.LogLine(OtherPid)}", $"listed? {App}"], _calls);
    }

    [Fact]
    public void IfItsTabCantShowTheErrorGetsOutAndItIsNeverAsked()
    {
        var before = Kept();
        _at[ShowAt] = () => throw new InvalidOperationException("show");
        Assert.Equal("show", Assert.Throws<InvalidOperationException>(Click).Message);
        Assert.Equal(Checks + ",show", Calls);
        Assert.Equal(before, Kept());
    }

    // ── Focus is quitting, or a crash give-back has started ──

    void Stop(bool quit)
    {
        if (quit) _quitting = true;
        else _releasing = true; // without WindowTab.GivenBack, which also covers it, so RedX's own check is tested
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnceItHasStartedNothingIsDone(bool quit)
    {
        Stop(quit);
        Click();
        Assert.Empty(_calls);
    }

    /// At each call up to the last read, whether or not the window also fails a check then. After that read, only
    /// the mark and the post are left.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WheneverItStartsNothingIsAskedLoggedOrTold(bool quit)
    {
        for (var i = 0; i < NowAt; i++)
            foreach (var change in new[] { null, "given back", "other pid", "other start", "listed", "tab gone" })
            {
                var t = new RedXTests();
                var kept = "";
                t._at[i] = () => { t.Stop(quit); if (change != null) t.Change(change); kept = t.Kept(); };
                t.Click();
                // At most the rest of that check: never a later step.
                Assert.StartsWith(t.Calls, i < ShowAt ? Checks : i == ShowAt ? Checks + ",show" : $"{Checks},show,{Checks}");
                Assert.True(t._calls.Count > i);
                Assert.Equal(kept, t.Kept());
            }
    }

    /// A crash give-back runs on another thread, so it can start just after any read of it. These are the reads
    /// that still say no. After the 7th, only the mark and the post are left.
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "given back?")]
    [InlineData(2, Checks)]
    [InlineData(3, Checks)] // the first check was Ready, but nothing is shown
    [InlineData(4, Checks + ",show")]
    [InlineData(5, Checks + ",show,given back?")]
    [InlineData(6, Checks + ",show," + Checks)]
    [InlineData(7, Full)]
    public void ACrashGiveBackThatStartsJustAfterAReadStopsTheNextStep(int reads, string calls)
    {
        _readStop = () => reads-- <= 0;
        Click();
        Assert.Equal(calls, Calls);
    }

    /// So the stop is read after the tab lists, and not before.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IfItStartsDuringTheLastReadOfTheTabsNothingIsAsked(bool quit)
    {
        _at[NowAt - 1] = () => _onTabs = () => Stop(quit);
        Click();
        Assert.Equal($"{Checks},show,{Checks}", Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IfItStartsWhileARefusalIsLoggedNothingIsTold(bool quit)
    {
        foreach (var at in new[] { 2, 3 }) // the log line, then whether the app is listed
        {
            var t = new RedXTests { _pid = 60 };
            t._at[at] = () => t.Stop(quit);
            t.Click();
            Assert.Equal(["given back?", "pid", $"log: {CloseRule.LogLine(OtherPid)}", $"listed? {App}"], t._calls);
        }
    }

    // ── Holds, with the list types the app uses ──

    [Fact]
    public void AViewHoldsATabOnlyWhileBothAreThere()
    {
        var s = State();
        Assert.True(s.Holds(_view, _tab));
        _otherView.Tabs.Add(_tab); // in two views
        Assert.True(s.Holds(_view, _tab));
        Assert.True(s.Holds(_otherView, _tab));
        _otherView.Tabs.Remove(_tab);
        _view.Tabs.Add(_tab); // twice in one view
        Assert.True(s.Holds(_view, _tab));
        _view.Tabs.Remove(_tab); // only one of them
        Assert.True(s.Holds(_view, _tab));
        Assert.False(s.Holds(null, _tab));
        Assert.False(s.Holds(_otherView, _tab)); // only another view has it
        _view.Tabs.Remove(_tab);
        Assert.False(s.Holds(_view, _tab));
        _view.Tabs.Add(_tab);
        Assert.True(s.Holds(_view, _tab));
        _views.Remove(_view); // a deleted view can still have its tabs
        Assert.False(s.Holds(_view, _tab));
        _views.Add(new View { Tabs = { _tab } }); // Undo puts back a new view, not that one
        Assert.False(s.Holds(_view, _tab));
    }
}
