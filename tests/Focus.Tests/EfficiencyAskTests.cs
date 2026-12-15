using FocusApp;
using Xunit;
using static FocusApp.EfficiencyRule;

namespace Focus.Tests;

/// Decision 18 for power saving: a visibility check fails the test if it gets a listed or unknown window.
/// Nothing here is a real window or process.
public class EfficiencyAskTests
{
    const uint App = 10, Other = 11, Game = 12, NoName = 13;

    readonly HandsOffList _list = new(["game.exe"]);
    readonly Dictionary<uint, string?> _names = new()
    {
        [App] = "app.exe", [Other] = "other.exe", [Game] = "game.exe", [NoName] = null,
    };
    /// Each window's pid now (none: it's gone), and those on screen.
    readonly Dictionary<IntPtr, uint> _pids = new();
    readonly HashSet<IntPtr> _shown = new();
    /// Held windows, with their saved pids: the only ones that may be asked without a name.
    readonly Dictionary<uint, List<IntPtr>> _held = new();
    readonly List<IntPtr> _asked = new();
    readonly List<uint> _named = new();

    uint PidOf(IntPtr h) => _pids.GetValueOrDefault(h);
    string? Exe(uint pid) { _named.Add(pid); return _names.GetValueOrDefault(pid); }

    bool Visible(IntPtr h)
    {
        var pid = PidOf(h);
        var name = _names.GetValueOrDefault(pid);
        Assert.False(_list.Matches(name), $"asked listed window {h}");
        Assert.True(pid != 0 && (!string.IsNullOrEmpty(name) || _held.TryGetValue(pid, out var own) && own.Contains(h)),
            $"asked unknown window {h}");
        _asked.Add(h);
        return _shown.Contains(h);
    }

    IntPtr Window(int h, uint pid, bool held = false, bool shown = false)
    {
        _pids[h] = pid;
        if (shown) _shown.Add(h);
        if (held) Hold(h, pid);
        return h;
    }

    void Hold(IntPtr h, uint pid)
    {
        if (!_held.TryGetValue(pid, out var list)) _held[pid] = list = [];
        list.Add(h);
    }

    HeldLook Look(uint pid) => Held(_list, pid, _held.GetValueOrDefault(pid) ?? [], PidOf, Exe, Visible);
    bool May(uint pid) => MaySlow(_list, pid, _held.GetValueOrDefault(pid) ?? [], PidOf, Exe);
    HashSet<uint> Used(params uint[] wanted) =>
        InUse(_pids.Keys.ToList(), wanted.ToHashSet(), _held, _list, PidOf, Exe, Visible);

    [Theory]
    [InlineData(App, false, HeldLook.Hidden)]
    [InlineData(App, true, HeldLook.Shown)]
    [InlineData(NoName, false, HeldLook.Hidden)] // held, with the saved pid: may be asked
    [InlineData(NoName, true, HeldLook.Shown)]
    [InlineData(Game, true, HeldLook.HandsOff)]  // listed since it was held
    public void HeldWindowsAreCheckedBeforeTheyAreAsked(uint pid, bool shown, HeldLook expected)
    {
        Window(1, pid, held: true, shown);
        Assert.Equal(expected, Look(pid));
        Assert.Equal(pid == Game ? 0 : 1, _asked.Count);
    }

    [Fact]
    public void AReusedHandleOrAGoneWindowIsNotAsked()
    {
        Hold(1, App); // gone
        foreach (var (h, pid) in new[] { (2, Game), (3, NoName), (4, Other) }) { Window(h, pid, shown: true); Hold(h, App); }
        Assert.Equal(HeldLook.Gone, Look(App));
        Assert.False(May(App)); // the pid can be another process's now
        Assert.Empty(_asked);
        Window(5, App, held: true);
        Assert.Equal(HeldLook.Hidden, Look(App)); // it still has one of its own
        Window(6, App, held: true, shown: true);
        Assert.Equal(HeldLook.Shown, Look(App));
        Assert.Equal(new IntPtr[] { 5, 5, 6 }, _asked);
        Assert.Equal(HeldLook.Gone, Held(_list, 0, [1], PidOf, Exe, Visible)); // pid 0 isn't a process
    }

    [Fact]
    public void AnAppListedBetweenTwoOfItsWindowsIsNotAskedAgain()
    {
        Window(1, App, held: true);
        Window(2, App, held: true, shown: true);
        Assert.Equal(HeldLook.HandsOff, Held(_list, App, _held[App], PidOf, Exe, h => { var v = Visible(h); _list.Add("app.exe"); return v; }));
        Assert.Equal(new IntPtr[] { 1 }, _asked);
        Assert.False(May(App));
        _list.Remove("app.exe"); // not stuck
        Assert.Equal(HeldLook.Shown, Look(App));
        Assert.True(May(App));
    }

    [Fact]
    public void OnlyWantedProcessesWindowsAreLookedAt()
    {
        Window(1, Game, shown: true);
        Window(2, NoName, shown: true);
        Window(3, Other, held: true, shown: true); // held, but not wanted
        Window(4, App, held: true);
        Window(5, App);
        Assert.Empty(Used(App));
        Assert.Equal(new IntPtr[] { 4, 5 }, _asked);
        Assert.Equal(new[] { App, App }, _named); // nor is another process's name looked up
    }

    [Fact]
    public void AShownWindowThatIsNotHeldCountsForItsOwnProcessOnly()
    {
        Window(1, App, held: true);
        Window(2, Other, held: true);
        Window(3, Other, shown: true);
        Window(4, Other, shown: true); // in use already: not asked
        Assert.Equal([Other], Used(App, Other));
        Assert.DoesNotContain(new IntPtr(4), _asked);
    }

    [Fact]
    public void AnAppFocusCantTellAboutIsInUseAndTheOthersAreNotAffected()
    {
        Window(1, NoName, held: true);
        Window(2, App, held: true);
        Window(3, Game, held: true);
        Assert.Equal([Game], Used(NoName, App, Game)); // only held windows: the saved pid is enough
        Window(4, NoName);                             // not held, so it can't be asked
        for (var i = 0; i < 3; i++) Assert.Equal([NoName, Game], Used(NoName, App, Game));
        Assert.True(May(App));
        Assert.False(May(NoName)); // never slowed down without a name
        _names[NoName] = "late.exe"; // readable later
        Assert.Equal([Game], Used(NoName, App, Game));
        Assert.True(May(NoName));
    }

    [Fact]
    public void AWindowHeldUnderAnotherPidIsNotTakenAsHeld()
    {
        Window(1, NoName, held: true);
        Window(2, NoName, shown: true);
        Hold(2, App); // its handle was reused by the unknown process
        Assert.Equal([NoName], Used(NoName));
        Assert.DoesNotContain(new IntPtr(2), _asked);
    }

    [Fact]
    public void AnEmptyWindowListSaysNothing()
    {
        Assert.Equal([App, Other], Used(App, Other));
        Window(1, Other);
        Assert.Empty(Used(App)); // a list without any of its windows does
        Assert.Empty(_asked);
    }

    [Fact]
    public void AnEmptyHandsOffListAllowsEveryWindowWithoutANameLookup()
    {
        Window(1, NoName, held: true);
        Window(2, NoName, shown: true);
        var none = new HandsOffList([]);
        Func<uint, string?> fail = _ => throw new Xunit.Sdk.XunitException("looked up a name");
        Assert.Equal(HeldLook.Hidden, Held(none, NoName, _held[NoName], PidOf, fail, _ => false));
        Assert.Equal([NoName], InUse([1, 2], new HashSet<uint> { NoName }, _held, none, PidOf, fail, h => h == 2));
    }

    [Theory]
    [InlineData(ZSeen.Fine, true, true)]
    [InlineData(ZSeen.Fine, false, false)]
    [InlineData(ZSeen.Listed, false, true)]  // not asked, so it counts
    [InlineData(ZSeen.Unknown, false, true)]
    [InlineData(null, true, false)]          // gone
    public void AShownWindowIsAskedItsParentOnlyIfItMayBe(ZSeen? seen, bool topLevel, bool counts) =>
        Assert.Equal(counts, ShownCounts(seen, () => { Assert.Equal(ZSeen.Fine, seen); return topLevel; }));

    [Theory]
    [InlineData("app.exe", "app", Reopen.Open)]
    [InlineData("APP.EXE", "app", Reopen.Open)]
    [InlineData("app.exe", "?", Reopen.Open)]    // an old record without a name
    [InlineData("game.exe", "game", Reopen.Wait)] // listed after it was slowed down
    [InlineData("game.exe", "?", Reopen.Wait)]
    [InlineData("game.exe", "app", Reopen.Gone)] // the pid was reused, by a game
    [InlineData("other.exe", "app", Reopen.Gone)]
    [InlineData("", "app", Reopen.Wait)]
    [InlineData(null, "app", Reopen.Gone)]       // it ended
    public void AProcessOfTheLastRunIsOpenedOnlyIfItsNameAllowsIt(string? now, string recorded, Reopen expected)
    {
        var names = new Dictionary<uint, string> { [Other] = "other.exe" };
        if (now != null) names[App] = now;
        Assert.Equal(expected, MayReopen(_list, names, App, recorded));
    }

    [Fact]
    public void AProcessOfTheLastRunWaitsUntilItMayBeOpened()
    {
        var none = new Dictionary<uint, string>(); // the process list can't be read
        for (var i = 0; i < 3; i++) Assert.Equal(Reopen.Wait, MayReopen(_list, none, App, "app"));
        var names = new Dictionary<uint, string> { [App] = "app.exe" };
        Assert.Equal(Reopen.Open, MayReopen(_list, names, App, "app"));
        _list.Add("app.exe");
        Assert.Equal(Reopen.Wait, MayReopen(_list, names, App, "app"));
        _list.Remove("app.exe");
        Assert.Equal(Reopen.Open, MayReopen(_list, names, App, "app"));
    }
}
