using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// A tab switch places its window once, cropped as the view says, and leaves other panes alone (owner glitch
/// reports 2026-12-04, build fractal-c).
public class SwitchLayoutTests
{
    // ── Rules ──

    [Theory]
    [InlineData(true, 0, 0, 1453, 908, CropRules.ReplacedCrop.Rect)]     // Chromium's whole-window region after the resize
    [InlineData(true, -2, -2, 1460, 910, CropRules.ReplacedCrop.Rect)]   // larger still cuts nothing away
    [InlineData(true, 9, 45, 1444, 899, CropRules.ReplacedCrop.No)]      // a crop (Focus's or anyone's) cuts the title bar away
    [InlineData(true, 0, 0, 1435, 854, CropRules.ReplacedCrop.No)]       // the window's old size: a real shape now
    [InlineData(true, 8, 8, 1445, 900, CropRules.ReplacedCrop.No)]       // Chromium maximised: the monitor's work area, kept as its own
    [InlineData(false, 0, 0, 1453, 908, CropRules.ReplacedCrop.Shape)]   // a rounded mask over the whole window: crop ∩ shape
    [InlineData(false, -1, -1, 1454, 909, CropRules.ReplacedCrop.Shape)] // a shape a little past the window still covers it
    [InlineData(false, 0, 0, 1453, 860, CropRules.ReplacedCrop.No)]      // a shape short of the bottom (L1): the app's own
    [InlineData(false, 12, 0, 1453, 908, CropRules.ReplacedCrop.No)]     // a shape in from the left (L1): the app's own
    [InlineData(false, 9, 45, 1444, 899, CropRules.ReplacedCrop.No)]     // a shape inside the crop: the app's own
    public void AWholeWindowRegionOverFocussCropIsTakenBackAndAShapeKept(bool simple, int l, int t, int r, int b, CropRules.ReplacedCrop how) =>
        Assert.Equal(how, CropRules.AppReplacedCrop(simple, new(l, t, r, b), 1453, 908));

    [Fact]
    public void OwnerLogShapesOverTheWholeWindowAreCutNotGivenUp()
    {
        // debug.log, build fractal-d: Brave, stremio-shell-ng, T3 Code (Chromium) and Telegram (Qt), "(shape), window WxH".
        Assert.Equal(CropRules.ReplacedCrop.Shape, CropRules.AppReplacedCrop(false, new(0, 0, 1451, 956), 1451, 956));
        Assert.Equal(CropRules.ReplacedCrop.Shape, CropRules.AppReplacedCrop(false, new(0, 0, 1453, 959), 1453, 959));
        Assert.Equal(CropRules.ReplacedCrop.Shape, CropRules.AppReplacedCrop(false, new(0, 0, 1398, 1968), 1398, 1968));
        Assert.Equal(CropRules.ReplacedCrop.Shape, CropRules.AppReplacedCrop(false, new(0, 0, 1294, 1286), 1294, 1286));
    }

    [Theory]
    [InlineData(1294, 1286, 1294, 1286, false)] // the same size: the cut still fits
    [InlineData(1294, 1286, 1294, 1330, true)]  // grown taller: the bottom strip would stay clipped
    [InlineData(1294, 1286, 1400, 1286, true)]  // grown wider: the right strip would stay clipped
    [InlineData(1453, 959, 1200, 900, true)]    // shrunk: the shape's corners are past the window
    public void ACutForAnotherWindowSizeIsSetAgain(int cutW, int cutH, int w, int h, bool stale) =>
        Assert.Equal(stale, CropRules.CutStale(cutW, cutH, w, h));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEmptyWindowNeverCountsAsCovered(bool simple) =>
        Assert.Equal(CropRules.ReplacedCrop.No, CropRules.AppReplacedCrop(simple, new(0, 0, 0, 0), 0, 0));

    [Fact]
    public void AnotherPaneStaysPutOnlyWhenNothingAboutItChanged()
    {
        var body = new PxRect(2565, -334, 4000, 523);
        Assert.True(PanePlacement.KeepOther(true, body, body, hasEdges: true));
        Assert.False(PanePlacement.KeepOther(false, body, body, true));                        // a move, resize or drag
        Assert.False(PanePlacement.KeepOther(true, null, body, true));                         // never placed as another pane
        Assert.False(PanePlacement.KeepOther(true, body with { Bottom = 500 }, body, true));   // its body changed
        Assert.False(PanePlacement.KeepOther(true, body, body, hasEdges: false));              // blockers went (hidden, minimised)
    }

    [Fact]
    public void AWindowShownInAnotherPaneOfTheViewIsNotLeftShowing()
    {
        Assert.True(TabShowRules.ShownAfterSwitch(active: true, sameView: true, shownInAPane: true));
        Assert.True(TabShowRules.ShownAfterSwitch(false, true, true));   // Stremio in the pane above
        Assert.False(TabShowRules.ShownAfterSwitch(false, true, false)); // a hidden tab of the view
        Assert.False(TabShowRules.ShownAfterSwitch(false, false, true)); // another view's tab hosted here
    }

    // ── Wiring (needs WPF and Win32: its source is checked) ──

    [Fact]
    public void ApplyAndClearTakeAWholeWindowRegionBackInsteadOfGivingCroppingUp()
    {
        var guard = Read("WindowGuard.cs");
        var apply = Body(guard, "public bool ApplyCrop(");
        Assert.Contains("if (Native.GetWindowRgnBox(h, out var box) is var type && type != Native.RGN_ERROR)", apply);
        Assert.Contains("if (!OursOrReplaced(h, box, type, out shape)) { RestoreFrame(h); WindowGuard.Disown(this); return false; }", apply);
        // A shape over the whole window: the crop is cut to it, and the region set is remembered by its own box (IsOurs).
        var cutAt = apply.IndexOf("if (shape && Native.GetWindowRect(h, out var size) && CutToAppShape(h, rgn) is { } cut) (set, cutFor) = (cut, (size.Width, size.Height));", StringComparison.Ordinal);
        var setAt = apply.IndexOf("if (Native.SetWindowRgn(h, rgn, true) == 0)", StringComparison.Ordinal);
        Assert.True(cutAt > 0 && setAt > cutAt);
        Assert.True(apply.IndexOf("CropBox = set;", StringComparison.Ordinal) > setAt);
        Assert.Contains("var sameAsk = CropBox != null && _cropAsked is { } asked && Same(asked, want);", apply);
        Assert.Contains("var own = sameAsk ? CropBox!.Value : want;", apply);
        var cutter = Body(guard, "static Native.RECT? CutToAppShape(");
        Assert.Contains("Native.CombineRgn(tmp, crop, app, Native.RGN_AND)", cutter);
        Assert.Contains("r == Native.NULLREGION", cutter); // never cut the window to nothing
        Assert.Contains("Native.GetRgnBox(tmp, out var box)", cutter);
        Assert.DoesNotContain("!IsOurs(box)", apply);
        var clear = Body(guard, "public bool ClearCrop()");
        Assert.Contains("var type = Native.GetWindowRgnBox(h, out var box);", clear);
        var same = clear.IndexOf("if (!StillSameWindow()) return true;", StringComparison.Ordinal);
        var own = clear.IndexOf("if (!OursOrReplaced(h, box, type, out var shape)) { RestoreFrame(h); WindowGuard.Disown(this); return true; }", StringComparison.Ordinal);
        Assert.True(same > 0 && own > same); // N1: a reused handle is read no further
        Assert.True(clear.IndexOf("if (shape) { Forget(); RestoreFrame(h); return true; }", StringComparison.Ordinal) > own); // the app's shape stays
        Assert.DoesNotContain("!IsOurs(box)", clear);
        var ours = Body(guard, "bool OursOrReplaced(");
        // Hands off is asked by pid before any call that takes the handle; never mid-crash.
        var gate = ours.IndexOf("if (CropBox == null || WindowGuard.Releasing || HandsOff.Pid(Pid) || !Native.GetWindowRect(h, out var wr)) return false;", StringComparison.Ordinal);
        Assert.True(gate > 0);
        // Rectangle or shape as GetWindowRgnBox already said (no new call); only one over the whole window counts.
        Assert.True(ours.IndexOf("CropRules.AppReplacedCrop(type == Native.SIMPLEREGION,", StringComparison.Ordinal) > gate);
        Assert.Contains("if (how == CropRules.ReplacedCrop.No) return false;", ours);
        Assert.Contains("if (_replacedLog.Allow(Environment.TickCount64, out _))", ours); // L2: a count, rate-limited
        Assert.Contains("({_replacedCount} times)", ours);
        Assert.Contains("crop given up 0x{w.Hwnd:X}: the window has a region of its own: {w.Foreign ?? \"?\"}", Body(guard, "public static void Disown("));
    }

    [Fact]
    public void ACroppedWindowGetsItsCropBackInTheSameLayout()
    {
        var guard = Read("WindowGuard.cs");
        var keep = Body(guard, "internal bool KeepCropAfterMove()");
        Assert.Contains("if (CropBox is not { } had || _cropAsked is not { } want || ViaHelper || _clearPending || HandsOff.Pid(Pid)\n            || InsideHarmless) return true;", keep);
        // Focus's region by its own box (cut to a shape it is smaller than the ask): left be, no repaint loop,
        // unless it was cut against another window size (review-280 L2).
        Assert.Contains("if (!CutStale(h) && Native.GetWindowRgnBox(h, out var box) != Native.RGN_ERROR && Same(box, had)) return true;", keep);
        var again = keep.IndexOf("if (!ApplyCrop(want, _askedWhole)) return false;", StringComparison.Ordinal);
        // L1: read back once; a crop the app replaced again is counted and logged, rate-limited.
        var check = keep.IndexOf("if (CropBox is { } now && (Native.GetWindowRgnBox(h, out var after) == Native.RGN_ERROR || !Same(after, now)))", StringComparison.Ordinal);
        Assert.True(again > 0 && check > again);
        Assert.Contains("if (_lostLog.Allow(Environment.TickCount64, out _))", keep);
        Assert.Contains("crop replaced again 0x{Hwnd:X}", keep);
        Assert.Contains("_cutFor is { } at && (!Native.GetWindowRect(h, out var wr) || CropRules.CutStale(at.W, at.H, wr.Width, wr.Height));", guard);
        var apply = Body(guard, "public bool ApplyCrop(");
        Assert.Contains("if (!_trustRegion && Same(box, own) && !drawn && !CutStale(h))", apply);
        Assert.Contains("_cutFor = cutFor;", apply);
        // N1: a failed copy into the crop region never records the cut box.
        Assert.Contains("if (Native.CombineRgn(crop, tmp, IntPtr.Zero, Native.RGN_COPY) == Native.RGN_ERROR) return null;",
            Body(guard, "static Native.RECT? CutToAppShape("));
        // N5: the ask and the cut size go with CropBox.
        var drop = Body(guard, "internal void DropCrop()");
        Assert.Contains("_cropAsked = null;", drop);
        Assert.Contains("_cutFor = null;", drop);
        Assert.DoesNotContain("w.CropBox = null;", guard);
        var code = Read("ViewWindow.xaml.cs");
        // M1: a crop that couldn't be set again is never reported "cropped": PlaceCropped says false before it
        // records the cropped rect, so PlaceActiveTab lays the window out with its title bar in this same layout.
        var cropped = Body(code, "bool PlaceCropped(");
        var move = cropped.IndexOf("WindowOps.Place(win.Saved, at.Left", StringComparison.Ordinal); // review-290: posted when hung
        var keepAt = cropped.IndexOf("if (!win.Saved.KeepCropAfterMove())\n            {\n                if (!CropRules.KeepsMeasurement(win.Saved.ClearPending, win.Saved.RefusedHung)) win.Crop = null;\n"
            + "                return false;\n            }", StringComparison.Ordinal);
        Assert.True(move > 0 && keepAt > move && cropped.IndexOf("_asked = (\"cropped\"", StringComparison.Ordinal) > keepAt);
        var frameless = Body(code, "bool PlaceFrameless(");
        var place = frameless.IndexOf("WindowOps.Place(win.Saved", StringComparison.Ordinal);
        var fKeep = frameless.IndexOf("if (!win.Saved.KeepCropAfterMove()) { _frameOnWhy = \"region given up after the move\"; return false; }", StringComparison.Ordinal);
        Assert.True(place > 0 && fKeep > place && frameless.IndexOf("_asked = (FramelessHow", StringComparison.Ordinal) > fKeep);
        // Either false reaches the title-bar branch.
        var active = Body(code, "bool PlaceActiveTab(");
        Assert.Contains("var frameOff = cropped || mayCrop && !_noBar && PlaceFrameless(win, tl, br, clip);", active);
        Assert.Contains("if (!frameOff)", active);
    }

    [Fact]
    public void OnlyTheSwitchAndTheFocusedWindowsOwnBlockersLeaveOtherPanesAlone()
    {
        var code = Read("ViewWindow.xaml.cs");
        Assert.Contains("PositionActiveWindow(activate: true, focusedOnly: true);", Body(code, "void Activate(TabBase tab)"));
        var active = Body(code, "void PositionActive(bool activate, bool focusedOnly)");
        Assert.Contains("PlaceOtherPanes(bodies, focusedOnly);", active);
        Assert.Contains("if (_active is WindowTab shown) _otherBodies.Remove(shown.Hwnd);", active);
        Assert.Contains("PositionActiveWindow(focusedOnly: true);", Body(Read("ViewWindow.Edges.cs"), "void InitEdges()"));
        var panes = Read("ViewWindow.Panes.cs");
        // Another pane's own blockers asking again place every pane, that one included.
        Assert.DoesNotContain("focusedOnly: true", Body(panes, "EdgeBlockers EdgesFor("));
        var other = Body(panes, "void PlaceOtherPanes(");
        var keep = other.IndexOf("PanePlacement.KeepOther(focusedOnly,", StringComparison.Ordinal);
        var place = other.IndexOf("PlaceShown(w,", StringComparison.Ordinal);
        Assert.True(keep > 0 && place > keep);
        Assert.True(other.IndexOf("placed.Add(w.Hwnd);", StringComparison.Ordinal) < keep); // a kept pane keeps its blockers
        Assert.True(other.IndexOf("_otherBodies[w.Hwnd] = body;", StringComparison.Ordinal) > place);
        Assert.Contains("_otherBodies.Remove(h);", Body(panes, "void RemovePaneEdges("));
    }

    [Fact]
    public void TheLeftShowingLookKnowsEveryPanesShownTab()
    {
        var look = Body(Read("ViewWindow.TabLog.cs"), "void LookForLeftShowing(");
        Assert.Contains("var inPanes = ShownWindowsHere().ToHashSet();", look);
        Assert.Contains("var meant = TabShowRules.ShownAfterSwitch(t == _active, v == ws, inPanes.Contains(t));", look);
        Assert.Contains("TabShowRules.LeftShowing(meant, t.GivenBack", look);
        Assert.Contains("if (!meant && !t.GivenBack", look);
    }
}
