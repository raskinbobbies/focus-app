using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// A frame-off window is never left uncut over Focus's top bar and pane strips (owner, build fractal-e: the app put
/// its whole-window shape back after Focus's cut, blank bands where the tabs were). Review-284 M1, M2, L1-L4.
public class CropLostTests
{
    const long Now = 1_000_000;
    static readonly CropRules.Box Asked = new(9, 80, 1389, 986); // a cropped window: title bar and borders cut

    // ── Which region counts as lost ──

    [Theory]
    [InlineData(true, 0, 0, 1398, 995, true)]     // the app's whole-window shape (owner log: 0,0,W,H)
    [InlineData(true, 9, 79, 1389, 986, true)]    // top one pixel above: the title bar shows
    [InlineData(true, 9, 80, 1389, 987, true)]    // bottom past the ask: #283's overflow cut lost (N1)
    [InlineData(true, 8, 80, 1389, 986, true)]    // a frameless window's invisible border back (L1)
    [InlineData(true, 9, 80, 1390, 986, true)]
    [InlineData(true, 9, 80, 1389, 986, false)]   // Focus's crop
    [InlineData(true, 12, 80, 1386, 980, false)]  // Focus's crop cut to the app's rounded shape: inside the ask
    [InlineData(false, 9, 80, 1389, 986, true)]   // no region at all: nothing cuts the bar
    public void ARegionReachingPastTheAskOnAnyEdgeIsLost(bool hasRegion, int l, int t, int r, int b, bool lost) =>
        Assert.Equal(lost, CropRules.CropLost(hasRegion, new(l, t, r, b), Asked));

    // ── What a check does ──

    [Theory]
    [InlineData(true, false, 0, CropRules.LostCrop.Held)]
    [InlineData(true, false, 1, CropRules.LostCrop.Held)]
    [InlineData(true, true, 0, CropRules.LostCrop.Recut)]   // first loss: cut again
    [InlineData(true, true, 1, CropRules.LostCrop.GiveUp)]  // lost again right after: fractal-d's title bar and frame
    [InlineData(true, true, 5, CropRules.LostCrop.GiveUp)]
    [InlineData(false, true, 0, CropRules.LostCrop.Skip)]   // not shown here now: nothing done (L2)
    [InlineData(false, true, 1, CropRules.LostCrop.Skip)]   // never a give-up on a read taken while hidden
    [InlineData(false, false, 0, CropRules.LostCrop.Skip)]
    public void ALostCropIsCutOnceMoreThenGivenUpOnlyWhileShown(bool shown, bool lost, int inARow, CropRules.LostCrop want) =>
        Assert.Equal(want, CropRules.AfterLayoutCheck(shown, lost, inARow));

    [Fact]
    public void AShownLostCropIsNeverLeftAsHeld()
    {
        for (var n = 0; n < 10; n++) Assert.NotEqual(CropRules.LostCrop.Held, CropRules.AfterLayoutCheck(true, true, n));
        Assert.InRange(CropRules.MaxRecuts, 1, 3); // bounded: no fight loop
    }

    // ── M1: timed from the last layout of a burst ──

    /// The timer started at the first layout of a burst and waited CheckWaitMs, re-asking, while later layouts
    /// pushed lastLayoutAt back: when does it read the region?
    static long FireTime(params long[] layouts)
    {
        var now = layouts[0];
        long Last() => layouts.Where(t => t <= now).Max();
        while (CropRules.CheckWaitMs(Last(), now) is var wait and > 0) now += wait;
        return now;
    }

    [Theory]
    [InlineData(new long[] { 0 })]
    [InlineData(new long[] { 0, 100, 200 })]          // a drag: the read waits for the last move
    [InlineData(new long[] { 0, 249 })]               // the M1 case: a re-set just before the first timer was due
    [InlineData(new long[] { 0, 240, 480, 720, 960 })]
    public void TheCheckIsDueOnlyCheckMsAfterTheLastLayout(long[] layouts)
    {
        var fired = FireTime(layouts);
        Assert.True(fired >= layouts.Max() + CropRules.CropCheckMs, $"read at {fired}, last layout {layouts.Max()}");
        Assert.True(fired <= layouts.Max() + CropRules.CropCheckMs + 1);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(CropRules.CropCheckMs - 1, false)]
    [InlineData(CropRules.CropCheckMs, true)]
    [InlineData(CropRules.CropCheckMs + 500, true)]
    public void CheckDueAndWaitAgree(long since, bool due)
    {
        Assert.Equal(due, CropRules.CheckDue(Now - since, Now));
        Assert.Equal(due, CropRules.CheckWaitMs(Now - since, Now) == 0);
        if (!due) Assert.Equal(CropRules.CropCheckMs - since, CropRules.CheckWaitMs(Now - since, Now));
    }

    // ── M2: given up stays given up this run ──

    [Fact]
    public void AGivenUpWindowIsNeverCroppedAgainThisRunEvenWithNoRegionAndTheFrameOn()
    {
        // The cycle review-284 M2 found: no region, frame back on, never re-cropped before. Allowed without the flag.
        Assert.True(CropRules.MayCropAgain(false, false, true, false, frameOff: false, regionNow: false, Now, 0));
        Assert.False(CropRules.MayCropAgain(false, false, true, false, frameOff: false, regionNow: false, Now, 0, cropLost: true));
        Assert.False(CropRules.MayCropAgain(false, false, true, false, false, false, Now, Now - 60_000, cropLost: true));
        Assert.True(CropRules.StaysGivenUp(true));
        Assert.False(CropRules.StaysGivenUp(false));
    }

    [Theory]
    [InlineData(true, false)]  // even if CanCrop came back some other way: frameless is refused too
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AGivenUpWindowKeepsItsFrameThisRun(bool canCrop, bool showsThrough)
    {
        Assert.Equal("crop lost after every cut earlier this run", CropRules.FrameOnWhy(canCrop, showsThrough, cropLost: true));
        Assert.Null(CropRules.FrameOnWhy(true, false, cropLost: false));
    }

    [Fact]
    public void TheLogLineHasTheProcessNameOnly()
    {
        Assert.Equal("crop lost after layout [brave]: the app's own region left it uncut (once), cut again",
            CropRules.LostLine("brave", CropRules.LostCrop.Recut, 1));
        Assert.Equal("crop lost after layout [Spotify]: the app's own region left it uncut (2 times), title bar shown with its frame for the rest of this run",
            CropRules.LostLine("Spotify", CropRules.LostCrop.GiveUp, 2));
    }

    // ── Wiring ──

    [Fact]
    public void TheCheckReadsOnlyTheRegionOfAShownWindowFocusCrops()
    {
        var guard = Read("WindowGuard.cs");
        var check = Body(guard, "internal CropRules.LostCrop CheckCropAfterLayout(bool shown)");
        var skip = check.IndexOf("if (!shown) { _lostInARow = 0; return CropRules.LostCrop.Skip; }", StringComparison.Ordinal);
        // Hands off and admin windows are turned away before any call takes the handle.
        var gate = check.IndexOf("|| WindowGuard.Releasing || HandsOff.Pid(Pid) || !StillSameWindow()) return CropRules.LostCrop.Held;", StringComparison.Ordinal);
        var read = check.IndexOf("Native.GetWindowRgnBox(h, out var box)", StringComparison.Ordinal);
        Assert.True(skip >= 0 && gate > skip && read > gate);
        Assert.Contains("ViaHelper", check[..gate]);
        // Given up for the run, flag first, then Disown.
        var flag = check.IndexOf("CropLostThisRun = true;", StringComparison.Ordinal);
        Assert.True(flag > read && check.IndexOf("WindowGuard.Disown(this);", StringComparison.Ordinal) > flag);
        Assert.DoesNotContain("SetWindowRgn", check);
        Assert.DoesNotContain("SetWindowPos", check);
        var recheck = Body(guard, "internal void RecheckCanCrop()");
        Assert.Contains("CropRules.StaysGivenUp(CropLostThisRun)", recheck);
        Assert.Contains(", _recropAt, CropLostThisRun)", recheck);
    }

    [Fact]
    public void EveryFrameOffLayoutIsCheckedOncePerViewAfterTheLastLayout()
    {
        var code = Read("ViewWindow.xaml.cs");
        Assert.Contains("if (cropped || _asked?.How == FramelessHow)\n        {\n            ScheduleCropCheck(win);", Body(code, "void PlaceShown("));
        var schedule = Body(code, "void ScheduleCropCheck(");
        Assert.Contains("_lastFrameOffLayoutAt = Environment.TickCount64;", schedule);
        Assert.Contains("if (_cropCheckRunning) return;", schedule);
        Assert.Contains("while (CropRules.CheckWaitMs(_lastFrameOffLayoutAt, Environment.TickCount64) is var wait and > 0)", schedule);
        var run = Body(code, "void RunCropChecks()");
        Assert.Contains("var shown = !win.Released && !win.PoppedOut && shownHere.Contains(win)", run);
        Assert.Contains("((IViewHost)this).IsShown", run);
        // One layout for all of them, only the panes concerned, no admin window placed.
        Assert.Contains("PositionActiveWindow(focusedOnly: true);", run);
        Assert.Equal(1, run.Split("PositionActiveWindow(").Length - 1);
        Assert.Contains("_otherBodies.Remove(w.Hwnd);", run);
        Assert.Contains("if (!activate && !_cropRecheck && HoldsAdminWindows())", Body(code, "void PositionActive("));
        Assert.Contains("if (_cropRecheck && win.Saved.ViaHelper) return;", Body(code, "void PlaceShown("));
        Assert.Contains("w.Saved.LostCheckEnded();", run);
    }
}
