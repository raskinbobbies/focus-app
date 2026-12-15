using FocusApp;
using Xunit;

namespace Focus.Tests;

/// The split tree: splitting, closing, ratios, pixel layout and repairing a tree read from disk.
public class SplitTreeTests
{
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003"), P4 = new("00000000-0000-0000-0000-000000000004");
    static readonly DipRect Host = new(0, 0, 1200, 800);

    /// P1 | (P2 over P3)
    static SplitNode Nested() => new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));

    /// Every pane and divider is non-empty, nothing overlaps, and together they cover the host exactly: no seams.
    static void Tiles(SplitLayout l, PxRect host)
    {
        var all = l.Panes.Values.Concat(l.Dividers.Select(d => d.Rect).Where(r => r.Width > 0 && r.Height > 0)).ToList();
        Assert.All(l.Panes.Values, r => Assert.True(r.Width > 0 && r.Height > 0, $"empty {r}"));
        for (int i = 0; i < all.Count; i++)
            for (int j = i + 1; j < all.Count; j++)
                Assert.False(all[i].Left < all[j].Right && all[j].Left < all[i].Right
                    && all[i].Top < all[j].Bottom && all[j].Top < all[i].Bottom, $"{all[i]} overlaps {all[j]}");
        Assert.All(all, r => Assert.True(r.Left >= host.Left && r.Top >= host.Top && r.Right <= host.Right && r.Bottom <= host.Bottom));
        Assert.Equal((long)host.Width * host.Height, all.Sum(r => (long)r.Width * r.Height));
    }

    [Fact]
    public void OnePaneFillsTheHost()
    {
        var l = SplitTree.Layout(new Pane(P1), new DipRect(10, 20, 800, 600), 1.25);
        Assert.Equal(new PxRect(13, 25, 1013, 775), l.Panes[P1]);
        Assert.Empty(l.Dividers);
    }

    [Fact]
    public void NestedShapeLaysOutAndNamesDividers()
    {
        var l = SplitTree.Layout(Nested(), Host, 1);
        Assert.Equal(new PxRect(0, 0, 597, 800), l.Panes[P1]);
        Assert.Equal(new PxRect(603, 0, 1200, 397), l.Panes[P2]);
        Assert.Equal(new PxRect(603, 403, 1200, 800), l.Panes[P3]);
        Assert.Equal(["", "b"], l.Dividers.Select(d => d.Path));
        Tiles(l, new PxRect(0, 0, 1200, 800));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void NoSeamsOrOverlapsAtCommonScales(double scale)
    {
        var tree = new Split(SplitDir.Vertical, 0.37, Nested(),
            new Split(SplitDir.Horizontal, 0.61, new Pane(P4), new Pane(Guid.NewGuid())));
        foreach (var host in new[] { new DipRect(0.4, 31.2, 1333.3, 911.7), new DipRect(-1920, 0, 1919.6, 1032.8) })
        {
            var l = SplitTree.Layout(tree, host, scale);
            int Px(double v) => (int)Math.Round(v * scale, MidpointRounding.AwayFromZero);
            Assert.Equal(5, l.Panes.Count);
            Tiles(l, new PxRect(Px(host.X), Px(host.Y), Px(host.X + host.Width), Px(host.Y + host.Height)));
        }
    }

    [Fact]
    public void LayoutKeepsMinimumsInsteadOfTheRatio()
    {
        var tree = new Split(SplitDir.Horizontal, 0.02, new Pane(P1), new Pane(P2));
        var l = SplitTree.Layout(tree, Host, 1.5);
        Assert.Equal(360, l.Panes[P1].Width);
        l = SplitTree.Layout(tree with { Ratio = 0.99 }, Host, 1);
        Assert.Equal(240, l.Panes[P2].Width);
    }

    [Fact]
    public void ShortHostShrinksMinimumsInProportionAndNeverEmpties()
    {
        // P1 needs 240, P2|P3 needs 486: in 300 px they give way 1 : 2.
        var tree = new Split(SplitDir.Horizontal, 0.9, new Pane(P1),
            new Split(SplitDir.Horizontal, 0.5, new Pane(P2), new Pane(P3)));
        var l = SplitTree.Layout(tree, new DipRect(0, 0, 306, 100), 1);
        Assert.Equal(99, l.Panes[P1].Width);
        Tiles(l, new PxRect(0, 0, 306, 100));

        foreach (var tiny in new[] { new DipRect(0, 0, 4, 1), new DipRect(0, 0, 0, 0), new DipRect(5, 5, -48, -10),
                     new DipRect(0, 0, double.NaN, 50) })
            Assert.All(SplitTree.Layout(tree, tiny, 1).Panes.Values, r => Assert.True(r.Width >= 1 && r.Height >= 1));
    }

    [Fact]
    public void SplitAddsAnEmptyPaneOnTheRightSide()
    {
        var (t, id) = SplitTree.SplitPane(new Pane(P1), P1, SplitDir.Vertical, newId: P2);
        Assert.Equal(new Split(SplitDir.Vertical, 0.5, new Pane(P1), new Pane(P2)), t);
        Assert.Equal(P2, id);
        (t, id) = SplitTree.SplitPane(t, P2, SplitDir.Horizontal, before: true);
        Assert.Equal([P1, id, P2], SplitTree.Panes(t).Select(p => p.Id));
        // An unknown pane changes nothing; a taken new id isn't reused.
        Assert.Equal((t, Guid.Empty), SplitTree.SplitPane(t, P4, SplitDir.Vertical));
        Assert.NotEqual(P1, SplitTree.SplitPane(t, P2, SplitDir.Vertical, newId: P1).NewPane);
    }

    [Fact]
    public void ClosingAPaneGivesItsTabsToTheNearestSiblingPane()
    {
        var (t, to) = SplitTree.ClosePane(Nested(), P1);
        Assert.Equal(P2, to);
        Assert.Equal(new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)), t);

        (t, to) = SplitTree.ClosePane(Nested(), P3);
        Assert.Equal(P2, to);
        Assert.Equal(new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2)), t);

        // B is closed and A is a split: the tabs go to A's last pane, the one next to it.
        var tree = new Split(SplitDir.Horizontal, 0.5, Nested(), new Pane(P4));
        Assert.Equal(P3, SplitTree.ClosePane(tree, P4).TabsTo);

        Assert.Equal((new Pane(P1), (Guid?)null), SplitTree.ClosePane(new Pane(P1), P1));
        Assert.Null(SplitTree.ClosePane(Nested(), P4).TabsTo);
    }

    [Fact]
    public void RatioIsClampedToTheMinimums()
    {
        var tree = Nested();
        Assert.Equal(240 / 1194.0, ((Split)SplitTree.SetRatio(tree, "", 0.01, Host)).Ratio, 6);
        Assert.Equal(0.7, ((Split)SplitTree.SetRatio(tree, "", 0.7, Host)).Ratio, 6);
        // The right half is 800 tall: 794 after its divider.
        var inner = (Split)((Split)SplitTree.SetRatio(tree, "b", 0.99, Host)).B;
        Assert.Equal(1 - 160 / 794.0, inner.Ratio, 6);
        // Too small for both: the minimums share the space in proportion.
        Assert.Equal(0.5, ((Split)SplitTree.SetRatio(tree, "", 0.9, new DipRect(0, 0, 300, 800))).Ratio, 6);
        Assert.Equal(0.5, ((Split)SplitTree.SetRatio(tree, "", double.NaN, Host)).Ratio, 6);
        // A path that isn't there changes nothing.
        Assert.Equal(tree, SplitTree.SetRatio(tree, "ab", 0.9, Host));
        Assert.Equal(tree, SplitTree.SetRatio(tree, "x", 0.9, Host));
    }

    [Fact]
    public void RepairFixesRatiosAndMissingChildren()
    {
        var bad = new Split(SplitDir.Horizontal, double.NaN, new Pane(P1),
            new Split(SplitDir.Vertical, 1.7, new Pane(P2), null!));
        var r = SplitTree.Repair(bad);
        Assert.Equal(new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2)), r.Root);
        Assert.Equal(SplitTree.MaxRatio,
            ((Split)SplitTree.Repair(new Split(SplitDir.Vertical, 0.999, new Pane(P1), new Pane(P2))).Root).Ratio);
        Assert.Equal(SplitDir.Horizontal,
            ((Split)SplitTree.Repair(new Split((SplitDir)7, 0.5, new Pane(P1), new Pane(P2))).Root).Dir);
        Assert.IsType<Pane>(SplitTree.Repair(null).Root);
        Assert.IsType<Pane>(SplitTree.Repair(new Split(SplitDir.Vertical, 0.5, null!, null!)).Root);
    }

    [Fact]
    public void RepairRenumbersRepeatedIdsAndSendsUnknownTabsToTheFirstPane()
    {
        var r = SplitTree.Repair(new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
            new Split(SplitDir.Vertical, 0.5, new Pane(P1), new Pane(Guid.Empty))));
        var ids = SplitTree.Panes(r.Root).Select(p => p.Id).ToList();
        Assert.Equal(3, ids.Distinct().Count());
        Assert.Equal(P1, ids[0]);
        Assert.DoesNotContain(Guid.Empty, ids);
        Assert.Equal(P1, r.PaneFor(P1));
        Assert.Equal(P1, r.PaneFor(P4));
        Assert.Equal(ids[2], r.PaneFor(ids[2]));
    }

    [Fact]
    public void RepairFoldsTooDeepSplitsIntoTheirFirstPane()
    {
        SplitNode tree = new Pane(Guid.NewGuid());
        var all = new List<Guid>();
        for (int i = 0; i < SplitTree.MaxDepth + 3; i++)
        {
            var id = Guid.NewGuid();
            all.Add(id);
            tree = new Split(SplitDir.Horizontal, 0.5, new Pane(id), tree);
        }
        var r = SplitTree.Repair(tree);
        int Depth(SplitNode n) => n is Split s ? 1 + Math.Max(Depth(s.A), Depth(s.B)) : 0;
        Assert.Equal(SplitTree.MaxDepth, Depth(r.Root));
        var kept = SplitTree.Panes(r.Root).Select(p => p.Id).ToHashSet();
        var folded = SplitTree.Panes(tree).Select(p => p.Id).Where(id => !kept.Contains(id)).ToList();
        Assert.NotEmpty(folded);
        // Each folded pane's tabs go to the pane it folded into, which is still in the tree.
        Assert.All(folded, id => Assert.Contains(r.PaneFor(id), kept));
        Assert.All(folded, id => Assert.Equal(SplitTree.Panes(r.Root).Last().Id, r.PaneFor(id)));
        Tiles(SplitTree.Layout(r.Root, new DipRect(0, 0, 500, 300), 1.25), new PxRect(0, 0, 625, 375));
    }

    static readonly Guid P5 = new("00000000-0000-0000-0000-000000000005");
    static Pane Pn(Guid id) => new(id);
    static Split H(SplitNode a, SplitNode b) => new(SplitDir.Horizontal, 0.5, a, b);
    static Split V(SplitNode a, SplitNode b) => new(SplitDir.Vertical, 0.5, a, b);

    [Fact]
    public void ClosingAnyPaneOfAGridWorks()
    {
        var grid = H(V(Pn(P1), Pn(P2)), V(Pn(P3), Pn(P4)));
        Assert.Equal((H(Pn(P2), V(Pn(P3), Pn(P4))), (Guid?)P2), SplitTree.ClosePane(grid, P1));
        Assert.Equal((H(Pn(P1), V(Pn(P3), Pn(P4))), (Guid?)P1), SplitTree.ClosePane(grid, P2));
        Assert.Equal((H(V(Pn(P1), Pn(P2)), Pn(P4)), (Guid?)P4), SplitTree.ClosePane(grid, P3));
        Assert.Equal((H(V(Pn(P1), Pn(P2)), Pn(P3)), (Guid?)P3), SplitTree.ClosePane(grid, P4));

        var deep = H(V(Pn(P1), Pn(P2)), V(Pn(P3), H(Pn(P4), Pn(P5))));
        Assert.Equal((grid, (Guid?)P4), SplitTree.ClosePane(deep, P5));
        Assert.Equal((H(V(Pn(P1), Pn(P2)), V(Pn(P3), Pn(P5))), (Guid?)P5), SplitTree.ClosePane(deep, P4));
        Assert.Equal((H(V(Pn(P1), Pn(P2)), H(Pn(P4), Pn(P5))), (Guid?)P4), SplitTree.ClosePane(deep, P3));

        var (same, none) = SplitTree.ClosePane(deep, Guid.NewGuid());
        Assert.Same(deep, same);
        Assert.Null(none);
    }

    [Fact]
    public void SplittingStopsAtTheDepthRepairKeeps()
    {
        SplitNode tree = Pn(P1);
        var last = P1;
        for (int i = 0; i < SplitTree.MaxDepth; i++)
        {
            Assert.True(SplitTree.CanSplit(tree, last));
            (tree, last) = SplitTree.SplitPane(tree, last, i % 2 == 0 ? SplitDir.Horizontal : SplitDir.Vertical);
        }
        Assert.False(SplitTree.CanSplit(tree, last));
        Assert.Equal((tree, Guid.Empty), SplitTree.SplitPane(tree, last, SplitDir.Vertical));
        Assert.True(SplitTree.CanSplit(tree, P1));
        Assert.False(SplitTree.CanSplit(tree, P5));
        var r = SplitTree.Repair(tree);
        Assert.Equal(tree, r.Root);
        Assert.Empty(r.Moved);
    }

    [Fact]
    public void SetRatioAgreesWithLayoutAcrossNestedDividers()
    {
        var tree = H(Pn(P1), H(Pn(P2), Pn(P3)));
        var host = new DipRect(0, 0, 1000, 600);
        var set = (Split)SplitTree.SetRatio(tree, "", 0.99, host);
        Assert.Equal(1 - 486 / 994.0, set.Ratio, 6);
        var l = SplitTree.Layout(set, host, 1);
        Assert.Equal(l.Panes[P1].Right, (int)Math.Round(994 * set.Ratio, MidpointRounding.AwayFromZero));
        Assert.Equal(486, l.Panes[P3].Right - l.Panes[P2].Left);
    }

    [Fact]
    public void SetRatioKeepsTheOuterRatioLimits()
    {
        var wide = new DipRect(0, 0, 20006, 800);
        Assert.Equal(SplitTree.MinRatio, ((Split)SplitTree.SetRatio(H(Pn(P1), Pn(P2)), "", 0.01, wide)).Ratio);
        Assert.Equal(SplitTree.MaxRatio, ((Split)SplitTree.SetRatio(H(Pn(P1), Pn(P2)), "", 0.99, wide)).Ratio);
    }

    [Fact]
    public void DividerInsideTheLeftSideIsNamedA()
    {
        var tree = H(V(Pn(P1), Pn(P2)), Pn(P3));
        var l = SplitTree.Layout(tree, Host, 1);
        Assert.Equal([("a", SplitDir.Vertical), ("", SplitDir.Horizontal)], l.Dividers.Select(d => (d.Path, d.Dir)));
        Assert.Equal(new PxRect(0, 397, 597, 403), l.Dividers[0].Rect);
        var moved = (Split)((Split)SplitTree.SetRatio(tree, "a", 0.25, Host)).A;
        Assert.Equal(0.25, moved.Ratio, 6);
        Assert.Equal(0.5, ((Split)((Split)SplitTree.SetRatio(tree, "b", 0.25, Host)).A).Ratio);
    }

    [Fact]
    public void RepairKeepsAFoldedIdThatIsStillInTheTree()
    {
        // The bottom split is too deep and folds into P2; its other pane repeats P1, which stays at the top.
        SplitNode tree = H(Pn(P2), Pn(P1));
        for (int i = 0; i < SplitTree.MaxDepth; i++) tree = H(i == SplitTree.MaxDepth - 1 ? Pn(P1) : Pn(Guid.NewGuid()), tree);
        var r = SplitTree.Repair(tree);
        Assert.DoesNotContain(P1, r.Moved.Keys);
        Assert.Equal(P1, r.PaneFor(P1));
        Assert.Equal(P1, SplitTree.FirstPane(r.Root));
    }
}
