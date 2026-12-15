using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Divider drags (fractal PR 4b): where the thumbs go, the ghost line, the clamp on release and the double-click reset.
public class DividerRulesTests
{
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003");
    static readonly SplitNode Two = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2));
    // P1 on the left; P2 above P3 on the right.
    static readonly SplitNode Three = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));
    // Three side by side: P1 | P2 | P3.
    static readonly SplitNode Row = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Horizontal, 0.5, new Pane(P2), new Pane(P3)));
    // 1200 DIPs left after the 6 DIP divider; 800 after the inner one.
    static readonly DipRect Host = new(0, 0, 1206, 806);

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void Dividers_SitExactlyInTheGapsBetweenThePanes(double dpi)
    {
        double l = 101, t = 57, r = 101 + 1503, b = 57 + 1007;
        var bodies = PanePlacement.Bodies(Three, l, t, r, b, dpi)!;
        var d = DividerRules.Dividers(Three, l, t, r, b, dpi);
        Assert.Equal(2, d.Count);
        var outer = d.Single(x => x.Path == "");
        Assert.Equal(SplitDir.Horizontal, outer.Dir);
        Assert.Equal((bodies[P1].Right, bodies[P2].Left), (outer.Rect.Left, outer.Rect.Right));
        Assert.Equal((bodies[P1].Top, bodies[P1].Bottom), (outer.Rect.Top, outer.Rect.Bottom));
        var inner = d.Single(x => x.Path == "b");
        Assert.Equal(SplitDir.Vertical, inner.Dir);
        Assert.Equal((bodies[P2].Bottom, bodies[P3].Top), (inner.Rect.Top, inner.Rect.Bottom));
        Assert.Equal((bodies[P2].Left, bodies[P2].Right), (inner.Rect.Left, inner.Rect.Right));
    }

    [Fact]
    public void Dividers_NoneWithOnePane_AndNoEmptyOnes()
    {
        Assert.Empty(DividerRules.Dividers(new Pane(P1), 0, 0, 1000, 800, 1));
        Assert.Empty(DividerRules.Dividers(Two, 0, 0, 2, 800, 1)); // no room for a divider: one pixel per pane
        Assert.Single(DividerRules.Dividers(Two, 0, 0, 1000, 800, double.NaN)); // a bad scale reads as 100%
        // A part-pixel content edge: the divider stops where the panes do, never a pixel onto Focus's own strips.
        var bodies = PanePlacement.Bodies(Three, 0, 0, 1206.6, 806.6, 1)!;
        var inner = DividerRules.Dividers(Three, 0, 0, 1206.6, 806.6, 1).Single(x => x.Path == "b");
        Assert.Equal(bodies[P2].Right, inner.Rect.Right);
    }

    [Fact]
    public void Drag_MovesTheGhost_AlongTheSplit()
    {
        var (ratio, ghost) = DividerRules.Drag(Two, "", Host, 120)!.Value;
        Assert.Equal(0.6, ratio, 6);
        Assert.Equal(new DipRect(720, 0, 6, 806), ghost);
        Assert.Equal((0.5, new DipRect(600, 0, 6, 806)), DividerRules.Drag(Two, "", Host, 0));
    }

    [Fact]
    public void Drag_KeepsBothSidesMinimums()
    {
        Assert.Equal(240 / 1200.0, DividerRules.Drag(Two, "", Host, -1000)!.Value.Ratio, 6);
        Assert.Equal(1 - 240 / 1200.0, DividerRules.Drag(Two, "", Host, 1000)!.Value.Ratio, 6);
        Assert.Equal(240, DividerRules.Drag(Two, "", Host, -1000)!.Value.Ghost.X, 6);
        // A host too small for both minimums: they give way in proportion, so half and half.
        Assert.Equal(0.5, DividerRules.Drag(Two, "", new DipRect(0, 0, 300, 800), 50)!.Value.Ratio, 6);
    }

    [Fact]
    public void Drag_NestedSplits_UseTheirOwnRect_AndTheSubtreesMinimums()
    {
        // The inner split fills the right half: x 606, 600 wide, 806 high (800 after its divider).
        var (ratio, ghost) = DividerRules.Drag(Three, "b", Host, 100)!.Value;
        Assert.Equal(0.625, ratio, 6);
        Assert.Equal(new DipRect(606, 500, 600, 6), ghost);
        Assert.Equal(1 - 160 / 800.0, DividerRules.Drag(Three, "b", Host, 1000)!.Value.Ratio, 6);
        // The outer divider of P1 | P2 | P3 stops where P2 and P3 still keep 240 each, with their divider.
        Assert.Equal(1 - 486 / 1200.0, DividerRules.Drag(Row, "", Host, 1000)!.Value.Ratio, 6);
        Assert.Equal(new DipRect(606, 0, 600, 806), DividerRules.SplitAt(Three, "b", Host)!.Value.Rect);
    }

    [Fact]
    public void Drag_BadDeltaOrPath_ChangesNothing()
    {
        Assert.Equal(0.5, DividerRules.Drag(Two, "", Host, double.NaN)!.Value.Ratio, 6);
        Assert.Equal(0.5, DividerRules.Drag(Two, "", Host, double.PositiveInfinity)!.Value.Ratio, 6);
        Assert.Null(DividerRules.Drag(Two, "a", Host, 10)); // a pane, not a split
        Assert.Null(DividerRules.Drag(Two, "x", Host, 10));
        Assert.Null(DividerRules.Drag(new Pane(P1), "", Host, 10));
    }

    [Fact]
    public void Release_SetsTheRatio_OnlyOnTheTreeTheDragStartedOn()
    {
        Assert.Equal(0.6, ((Split)DividerRules.Release(Two, Two, "", Host, 120)).Ratio, 6);
        Assert.Equal(0.375, ((Split)((Split)DividerRules.Release(Three, Three, "b", Host, -100)).B).Ratio, 6);
        // The tree changed during the drag (a split or close): paths are positional, so nothing changes.
        Assert.Same(Three, DividerRules.Release(Three, Two, "", Host, 120));
        Assert.Same(Two, DividerRules.Release(Two, Two, "b", Host, 120));
    }

    [Fact]
    public void Reset_GoesBackToHalfAndHalf()
    {
        var moved = DividerRules.Release(Three, Three, "b", Host, 200);
        Assert.Equal(0.5, ((Split)((Split)DividerRules.Reset(moved, "b", Host)).B).Ratio, 6);
        Assert.Equal(0.5, ((Split)DividerRules.Reset(DividerRules.Release(Two, Two, "", Host, -300), "", Host)).Ratio, 6);
        Assert.Same(Two, DividerRules.Reset(Two, "ab", Host));
    }

    [Fact]
    public void KeyDelta_ArrowsAlongTheSplitOnly_AndAPressIsARelease()
    {
        Assert.Equal(-16, DividerRules.KeyDelta(SplitDir.Horizontal, "Left", big: false));
        Assert.Equal(64, DividerRules.KeyDelta(SplitDir.Horizontal, "Right", big: true));
        Assert.Equal(-64, DividerRules.KeyDelta(SplitDir.Vertical, "Up", big: true));
        Assert.Equal(16, DividerRules.KeyDelta(SplitDir.Vertical, "Down", big: false));
        Assert.Null(DividerRules.KeyDelta(SplitDir.Horizontal, "Up", big: false)); // across it
        Assert.Null(DividerRules.KeyDelta(SplitDir.Vertical, "Right", big: false));
        Assert.Null(DividerRules.KeyDelta(SplitDir.Horizontal, "Enter", big: false));
        var step = (Split)DividerRules.Release(Two, Two, "", Host, DividerRules.KeyDelta(SplitDir.Horizontal, "Right", big: false)!.Value);
        Assert.Equal(0.5 + 16.0 / (1206 - SplitTree.DividerDip), step.Ratio, 9);
        var far = (Split)DividerRules.Release(Two, Two, "", Host, -10_000);
        Assert.InRange(far.Ratio, 0.01, 0.49); // clamped: the left pane keeps its minimum
    }
}
