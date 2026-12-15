using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Pane strips (fractal PR 4a): the focused pane, the ⋯ menu, Close pane, and that one pane (or the setting off) is today's.
public class PaneRulesTests
{
    sealed record T(string Name);
    static readonly T A = new("a"), B = new("b"), C = new("c");
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003"), Gone = new("00000000-0000-0000-0000-0000000000ff");
    static readonly SplitNode One = new Pane(P1);
    static readonly SplitNode Two = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2));
    // P1 on the left; P2 above P3 on the right.
    static readonly SplitNode Three = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));

    // ── Focus ──

    [Fact]
    public void Focus_ThePaneLeftKeepsItsTab_AndTheNewOnesTabBecomesActive()
    {
        var map = new Dictionary<Guid, T> { [P2] = B };
        Assert.Equal((P2, B), PaneRules.Focus(Two, P1, A, map, P2));
        Assert.Equal(new Dictionary<Guid, T> { [P1] = A }, map); // P2's entry is the active tab now
        Assert.Equal((P1, A), PaneRules.Focus(Two, P2, B, map, P1)); // and back
        Assert.Equal(new Dictionary<Guid, T> { [P2] = B }, map);
    }

    [Fact]
    public void Focus_AnEmptyPaneShowsNothing_AndLeavingEmptyLeavesNoEntry()
    {
        var map = new Dictionary<Guid, T> { [P1] = C };
        Assert.Equal((P2, (T?)null), PaneRules.Focus(Two, P1, null, map, P2)); // P1 showed nothing: its stale entry goes
        Assert.Empty(map);
    }

    [Fact]
    public void Focus_SamePaneOrOnePane_ChangesNothing()
    {
        var map = new Dictionary<Guid, T> { [P2] = B };
        Assert.Equal((P1, A), PaneRules.Focus(Two, P1, A, map, P1));
        Assert.Equal((P1, A), PaneRules.Focus(Two, Gone, A, map, P1)); // unknown focus is the first pane
        foreach (var to in new[] { P1, P2, Gone })
            Assert.Equal((P1, A), PaneRules.Focus(One, P1, A, map, to));
        Assert.Equal(new Dictionary<Guid, T> { [P2] = B }, map);
        // Split panes off: the shown tree is one pane (PanePlacement.Effective), so focus never moves.
        Assert.Equal((P2, B), PaneRules.Focus(PanePlacement.Effective(false, Two, P2), P2, B, map, P1));
    }

    // ── The ⋯ menu ──

    [Fact]
    public void Menu_SplitsNeedRoomForTwoMinimums_CloseNeedsAnotherPane()
    {
        double w = 2 * SplitTree.MinPaneWidth + SplitTree.DividerDip, h = 2 * SplitTree.MinPaneHeight + SplitTree.DividerDip;
        Assert.Equal((true, true, true), PaneRules.Menu(Two, P1, w, h));
        Assert.Equal((false, true, true), PaneRules.Menu(Two, P1, w - 1, h));
        Assert.Equal((true, false, true), PaneRules.Menu(Two, P1, w, h - 1));
        Assert.Equal((true, true, false), PaneRules.Menu(One, P1, w, h)); // one pane: no Close
        Assert.Equal((false, false, false), PaneRules.Menu(Two, Gone, 5000, 5000)); // unknown pane
    }

    [Fact]
    public void SplitWith_NeedsRoomAndATabLeftBehind()
    {
        double w = 2 * SplitTree.MinPaneWidth + SplitTree.DividerDip, h = 2 * SplitTree.MinPaneHeight + SplitTree.DividerDip;
        Assert.Equal((true, true), PaneRules.SplitWith(One, P1, w, h, staying: 1));
        Assert.Equal((false, false), PaneRules.SplitWith(One, P1, w, h, staying: 0)); // the pane would empty and close
        Assert.Equal((false, true), PaneRules.SplitWith(Two, P1, w - 1, h, staying: 2)); // no room to split right
        Assert.Equal((true, false), PaneRules.SplitWith(Two, P1, w, h - 1, staying: 2));
        Assert.Equal((false, false), PaneRules.SplitWith(Two, Gone, 5000, 5000, staying: 3)); // unknown pane
    }

    [Fact]
    public void Menu_GreysSplitsAtMaxDepth()
    {
        SplitNode tree = One;
        var deepest = P1;
        for (var i = 0; i < SplitTree.MaxDepth; i++) (tree, deepest) = SplitTree.SplitPane(tree, deepest, SplitDir.Horizontal);
        Assert.False(SplitTree.CanSplit(tree, deepest));
        Assert.Equal((false, false, true), PaneRules.Menu(tree, deepest, 5000, 5000));
    }

    // ── Close pane ──

    static (SplitNode Layout, Guid Focused, T? Active)? Close(SplitNode layout, Guid focused, T? active,
        Dictionary<Guid, T> map, Guid pane, Dictionary<T, Guid> panes) =>
        PaneRules.Close(layout, focused, active, map, pane, panes.Keys.Where(t => ShownRules.PaneOf(layout, panes[t]) == pane),
            (t, p) => panes[t] = p);

    [Fact]
    public void Close_TheFocusedPane_FocusGoesToItsSibling_WhichKeepsItsTab()
    {
        var map = new Dictionary<Guid, T> { [P2] = B };
        var panes = new Dictionary<T, Guid> { [A] = P1, [C] = P1, [B] = P2 };
        var done = Close(Two, P1, A, map, P1, panes)!.Value;
        Assert.Equal(new Pane(P2), done.Layout); // the last split: one pane, today's view
        Assert.Equal((P2, B), (done.Focused, done.Active));
        Assert.Empty(map);
        Assert.All(panes.Values, p => Assert.Equal(P2, p)); // every tab moved
    }

    [Fact]
    public void Close_TheFocusedPane_AnEmptySiblingShowsTheClosedPanesTab()
    {
        var map = new Dictionary<Guid, T>();
        var panes = new Dictionary<T, Guid> { [A] = P1 };
        var done = Close(Two, P1, A, map, P1, panes)!.Value;
        Assert.Equal((P2, A), (done.Focused, done.Active));
        Assert.Equal(P2, panes[A]);
    }

    [Fact]
    public void Close_AnUnfocusedPane_TheFocusStays_AndItsTabFillsAnEmptySibling()
    {
        // P3 closed: its sibling P2 (unfocused, empty) shows P3's tab; P1 keeps the focus and its tab.
        var map = new Dictionary<Guid, T> { [P3] = C };
        var panes = new Dictionary<T, Guid> { [A] = P1, [C] = P3 };
        var done = Close(Three, P1, A, map, P3, panes)!.Value;
        Assert.Equal(new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2)), done.Layout);
        Assert.Equal((P1, A), (done.Focused, done.Active));
        Assert.Equal(new Dictionary<Guid, T> { [P2] = C }, map);
        Assert.Equal(P2, panes[C]);
        Assert.Equal(P1, panes[A]);
        // A sibling showing its own tab keeps it.
        map = new() { [P2] = B, [P3] = C };
        Assert.Equal((P1, A), Close(Three, P1, A, map, P3, new() { [C] = P3, [B] = P2 }) is { } d ? (d.Focused, d.Active) : default);
        Assert.Equal(new Dictionary<Guid, T> { [P2] = B }, map);
    }

    [Fact]
    public void Close_AnUnfocusedPane_NextToTheFocusedOne_FillsAnEmptyFocusedPane()
    {
        var map = new Dictionary<Guid, T> { [P2] = B };
        Assert.Equal((P1, B), Close(Two, P1, null, map, P2, new() { [B] = P2 }) is { } d ? (d.Focused, d.Active) : default);
        Assert.Empty(map);
        map = new() { [P2] = B };
        Assert.Equal((P1, A), Close(Two, P1, A, map, P2, new() { [B] = P2 }) is { } e ? (e.Focused, e.Active) : default);
    }

    [Fact]
    public void Close_TheLastOrAnUnknownPane_DoesNothing()
    {
        var map = new Dictionary<Guid, T> { [P2] = B };
        var panes = new Dictionary<T, Guid> { [A] = P1 };
        Assert.Null(Close(One, P1, A, map, P1, panes));
        Assert.Null(Close(Two, P1, A, map, Gone, panes));
        Assert.Equal(new Dictionary<Guid, T> { [P2] = B }, map);
        Assert.Equal(P1, panes[A]);
    }

    // ── Toggling the setting (review-250 Low 1, review-250b O1) ──

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    public void OnToggle_NothingDuringShowAll_ResumeOnlyASplitView(bool split, bool showingAll, bool build, bool resume) =>
        Assert.Equal((build, resume), PaneRules.OnToggle(split, showingAll));

    // ── Strips over the pane rects ──

    [Fact]
    public void Bodies_LeaveEachPanesStripUncovered_NeverInsideOut()
    {
        var full = PanePlacement.Bodies(Two, 0, 0, 1000, 800, 1.0)!;
        var under = PanePlacement.Bodies(Two, 0, 0, 1000, 800, 1.0, 36)!;
        foreach (var p in new[] { P1, P2 })
            Assert.Equal(full[p] with { Top = full[p].Top + 36 }, under[p]);
        Assert.Equal(new PxRect(0, 10, 50, 10), PanePlacement.UnderStrip(new PxRect(0, 0, 50, 10), 36));
        Assert.Equal(new PxRect(0, 0, 50, 10), PanePlacement.UnderStrip(new PxRect(0, 0, 50, 10), -5));
        Assert.Null(PanePlacement.Bodies(One, 0, 0, 1000, 800, 1.0, 36)); // one pane: today's placement, no strip
    }

    [Fact]
    public void ShownFocusedLast_GivesATabShownInTwoUnfocusedPanesOnce() => // review-250b Nit 1 (O3)
        Assert.Equal([B, A], ShownRules.ShownFocusedLast(Three, P1, A, new Dictionary<Guid, T> { [P2] = B, [P3] = B }).ToArray());

    [Fact]
    public void AdminOpener_LastsFiveMinutes() => // review-249b Low 3
        Assert.Contains("const long AdminOpenerMs = 300_000;", Read("ViewManager.NewWindows.cs"));
}
