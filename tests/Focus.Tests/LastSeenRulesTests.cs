using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// The overview's last-seen pictures (fractal PR 8b): gate order, drop of blank or late captures, throttle, the
/// 48-picture cap, scaling and the age label. LastSeen.cs (Win32) is pinned by source text only.
public class LastSeenRulesTests
{
    static readonly HandsOffList Maple = new(["MapleStory.exe"]);
    const uint Held = 42;

    /// Runs the gate with fakes that record each call, as HideRuleTests do.
    static (LastSeenEnd End, List<string> Calls) Run(PreviewFacts facts, HandsOffList? list = null, uint savedPid = Held,
        uint[]? pids = null, ZSeen? seen = ZSeen.Fine, bool visible = true, bool isProtected = false, bool scaled = false,
        bool adoptPid = false)
    {
        var calls = new List<string>();
        var queue = new Queue<uint>(pids ?? [Held, Held]);
        var end = LastSeenRules.Check(facts, list ?? Maple, savedPid,
            () => { calls.Add("pid"); return queue.Count > 1 ? queue.Dequeue() : queue.Peek(); },
            p => { calls.Add("seen"); return seen; },
            () => { calls.Add("visible"); return visible; },
            () => { calls.Add("protected"); return isProtected; },
            () => { calls.Add("scaled"); return scaled; }, adoptPid);
        return (end, calls);
    }

    static readonly PreviewFacts Notepad = new("notepad.exe");

    [Fact]
    public void AllChecksPassInOrder()
    {
        var (end, calls) = Run(Notepad);
        Assert.Equal(LastSeenEnd.Go, end);
        Assert.Equal(["pid", "seen", "visible", "protected", "scaled", "pid"], calls);
    }

    [Theory]
    [InlineData("MapleStory.exe")]
    [InlineData("maplestory.EXE")]
    [InlineData("?")]
    [InlineData("")]
    [InlineData(null)]
    public void HandsOffOrUnreadableTouchesNothing(string? exe)
    {
        foreach (var list in new[] { Maple, new HandsOffList([]) })
        {
            if (!list.Any && exe is { Length: > 1 }) continue; // a listed name is only Hands off while it's listed
            var (end, calls) = Run(new(exe), list);
            Assert.Equal(LastSeenEnd.NotLastSeen, end);
            Assert.Empty(calls);
        }
    }

    [Fact]
    public void AdminWebClosedReleasedAndStoppedHelperTouchNothing()
    {
        PreviewFacts[] none =
        [
            Notepad with { ViaHelper = true }, Notepad with { ViaHelper = true, Shown = true },
            Notepad with { Kind = PreviewKind.Web }, Notepad with { Kind = PreviewKind.Closed },
            Notepad with { Released = true }, Notepad with { HelperStopped = true },
        ];
        foreach (var f in none)
        {
            var (end, calls) = Run(f);
            Assert.Equal(LastSeenEnd.NotLastSeen, end);
            Assert.Empty(calls);
        }
    }

    [Fact]
    public void ShownWindowIsAskedAsIfHidden() => Assert.Equal(LastSeenEnd.Go, Run(Notepad with { Shown = true }).End);

    [Fact]
    public void OtherPidOrNoSavedPidStopsBeforeTheList()
    {
        var a = Run(Notepad, pids: [7]);
        Assert.Equal(LastSeenEnd.OtherPid, a.End);
        Assert.Equal(["pid"], a.Calls);
        var b = Run(Notepad, savedPid: 0, pids: [0]);
        Assert.Equal(LastSeenEnd.OtherPid, b.End);
        Assert.Equal(["pid"], b.Calls);
    }

    [Fact]
    public void TheTaskbarGatesATabWithNoSavedPidOnTheWindowsPid()
    {
        Assert.Equal(LastSeenEnd.Go, Run(Notepad, savedPid: 0, adoptPid: true).End);
        var listed = Run(Notepad, savedPid: 0, seen: ZSeen.Listed, adoptPid: true);
        Assert.Equal(LastSeenEnd.HandsOff, listed.End);
        Assert.Equal(["pid", "seen"], listed.Calls);
        Assert.Equal(LastSeenEnd.HandsOff, Run(Notepad, savedPid: 0, seen: null, adoptPid: true).End); // unreadable
        Assert.Equal(LastSeenEnd.OtherPid, Run(Notepad, savedPid: 0, pids: [0], adoptPid: true).End); // window gone
        Assert.Equal(LastSeenEnd.OtherPid, Run(Notepad, savedPid: 0, pids: [Held, 9], adoptPid: true).End);
        Assert.Equal(LastSeenEnd.OtherPid, Run(Notepad, pids: [7], adoptPid: true).End); // a saved pid still rules
    }

    [Theory]
    [InlineData(ZSeen.Listed)]
    [InlineData(ZSeen.Unknown)]
    [InlineData(null)]
    public void ListSaysNoStopsBeforeAnyWindowCall(ZSeen? seen)
    {
        var (end, calls) = Run(Notepad, seen: seen);
        Assert.Equal(LastSeenEnd.HandsOff, end);
        Assert.Equal(["pid", "seen"], calls);
    }

    [Fact]
    public void HeldUnknownMayBeAsked() => Assert.Equal(LastSeenEnd.Go, Run(Notepad, seen: ZSeen.HeldUnknown).End);

    [Fact]
    public void HiddenProtectedOrScaledGivesNoPicture()
    {
        var hidden = Run(Notepad, visible: false);
        Assert.Equal(LastSeenEnd.NotVisible, hidden.End);
        Assert.Equal(["pid", "seen", "visible"], hidden.Calls);
        var prot = Run(Notepad, isProtected: true);
        Assert.Equal(LastSeenEnd.Protected, prot.End);
        Assert.DoesNotContain("scaled", prot.Calls);
        Assert.Equal(LastSeenEnd.Scaled, Run(Notepad, scaled: true).End);
    }

    [Fact]
    public void PidChangedAfterTheChecksStops()
    {
        var (end, calls) = Run(Notepad, pids: [Held, 9]);
        Assert.Equal(LastSeenEnd.OtherPid, end);
        Assert.Equal(["pid", "seen", "visible", "protected", "scaled", "pid"], calls);
    }

    [Fact]
    public void BlankOrLateCapturesAreDropped()
    {
        Assert.Equal(LastSeenEnd.Blank, LastSeenRules.Finish(false, true));
        Assert.Equal(LastSeenEnd.Blank, LastSeenRules.Finish(false, false));
        Assert.Equal(LastSeenEnd.Late, LastSeenRules.Finish(true, false));
        Assert.Equal(LastSeenEnd.Kept, LastSeenRules.Finish(true, true));
    }

    [Fact]
    public void RefusedWindowsLoseTheirPicture()
    {
        LastSeenEnd[] drop = [LastSeenEnd.NotLastSeen, LastSeenEnd.OtherPid, LastSeenEnd.HandsOff, LastSeenEnd.Protected];
        Assert.All(drop, e => Assert.True(LastSeenRules.Drops(e)));
        Assert.All(Enum.GetValues<LastSeenEnd>().Except(drop), e => Assert.False(LastSeenRules.Drops(e)));
        // A window pictured earlier that is now protected, listed or another app's: the gate's answer drops it.
        var s = new LastSeenStore<int, string>();
        foreach (var (end, i) in new[] { Run(Notepad, isProtected: true).End, Run(new("MapleStory.exe")).End, Run(Notepad, pids: [7]).End }.Select((e, i) => (e, i)))
        {
            s.Put(i, "old", 0);
            if (LastSeenRules.Drops(end)) s.Forget(i);
            Assert.Null(s.Get(i));
        }
        Assert.False(LastSeenRules.Drops(Run(Notepad, visible: false).End)); // only hidden: keeps it
    }

    [Fact]
    public void RefusalDuringACaptureStoresNothing()
    {
        var s = new LastSeenStore<int, string>();
        s.Put(1, "old", 0);
        var v = s.Begin(1);
        s.Forget(1); // a second gate run refused the window while the first capture ran
        Assert.False(s.PutIf(1, v, "late", 10));
        Assert.Null(s.Get(1));
        Assert.Equal(0, s.Running);
    }

    [Fact]
    public void OverlappingCapturesStoreOnlyTheLatest()
    {
        var s = new LastSeenStore<int, string>();
        var first = s.Begin(1);
        var second = s.Begin(1); // the overview opened while the throttled capture ran
        Assert.False(s.PutIf(1, first, "first", 10));
        s.End(1, first); // doesn't end the newer one
        Assert.True(s.PutIf(1, second, "second", 20));
        Assert.Equal(("second", 20L), s.Get(1));
        // Either order: the older one coming back last can't replace it.
        var third = s.Begin(1);
        var fourth = s.Begin(1);
        Assert.True(s.PutIf(1, fourth, "fourth", 30));
        Assert.False(s.PutIf(1, third, "third", 40));
        Assert.Equal(("fourth", 30L), s.Get(1));
        Assert.Equal(0, s.Running);
    }

    [Fact]
    public void EvictionKeepsARunningCapture()
    {
        var s = new LastSeenStore<int, string>(capacity: 1);
        s.Put(1, "a", 0);
        var v = s.Begin(1);
        s.Put(2, "b", 1); // evicts 1's picture, not its running capture
        Assert.True(s.PutIf(1, v, "a2", 2));
        Assert.Equal(("a2", 2L), s.Get(1));
    }

    [Fact]
    public void ThrottleOncePerMinuteOnlyInFrontAndIdle()
    {
        var t = new LastSeenThrottle<int>();
        Assert.False(t.Due(1, 0, inFront: false, busy: false));
        Assert.False(t.Due(1, 0, inFront: true, busy: true));
        Assert.Equal(0, t.Count); // a refusal isn't a try
        Assert.True(t.Due(1, 0, true, false));
        Assert.False(t.Due(1, 59_999, true, false));
        Assert.True(t.Due(2, 59_999, true, false)); // per window
        Assert.True(t.Due(1, 60_000, true, false));
        t.Forget(1);
        Assert.True(t.Due(1, 60_001, true, false));
    }

    [Fact]
    public void OverviewOpeningTriesAtOnce()
    {
        var t = new LastSeenThrottle<int>();
        Assert.True(t.Due(1, 0, true, false));
        Assert.True(t.Due(1, 10, inFront: false, busy: true, overviewOpening: true));
        Assert.False(t.Due(1, 20, true, false)); // and counts as a try
    }

    [Fact]
    public void ThrottleDropsOldTriesWhenFull()
    {
        var t = new LastSeenThrottle<int>(1000);
        for (var i = 0; i < 256; i++) t.Due(i, 0, true, false);
        t.Due(999, 5000, true, false);
        Assert.Equal(1, t.Count);
    }

    [Fact]
    public void StoreKeeps48DroppingTheLeastRecentlyUsed()
    {
        var s = new LastSeenStore<int, string>();
        for (var i = 0; i < 48; i++) s.Put(i, $"p{i}", i);
        Assert.Equal(48, s.Count);
        Assert.Equal(("p0", 0L), s.Get(0)); // 0 is now the most recently used
        s.Put(100, "new", 100);
        Assert.Equal(48, s.Count);
        Assert.Null(s.Get(1));
        Assert.NotNull(s.Get(0));
        s.Put(0, "again", 200); // replacing keeps one entry
        Assert.Equal(("again", 200L), s.Get(0));
        Assert.Equal(48, s.Count);
        s.Forget(0);
        Assert.Null(s.Get(0));
        Assert.Equal(47, s.Count);
    }

    [Theory]
    [InlineData(1920, 1080, 480, 270)]
    [InlineData(480, 300, 480, 300)]
    [InlineData(300, 900, 160, 480)]
    [InlineData(1080, 3840, 135, 480)] // a portrait window on a turned 4K screen
    [InlineData(480, 480, 480, 480)]
    [InlineData(4000, 1, 480, 1)]
    public void ScaledIntoA480Square(int w, int h, int ew, int eh) => Assert.Equal((ew, eh), LastSeenRules.Scaled(w, h));

    [Theory]
    [InlineData(0, "as seen just now")]
    [InlineData(59_999, "as seen just now")]
    [InlineData(60_000, "as seen 1 min ago")]
    [InlineData(180_000, "as seen 3 min ago")]
    [InlineData(3_599_999, "as seen 59 min ago")]
    [InlineData(3_600_000, "as seen 1 hour ago")]
    [InlineData(7_200_000, "as seen 2 hours ago")]
    [InlineData(86_400_000, "as seen 1 day ago")]
    [InlineData(3 * 86_400_000L, "as seen 3 days ago")]
    [InlineData(-5_000, "as seen just now")] // a clock that went back
    public void AgeLabel(long age, string label) => Assert.Equal(label, LastSeenRules.AgeLabel(1_000_000_000 - age, 1_000_000_000));

    static string Src([CallerFilePath] string me = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src"));

    /// CaptureAsync's only callers are the taskbar preview (ViewWindow.Thumbnail.cs) and LastSeen.Capture, and
    /// nothing in src calls DwmRegisterThumbnail yet (OverviewThumbs.Register will be the only one).
    [Fact]
    public void CaptureCallSitesArePinned()
    {
        var files = Directory.GetFiles(Src(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToDictionary(f => Path.GetRelativePath(Src(), f).Replace('\\', '/'), f => File.ReadAllText(f).ReplaceLineEndings("\n"));
        var capture = files.SelectMany(p => Regex.Matches(Regex.Replace(p.Value, "//.*", ""), @"\bCaptureAsync\b").Select(_ => p.Key)).ToList();
        Assert.Equal(["Focus/IconicBitmaps.cs", "Focus/LastSeen.cs", "Focus/ViewWindow.Thumbnail.cs"], capture.Order());
        Assert.Equal(["Focus/OverviewThumbs.cs"], files.Where(p => p.Value.Contains("DwmRegisterThumbnail(")).Select(p => p.Key)); // 8a: its one call site
        Assert.Equal(["Focus/IconicBitmaps.cs"], files.Where(p => p.Value.Contains("PrintWindow(")).Select(p => p.Key));
    }

    [Theory]
    [InlineData(0)] // NotLastSeen
    [InlineData(1)] // OtherPid
    [InlineData(2)] // HandsOff
    public void ARefusedWindowIsAskedNothingForTheTaskbar(int which)
    {
        var end = new[] { LastSeenEnd.NotLastSeen, LastSeenEnd.OtherPid, LastSeenEnd.HandsOff }[which];
        Func<bool> never = () => throw new InvalidOperationException("asked");
        Assert.NotNull(LastSeenRules.TaskbarCard(end, never, never));
    }

    [Fact]
    public void AHiddenWindowMayKeepItsPictureUnlessProtectedOrScaled()
    {
        Assert.Null(LastSeenRules.TaskbarCard(LastSeenEnd.Go, () => true, () => true));
        Assert.Null(LastSeenRules.TaskbarCard(LastSeenEnd.NotVisible, () => false, () => false));
        Assert.StartsWith("Protected", LastSeenRules.TaskbarCard(LastSeenEnd.NotVisible, () => true, () => false));
        Assert.StartsWith("Scaled", LastSeenRules.TaskbarCard(LastSeenEnd.NotVisible, () => false, () => true));
    }

    /// LastSeen.Capture's first statement is the gate, the capture runs only on Go, and the gate's first line is
    /// OverviewRules.Preview.
    [Fact]
    public void GateComesFirst()
    {
        var src = File.ReadAllText(Path.Combine(Src(), "Focus", "LastSeen.cs")).ReplaceLineEndings("\n");
        var body = src[src.IndexOf("static async Task<LastSeenEnd> Capture(", StringComparison.Ordinal)..];
        body = body[(body.IndexOf('{') + 1)..].TrimStart();
        // Nothing but locals before the gate; then the gate with its arguments exactly as they are (each lambda
        // asks the window itself, Protected isn't inverted), so a changed argument fails here.
        Assert.StartsWith("""
            var hwnd = tab.Hwnd;
                    LastSeenEnd end;
                    try
                    {
                        end = Gate(tab, viewHwnd);
                    }
            """.ReplaceLineEndings("\n"), body);
        Assert.Contains("""
            public static LastSeenEnd Gate(WindowTab tab, IntPtr viewHwnd, bool adoptPid = false) =>
                    LastSeenRules.Check(Facts(tab), Settings.Current.HandsOffApps, tab.Saved.Pid,
                        () => Native.GetPid(tab.Hwnd), pid => HandsOff.LookPid(pid, tab.Saved.Pid),
                        () => Native.IsWindowVisible(tab.Hwnd) && !Native.IsIconic(tab.Hwnd),
                        () => IconicBitmaps.Protected(tab.Hwnd),
                        () => IconicBitmaps.Virtualized(tab.Hwnd, Native.GetDpiForWindow(viewHwnd)), adoptPid);
            """.ReplaceLineEndings("\n"), src);
        // The taskbar preview asks the same gate before any call of its own on the window, and Capturable asks it first.
        var thumb = File.ReadAllText(Path.Combine(Src(), "Focus", "ViewWindow.Thumbnail.cs"));
        var no = thumb[thumb.IndexOf("string? NoPicture(", StringComparison.Ordinal)..];
        Assert.True(no.IndexOf("LastSeen.Gate(", StringComparison.Ordinal) < no.IndexOf("IconicBitmaps.", StringComparison.Ordinal));
        Assert.Contains("bool Capturable(WindowTab win) => !win.Released && NoPicture(win) == null", thumb);
        int drop = body.IndexOf("if (LastSeenRules.Drops(end)) _pictures.Forget(hwnd);", StringComparison.Ordinal);
        int go = body.IndexOf("if (end != LastSeenEnd.Go) return end;", StringComparison.Ordinal);
        Assert.True(drop > 0 && drop < go && go < body.IndexOf("IconicBitmaps.CaptureAsync(", StringComparison.Ordinal));
        Assert.Contains("end = LastSeenRules.Finish(small != null, !tab.Released && stillHere());", body);
        Assert.Contains("if (end == LastSeenEnd.Kept && !_pictures.PutIf(hwnd, version, small!, Environment.TickCount64)) end = LastSeenEnd.Late;", body);
        Assert.DoesNotContain("_pictures.Put(", body);
        int begin = body.IndexOf("var version = _pictures.Begin(hwnd);", StringComparison.Ordinal);
        Assert.True(go < begin && begin < body.IndexOf("IconicBitmaps.CaptureAsync(", StringComparison.Ordinal));
        // A gate that throws drops the old picture too.
        var gateCatch = body[body.IndexOf("catch (Exception ex)", StringComparison.Ordinal)..];
        Assert.StartsWith("catch (Exception ex)\n        {\n            // Fails closed", gateCatch);
        Assert.Contains("_pictures.Forget(hwnd);", gateCatch[..gateCatch.IndexOf("return LastSeenEnd.NotLastSeen;", StringComparison.Ordinal)]);
        Assert.DoesNotContain("CurrentDispatcher", src);
        // Facts reads Focus's records only: no call on the window.
        var facts = src[src.IndexOf("static PreviewFacts Facts(", StringComparison.Ordinal)..];
        facts = facts[..facts.IndexOf(';')];
        Assert.DoesNotMatch(@"Native\.|IconicBitmaps\.|HandsOff\.", facts);

        var rules = File.ReadAllText(Path.Combine(Src(), "Focus", "LastSeenRules.cs")).ReplaceLineEndings("\n");
        var check = rules[rules.IndexOf("public static LastSeenEnd Check(", StringComparison.Ordinal)..];
        check = check[(check.IndexOf('{') + 1)..].TrimStart();
        Assert.StartsWith("if (OverviewRules.Preview(", check);
    }

    /// Only the overview's wiring (ViewManager.Overview.cs, 9a) calls Refresh, OverviewOpening, or ViewLeaving; it
    /// checks the setting before a background refresh (OverviewKeysTests.RefreshOnlyWhileTheSettingIsOn).
    [Fact]
    public void OnlyTheOverviewCaptures()
    {
        var callers = Directory.GetFiles(Path.Combine(Src(), "Focus"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith("LastSeen.cs") && Regex.IsMatch(File.ReadAllText(f), @"LastSeen\.(Refresh|OverviewOpening|ViewLeaving)\("))
            .Select(Path.GetFileName);
        Assert.Equal(["ViewManager.Overview.cs"], callers);
    }

    [Fact]
    public void ViewSwitch_captures_outgoing_view_before_hiding_through_gate_and_throttle()
    {
        var viewWin = File.ReadAllText(Path.Combine(Src(), "Focus", "ViewWindow.xaml.cs")).ReplaceLineEndings("\n");
        var switchTo = viewWin[viewWin.IndexOf("public void SwitchTo(", StringComparison.Ordinal)..];
        switchTo = switchTo[..switchTo.IndexOf("void WireList(", StringComparison.Ordinal)];
        int cap = switchTo.IndexOf("_views.CaptureLeaving(old);", StringComparison.Ordinal);
        int suspend = switchTo.IndexOf("Suspend(old);", StringComparison.Ordinal);
        Assert.True(cap > 0 && cap < suspend, "SwitchTo must capture outgoing view before Suspend hides it");

        var hideView = viewWin[viewWin.IndexOf("public void HideView()", StringComparison.Ordinal)..];
        hideView = hideView[..hideView.IndexOf("public void Destroy()", StringComparison.Ordinal)];
        int hideCap = hideView.IndexOf("_views.CaptureLeaving(_ws);", StringComparison.Ordinal);
        int hideSuspend = hideView.IndexOf("Suspend(_ws);", StringComparison.Ordinal);
        Assert.True(hideCap > 0 && hideCap < hideSuspend, "HideView must capture view before Suspend hides it");

        var overview = File.ReadAllText(Path.Combine(Src(), "Focus", "ViewManager.Overview.cs")).ReplaceLineEndings("\n");
        var captureLeaving = overview[overview.IndexOf("internal void CaptureLeaving(Workspace ws)", StringComparison.Ordinal)..];
        captureLeaving = captureLeaving[..captureLeaving.IndexOf("public void ToggleOverview(", StringComparison.Ordinal)];
        Assert.Contains("LastSeen.ViewLeaving(onScreen, h.Handle, _dragHwnd != IntPtr.Zero, t => FindWindowTab(t.Hwnd)?.Tab == t);", captureLeaving);

        var lastSeen = File.ReadAllText(Path.Combine(Src(), "Focus", "LastSeen.cs")).ReplaceLineEndings("\n");
        var viewLeaving = lastSeen[lastSeen.IndexOf("public static void ViewLeaving(", StringComparison.Ordinal)..];
        viewLeaving = viewLeaving[..viewLeaving.IndexOf("public static LastSeenEnd Gate(", StringComparison.Ordinal)];
        Assert.Contains("_throttle.Due(tab.Hwnd, Environment.TickCount64, true, busy)", viewLeaving);
        Assert.Contains("_ = Capture(tab, viewHwnd, () => stillHere(tab));", viewLeaving);
    }
}
