using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Window sizes in split panes (owner device report 2026-12-03: nested left | right → top / bottom).
public class PaneSizeTests
{
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003");
    // The owner's layout: left pane | right pane split down.
    static readonly SplitNode Nested = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));
    static readonly SplitNode Side = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2));

    public static TheoryData<double> Scales => new() { 1, 1.25, 1.5, 1.75, 2 };

    static int Strip(double scale) => (int)Math.Ceiling(PaneRules.StripDip * scale);

    [Theory, MemberData(nameof(Scales))]
    public void Nested_EveryPaneHasTheSameStripOffset_FocusedOrNot(double scale)
    {
        // Focus has no say here: the focused pane changes only the strip's brush, never its rect (PaneStrips.cs).
        double l = 0, t = 48.4, r = 2560, b = 1392.6;
        var panes = PanePlacement.Bodies(Nested, l, t, r, b, scale)!;
        var bodies = PanePlacement.Bodies(Nested, l, t, r, b, scale, Strip(scale))!;
        foreach (var id in new[] { P1, P2, P3 })
        {
            Assert.Equal(panes[id].Top + Strip(scale), bodies[id].Top);
            Assert.Equal((panes[id].Left, panes[id].Right, panes[id].Bottom), (bodies[id].Left, bodies[id].Right, bodies[id].Bottom));
        }
        var side = PanePlacement.Bodies(Side, l, t, r, b, scale, Strip(scale))!;
        Assert.Equal(side[P1].Top, side[P2].Top); // two panes side by side: strips and windows start level
        Assert.Equal(side[P1].Bottom, side[P2].Bottom);
    }

    [Theory, MemberData(nameof(Scales))]
    public void Nested_OuterEdgesLineUpAndTheLowerPaneSitsUnderItsOwnStrip(double scale)
    {
        double l = 0, t = 48.4, r = 2560, b = 1392.6;
        var bodies = PanePlacement.Bodies(Nested, l, t, r, b, scale, Strip(scale))!;
        int bottom = (int)b, right = (int)r, gap = (int)Math.Round(SplitTree.DividerDip * scale, MidpointRounding.AwayFromZero);
        Assert.Equal(bottom, bodies[P1].Bottom); // the left and the lower right pane end on the content area's bottom
        Assert.Equal(bottom, bodies[P3].Bottom);
        Assert.Equal(right, bodies[P2].Right);
        Assert.Equal(right, bodies[P3].Right);
        Assert.Equal(bodies[P2].Left, bodies[P3].Left);
        Assert.Equal(bodies[P1].Top, bodies[P2].Top);
        // Lower pane: divider, then its own strip, then its window; nothing of the upper pane reaches past the divider.
        Assert.Equal(bodies[P2].Bottom + gap + Strip(scale), bodies[P3].Top);
        Assert.Equal(bodies[P1].Right + gap, bodies[P2].Left);
    }

    [Theory, MemberData(nameof(Scales))]
    public void Frameless_InAPane_ShowsExactlyItsBody_AsACroppedWindowDoes(double scale)
    {
        var bodies = PanePlacement.Bodies(Nested, 0, 48.4, 2560, 1392.6, scale, Strip(scale))!;
        int bw = (int)Math.Round(7 * scale);
        foreach (var borders in new[] { new PxRect(bw, 0, bw, bw), new PxRect(0, 0, 0, 0), new PxRect(bw, 1, bw, bw + 1) })
            foreach (var body in bodies.Values)
            {
                var (w, region) = PanePlacement.Frameless(body, borders);
                Assert.Equal(PanePlacement.Outer(body, borders), w);
                // The region in screen pixels is the body on every side: the view's outer edges included.
                Assert.Equal(body, new PxRect(w.Left + region.Left, w.Top + region.Top, w.Left + region.Right, w.Top + region.Bottom));
            }
    }

    [Fact]
    public void Outer_PutsTheVisibleFrameOnTheBody()
    {
        Assert.Equal(new PxRect(93, 40, 1007, 508), PanePlacement.Outer(new PxRect(100, 40, 1000, 500), new PxRect(7, 0, 7, 8)));
        Assert.Equal(new PxRect(100, 40, 1000, 500), PanePlacement.Outer(new PxRect(100, 40, 1000, 500), default));
    }

    [Fact]
    public void KeptBigger_IsAWindowLargerThanAskedOnEitherAxis()
    {
        var asked = new PxRect(1000, 600, 2000, 1000);
        Assert.False(PanePlacement.KeptBigger(asked, asked));
        Assert.False(PanePlacement.KeptBigger(asked, new PxRect(1010, 610, 2000, 1000))); // smaller or moved: not bigger
        Assert.True(PanePlacement.KeptBigger(asked, asked with { Bottom = 1060 }));
        Assert.True(PanePlacement.KeptBigger(asked, asked with { Right = 2100 }));
    }

    [Fact]
    public void LayoutLine_SaysThePaneTheRectsAndAKeptBiggerSize()
    {
        var body = new PxRect(1005, 600, 2000, 1050);
        var line = PanePlacement.LayoutLine("Telegram", P3, "title bar", body, body, body with { Bottom = 1100 });
        Assert.Equal("pane layout [Telegram] pane 00000000 title bar: body 1005,600 995x450, asked 1005,600 995x450, "
            + "now 1005,600 995x500 (kept bigger: its minimum size is more than the pane)", line);
        Assert.EndsWith("now ?", PanePlacement.LayoutLine("x", P1, "cropped", body, body, null));
        Assert.DoesNotContain("kept bigger", PanePlacement.LayoutLine("x", P1, "cropped", body, body, body));
    }

    [Fact]
    public void LogDue_NewLinesOnly_OnceASecondWhileDragging_AtOnceWhenKeptBiggerFlips()
    {
        var body = new PxRect(0, 0, 100, 100);
        string Line(int bottom) => PanePlacement.LayoutLine("a", P1, "frameless", body, body, body with { Bottom = bottom });
        Assert.True(PanePlacement.LogDue(null, 0, Line(100), 5));
        Assert.False(PanePlacement.LogDue(Line(100), 5, Line(100), 99_999)); // nothing new
        Assert.False(PanePlacement.LogDue(Line(100), 5, Line(90), 500)); // a drag: throttled
        Assert.True(PanePlacement.LogDue(Line(100), 5, Line(90), 5 + PanePlacement.LogEveryMs));
        Assert.True(PanePlacement.LogDue(Line(100), 5, Line(120), 6)); // starts keeping a bigger size
        Assert.True(PanePlacement.LogDue(Line(120), 5, Line(100), 6)); // stops
    }

    [Fact]
    public void Wiring_FramelessUsesTheBodyOnlyInAPane_OnePaneKeepsTodaysCut()
    {
        var view = Read("ViewWindow.xaml.cs");
        Assert.Contains("PlaceFrameless(win, tl, br, clip)", Body(view, "bool PlaceActiveTab("));
        var frameless = Body(view, "bool PlaceFrameless(");
        Assert.Contains("if (clip is { } body)", frameless);
        Assert.Contains("PanePlacement.Frameless(body,", frameless);
        // Split panes off (clip null): today's rect and region, with no borders outside for a window DWM composes (TopCut).
        Assert.Contains("r = LayoutRect(win, tl, br, borders: b);", frameless);
        Assert.Contains("v = CropRules.VisibleRegion(new(r.Left, r.Top, r.Right, r.Bottom), new(b.Left, b.Top, b.Right, b.Bottom));", frameless);
        // The layout line: in a pane (one-pane layouts write theirs once per change, TopCutTests), never for an admin window, and only from EdgeBlockers' existing read.
        var shown = Body(view, "void PlaceShown(");
        Assert.Contains("if (clip is { } body) { LogPaneLayout(win, body); NoteFloor(win, body); }", shown);
        // Its blockers stay inside its visible frame only in a pane: one pane passes regionOnly false, as before.
        Assert.Contains("regionOnly: clip != null && _asked?.How == FramelessHow", shown);
        Assert.Contains("var o = cropped || regionOnly ? visible : rect;", Body(Read("EdgeBlockers.cs"), "public bool Place("));
        Assert.Contains("void PlaceEdges(WindowTab win, Point tl, Point br, bool cropped, bool regionOnly = false)", Read("ViewWindow.Edges.cs"));
        var log = Body(view, "void LogPaneLayout(");
        Assert.Contains("win.Saved.ViaHelper", log);
        Assert.Contains(".AppRect(win.Hwnd)", log);
        Assert.DoesNotContain("Native.", log);
        // Its read is the one Place already makes, after the Hands off check.
        var edges = Read("EdgeBlockers.cs");
        var place = Body(edges, "public bool Place(");
        Assert.True(place.IndexOf("HandsOff.Look(app, heldPid)", StringComparison.Ordinal) < place.IndexOf("_appRect = rect;", StringComparison.Ordinal));
        var appRect = edges.Split('\n').Single(s => s.Contains("public Native.RECT? AppRect("));
        Assert.DoesNotContain("Native.", appRect.Replace("public Native.RECT?", ""));
    }

    [Fact]
    public void Wiring_AHandsOffOrGoneWindowNeverGetsARead()
    {
        // Review-263 Low 1: a Hands off window's Place goes Wait → DestroyAll, which forgets the app and its read;
        // AppRect answers only for the app it holds, with a read.
        var edges = Read("EdgeBlockers.cs");
        var appRect = edges.Split('\n').Single(s => s.Contains("public Native.RECT? AppRect("));
        Assert.Contains("app != IntPtr.Zero && app == _app && _appRect.Width > 0 ? _appRect : null", appRect);
        var destroy = Body(edges, "void DestroyAll(");
        Assert.Contains("_app = _waiting = IntPtr.Zero;", destroy);
        Assert.Contains("_appRect = default;", destroy);
        var place = Body(edges, "public bool Place(");
        Assert.Contains("case ZSeen.Listed or ZSeen.Unknown:\n                Wait(app);\n                return true;", place);
        Assert.Contains("DestroyAll()", Body(edges, "void Wait("));
        Assert.Contains("if (app != _app) { DestroyAll(); _app = app; _appRect = default; }", place);
    }

    [Fact]
    public void Wiring_AThrottledLineIsWrittenLater_OnlyWhileTheWindowStillHasARead()
    {
        var view = Read("ViewWindow.xaml.cs");
        var log = Body(view, "void LogPaneLayout(");
        Assert.Contains("_panePending[win.Hwnd] = line;", log);
        Assert.Contains("await Task.Delay((int)PanePlacement.LogEveryMs); FlushPaneLog(h);", log);
        var flush = Body(view, "void FlushPaneLog(");
        Assert.Contains("if (!_panePending.Remove(h, out var line)) return;", flush);
        Assert.Contains("if (edges?.AppRect(h) == null) return;", flush);
        Assert.True(flush.IndexOf("AppRect(h)", StringComparison.Ordinal) < flush.IndexOf("Store.Log(line)", StringComparison.Ordinal));
        Assert.DoesNotContain("Native.", flush);
        Assert.DoesNotContain("EdgesFor(", flush); // never makes blockers for a window just to log it
        var remove = Body(Read("ViewWindow.Panes.cs"), "void RemovePaneEdges(");
        Assert.Contains("_panePending.Remove(h);", remove);
    }
}
