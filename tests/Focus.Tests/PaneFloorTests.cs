using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// "Grow the pane" (owner 2026-12-04): a pane grows to the size its app kept, its neighbour shrinks, never below its
/// own minimum; the saved ratio stays the user's.
public class PaneFloorTests
{
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003");
    static readonly SplitNode Side = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2));
    // The owner's layout: left | right split down (Telegram bottom right).
    static readonly SplitNode Nested = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));
    static readonly DipRect Host = new(0, 0, 1206, 806); // 1200 across, 800 down after one divider

    static Dictionary<Guid, PaneFloor> Floor(Guid id, double w, double h) => new() { [id] = new PaneFloor(w, h) };

    [Fact]
    public void FloorRange_WithoutFloors_IsTodaysRange()
    {
        Assert.Equal((240.0, 960.0), SplitTree.FloorRange(1200, 240, 240, 240, 240));
        Assert.Equal((240.0, 960.0), SplitTree.FloorRange(1200, 240, 240, 0, double.NaN)); // below min or NaN: the min
    }

    [Fact]
    public void FloorRange_AFloorGetsWhatItsNeighbourCanSpare_BothFloorsShareInProportion()
    {
        Assert.Equal((700.0, 960.0), SplitTree.FloorRange(1200, 240, 240, 700, 240));
        Assert.Equal((240.0, 500.0), SplitTree.FloorRange(1200, 240, 240, 240, 700));
        Assert.Equal((960.0, 960.0), SplitTree.FloorRange(1200, 240, 240, 5000, 240)); // largest possible: neighbour keeps its min
        Assert.Equal((600.0, 600.0), SplitTree.FloorRange(1200, 240, 240, 900, 900));
        var (lo, hi) = SplitTree.FloorRange(100, 240, 240, 900, 900); // minimums don't fit: no floor, never inside out
        Assert.Equal(lo, hi);
    }

    [Theory, InlineData(1), InlineData(1.5), InlineData(2)]
    public void Layout_GrowsAFlooredPane_ItsNeighbourShrinks_TheRatioStays(double scale)
    {
        var plain = SplitTree.Layout(Side, Host, scale).Panes;
        var grown = SplitTree.Layout(Side, Host, scale, Floor(P2, 800, 0)).Panes;
        Assert.True(grown[P2].Width >= Math.Ceiling(800 * scale));
        Assert.True(grown[P2].Width <= Math.Ceiling(800 * scale) + 1);
        Assert.Equal(plain[P1].Left, grown[P1].Left);
        Assert.Equal(plain[P2].Right, grown[P2].Right);
        Assert.Equal(grown[P1].Right + (int)Math.Round(SplitTree.DividerDip * scale, MidpointRounding.AwayFromZero), grown[P2].Left);
        Assert.Equal(0.5, ((Split)Side).Ratio); // the tree is never written
    }

    [Fact]
    public void Layout_AFloorSmallerThanThePane_ChangesNothing()
    {
        var bigger = new Split(SplitDir.Horizontal, 0.3, new Pane(P1), new Pane(P2)); // P2 already 840 wide
        Assert.Equal(SplitTree.Layout(bigger, Host, 1).Panes, SplitTree.Layout(bigger, Host, 1, Floor(P2, 500, 300)).Panes);
        Assert.Equal(SplitTree.Layout(Side, Host, 1).Panes, SplitTree.Layout(Side, Host, 1, new Dictionary<Guid, PaneFloor>()).Panes);
    }

    [Fact]
    public void Layout_AFloorTheViewCantFit_GetsTheLargestSize_NeighbourKeepsItsMinimum()
    {
        var p = SplitTree.Layout(Side, Host, 1, Floor(P1, 5000, 5000)).Panes;
        Assert.Equal((int)SplitTree.MinPaneWidth, p[P2].Width);
        Assert.Equal(1200 - (int)SplitTree.MinPaneWidth, p[P1].Width);
        var huge = SplitTree.Layout(Side, Host, 1, Floor(P1, double.MaxValue, double.PositiveInfinity)).Panes;
        Assert.All(huge.Values, r => Assert.True(r.Width > 0 && r.Height > 0));
    }

    [Fact]
    public void Nested_ATallerBottomRightApp_MovesOnlyTheDividerAboveIt()
    {
        // Telegram in P3 needs 600 DIPs down; only the right side's Split down divider moves.
        var plain = SplitTree.Layout(Nested, Host, 1).Panes;
        var grown = SplitTree.Layout(Nested, Host, 1, Floor(P3, 0, 600)).Panes;
        Assert.Equal(plain[P1], grown[P1]);
        Assert.Equal(600, grown[P3].Height);
        Assert.Equal(plain[P3].Bottom, grown[P3].Bottom);
        Assert.Equal(grown[P3].Top - 6, grown[P2].Bottom);
        Assert.Equal(plain[P2].Width, grown[P2].Width);
    }

    [Fact]
    public void Nested_AWiderBottomRightApp_MovesTheOuterDivider_BothRightPanesWiden()
    {
        var grown = SplitTree.Layout(Nested, Host, 1, Floor(P3, 900, 0)).Panes;
        Assert.Equal(900, grown[P3].Width);
        Assert.Equal(grown[P3].Width, grown[P2].Width);
        Assert.Equal(300, grown[P1].Width);
        var dividers = SplitTree.Layout(Nested, Host, 1, Floor(P3, 900, 0)).Dividers;
        Assert.Equal(grown[P1].Right, dividers.Single(d => d.Path == "").Rect.Left);
    }

    [Fact]
    public void Bodies_AndDividers_UseTheSameFloors()
    {
        var floors = Floor(P2, 800, 0);
        var bodies = PanePlacement.Bodies(Side, 0, 0, 1206, 806, 1, 30, floors)!;
        var div = DividerRules.Dividers(Side, 0, 0, 1206, 806, 1, floors).Single();
        Assert.Equal(bodies[P1].Right, div.Rect.Left);
        Assert.Equal(bodies[P2].Left, div.Rect.Right);
        Assert.Equal(800, bodies[P2].Width);
    }

    [Fact]
    public void Drag_StartsAtTheShownDivider_StopsAtAFloor_TheRatioStaysTheUsers()
    {
        // Stored 0.5 (600), P2's floor holds the divider at 400 on screen (review-272 M1, M2).
        var floors = Floor(P2, 800, 0);
        Assert.Equal((0.5, new DipRect(400, 0, 6, 806)), DividerRules.Drag(Side, "", Host, 0, floors)); // no jump
        Assert.Equal((0.5, new DipRect(400, 0, 6, 806)), DividerRules.Drag(Side, "", Host, 300, floors)); // pressed on the floor
        Assert.Equal((0.25, new DipRect(300, 0, 6, 806)), DividerRules.Drag(Side, "", Host, -100, floors)); // no dead zone
        Assert.Equal(240, DividerRules.Drag(Side, "", Host, -1000, floors)!.Value.Ghost.X, 6);
        Assert.Equal(0.75, DividerRules.Drag(Side, "", Host, 300)!.Value.Ratio, 6); // no floor: as before
        Assert.Equal(Side, DividerRules.Release(Side, Side, "", Host, 300, floors)); // the saved tree isn't touched
        Assert.Equal(Side, DividerRules.Release(Side, Side, "", Host, DividerRules.KeyDelta(SplitDir.Horizontal, "Right", false)!.Value, floors));
        Assert.Equal(0.25, ((Split)DividerRules.Release(Side, Side, "", Host, -100, floors)).Ratio, 6);
        var moved = new Split(SplitDir.Horizontal, 0.25, new Pane(P1), new Pane(P2));
        Assert.Equal(0.5, ((Split)DividerRules.Reset(moved, "", Host)).Ratio, 6); // double-click: 0.5, the floor still shows
    }

    [Fact]
    public void Drag_PastAFloorItWasntHeldBy_StopsAtTheFloor_NoSnapBack()
    {
        // Review-272 re-review repro: divider at 600, P1's floor 500 not holding it; a drag of -300 lands at 500.
        var floors = Floor(P1, 500, 0);
        Assert.Equal((500 / 1200.0, new DipRect(500, 0, 6, 806)), DividerRules.Drag(Side, "", Host, -300, floors));
        Assert.Equal(500 / 1200.0, ((Split)DividerRules.Release(Side, Side, "", Host, -300, floors)).Ratio, 6);
        // An arrow key reaches the floor too.
        var near = new Split(SplitDir.Horizontal, 510 / 1200.0, new Pane(P1), new Pane(P2));
        Assert.Equal(500 / 1200.0, ((Split)DividerRules.Release(near, near, "", Host,
            DividerRules.KeyDelta(SplitDir.Horizontal, "Left", false)!.Value, floors)).Ratio, 6);
        // 2x2: the left column's divider at 500, P1's height floor 300, dragged -300: dropped at 300.
        var p4 = new Guid("00000000-0000-0000-0000-000000000004");
        SplitNode grid = new Split(SplitDir.Horizontal, 0.5, new Split(SplitDir.Vertical, 0.5, new Pane(P1), new Pane(P2)),
            new Split(SplitDir.Vertical, 0.5, new Pane(P3), new Pane(p4)));
        var tall = new DipRect(0, 0, 1206, 1006);
        var dropped = DividerRules.Release(grid, grid, "a", tall, -300, Floor(P1, 0, 300));
        Assert.Equal(0.3, ((Split)((Split)dropped).A).Ratio, 6);
    }

    public static TheoryData<int> Trees => new() { 0, 1 };

    [Theory, MemberData(nameof(Trees))]
    public void Drag_GhostStartsOnEveryShownDivider_NestedToo(int which)
    {
        SplitNode tree = which == 0 ? Nested
            : new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Split(SplitDir.Horizontal, 0.5, new Pane(P2), new Pane(P3)));
        var floors = Floor(P3, which == 0 ? 900 : 600, 600);
        foreach (var div in SplitTree.Layout(tree, Host, 1, floors).Dividers)
        {
            var g = DividerRules.Drag(tree, div.Path, Host, 0, floors)!.Value.Ghost;
            Assert.InRange(g.X, div.Rect.Left - 1, div.Rect.Left + 1);
            Assert.InRange(g.Y, div.Rect.Top - 1, div.Rect.Top + 1);
            Assert.InRange(g.X + g.Width, div.Rect.Right - 1, div.Rect.Right + 1);
            Assert.InRange(g.Y + g.Height, div.Rect.Bottom - 1, div.Rect.Bottom + 1);
        }
    }

    [Fact]
    public void FloorFor_IsThePaneGrownByWhatTheAppKept_StripIncluded()
    {
        var body = new PxRect(1000, 436, 2000, 1000);
        var asked = new PxRect(993, 436, 2007, 1007); // a frameless window: body plus its borders
        Assert.Null(PanePlacement.FloorFor(body, 36, asked, asked, 1));
        Assert.Null(PanePlacement.FloorFor(body, 36, asked, asked with { Right = 1900 }, 1)); // smaller: fits
        Assert.Equal(new PaneFloor(1000, 564 + 36 + 200), PanePlacement.FloorFor(body, 36, asked, asked with { Bottom = 1207 }, 1));
        Assert.Equal(new PaneFloor(550, 300), PanePlacement.FloorFor(body, 36, asked, asked with { Right = 2107 }, 2));
    }

    [Fact]
    public void Grow_OnlyGrows_AndSaysWhenItDid()
    {
        Assert.Equal((new PaneFloor(10, 20), true), PanePlacement.Grow(null, new(10, 20)));
        Assert.Equal((new PaneFloor(30, 20), true), PanePlacement.Grow(new(10, 20), new(30, 5)));
        Assert.Equal((new PaneFloor(10, 20), false), PanePlacement.Grow(new(10, 20), new(10, 20)));
        Assert.Equal((new PaneFloor(10, 20), false), PanePlacement.Grow(new(10, 20), new(5, 5)));
        Assert.InRange(PanePlacement.MaxFloorGrows, 1, 8);
    }

    [Fact]
    public void LayoutLine_SaysWhenTheAppMoved_KeptBiggerStaysLast()
    {
        var body = new PxRect(0, 0, 100, 100);
        var line = PanePlacement.LayoutLine("x", P1, "cropped", body, body, new PxRect(0, -40, 100, 200));
        Assert.Contains("(moved)", line);
        Assert.EndsWith("(kept bigger: its minimum size is more than the pane)", line);
        Assert.DoesNotContain("(moved)", PanePlacement.LayoutLine("x", P1, "cropped", body, body, body with { Bottom = 300 }));
    }

    [Fact]
    public void Wiring_FloorsFeedEveryLayout_NeverTheSavedTree()
    {
        Assert.Contains("StripPx(), PaneFloors())", Read("ViewWindow.Panes.cs"));
        var strips = Body(Read("ViewWindow.PaneStrips.cs"), "void LayoutPaneStrips(");
        Assert.Contains("PanePlacement.Bodies(ShownLayout(), tl.X, tl.Y, br.X, br.Y, dpi, 0, floors)", strips);
        Assert.Contains("DividerRules.Dividers(ShownLayout(), tl.X, tl.Y, br.X, br.Y, dpi, floors)", strips);
        var div = Read("ViewWindow.Dividers.cs");
        Assert.Contains("HostDip(), delta, PaneFloors()))", div);
        Assert.Contains("DividerRules.Reset(ShownLayout(), d.Path, HostDip()))", div); // Reset stores 0.5, no floor
        Assert.Contains("e.VerticalChange), PaneFloors()));", div);
        Assert.Contains("DividerRules.Drag(g.Tree, g.Divider.Path, HostDip(), delta, PaneFloors())", div);
        Assert.Contains("FloorAfterDrag();", Body(div, "t.DragCompleted +="));
        var floors = Read("ViewWindow.PaneFloors.cs");
        Assert.DoesNotContain("Layout =", floors);
        Assert.DoesNotContain("Save(", floors);
    }

    [Fact]
    public void Wiring_NoteFloor_UsesOnlyThisPlacementsRead_SkipsAdmin_IsBounded()
    {
        var note = Body(Read("ViewWindow.PaneFloors.cs"), "void NoteFloor(");
        Assert.Contains("win.Saved.ViaHelper", note);
        Assert.Contains(".FreshRect(win.Hwnd)", note); // never a stale or Hands off read (DestroyAll clears it)
        Assert.DoesNotContain("Native.", note);
        Assert.Contains("old.Grows >= PanePlacement.MaxFloorGrows", note);
        Assert.Contains("if (old.Grows > PanePlacement.MaxFloorGrows) return;", note); // the cap is logged once
        Assert.True(note.IndexOf("if (!grew) return;", StringComparison.Ordinal) < note.IndexOf("MaxFloorGrows", StringComparison.Ordinal));
        // Floors outlive a view switch in the shared window: pruned by every view this window hosts (review-272 Low 3).
        Assert.Contains("_views.Views.Where(v => _views.HostWindowOf(v) == this).SelectMany(v => v.Tabs)", Body(Read("ViewWindow.PaneFloors.cs"), "PaneFloors()"));
        Assert.Contains("if (!grew) return;", note);
        Assert.Contains("if (_drag != null) _floorAfterDrag = true;", note);
        var queue = Body(Read("ViewWindow.PaneFloors.cs"), "void QueueFloorLayout(");
        Assert.Contains("if (_floorLayoutQueued) return;", queue);
        Assert.True(note.IndexOf("ViaHelper", StringComparison.Ordinal) < note.IndexOf("FreshRect", StringComparison.Ordinal));
    }
}
