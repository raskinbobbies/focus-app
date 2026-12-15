using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Close pane's Undo (fractal PR 4b): the tree and its tabs come back, unless the panes changed since.
public class PaneUndoTests
{
    sealed class T(string name, Guid pane)
    {
        public Guid Pane = pane;
        public override string ToString() => name;
    }

    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003");
    static readonly SplitNode Two = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2));
    static readonly SplitNode Three = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));

    /// Close pane as the view window does it: Record, then PaneRules.Close. Returns the record and Close's result.
    static (PaneClose<T> Undo, SplitNode Layout, Guid Focused, T? Active) Close(SplitNode layout, Guid focused, T? active,
        Dictionary<Guid, T> map, Guid pane, List<T> tabs)
    {
        var inPane = tabs.Where(t => ShownRules.PaneOf(layout, t.Pane) == pane);
        var undo = PaneUndo.Record(layout, focused, active, map, pane, inPane)!;
        var done = PaneRules.Close(layout, focused, active, map, pane, inPane, (t, p) => t.Pane = p)!.Value;
        return (undo, done.Layout, done.Focused, done.Active);
    }

    static (SplitNode, Guid, T?)? Undo(PaneClose<T> c, SplitNode now, Guid focused, T? active, Dictionary<Guid, T> map, List<T> live) =>
        PaneUndo.Undo(c, now, focused, active, map, live, t => t.Pane, (t, p) => t.Pane = p);

    [Fact]
    public void Undo_AnUnfocusedPane_ComesBackWithItsTabs()
    {
        T a = new("a", P1), b = new("b", P2), c = new("c", P2);
        var tabs = new List<T> { a, b, c };
        var map = new Dictionary<Guid, T> { [P2] = b };
        var (undo, layout, focus, active) = Close(Two, P1, a, map, P2, tabs);
        Assert.Equal((P1, P1, P1), (b.Pane, c.Pane, focus));
        Assert.Equal((Two, P1, a), Undo(undo, layout, focus, active, map, tabs));
        Assert.Equal((P2, P2, P1), (b.Pane, c.Pane, a.Pane));
        Assert.Equal(new Dictionary<Guid, T> { [P2] = b }, map);
    }

    [Fact]
    public void Undo_TheFocusedPane_GetsTheFocusBack()
    {
        T a = new("a", P1), b = new("b", P2);
        var tabs = new List<T> { a, b };
        var map = new Dictionary<Guid, T> { [P2] = b };
        var (undo, layout, focus, active) = Close(Two, P1, a, map, P1, tabs);
        Assert.Equal((P2, b), (focus, active)); // P2 kept showing its tab
        Assert.Equal((Two, P1, a), Undo(undo, layout, focus, active, map, tabs));
        Assert.Equal(new Dictionary<Guid, T> { [P2] = b }, map);
        Assert.Equal(P1, a.Pane);
    }

    [Fact]
    public void Undo_ATabPickedAfterTheClose_GoesBackShown_AndTheNeighbourShowsItsOwnAgain()
    {
        T a = new("a", P1), b = new("b", P2), c = new("c", P1);
        var tabs = new List<T> { a, b, c };
        var map = new Dictionary<Guid, T> { [P2] = b };
        var (undo, layout, focus, _) = Close(Two, P1, a, map, P1, tabs);
        Assert.Equal((Two, P1, c), Undo(undo, layout, focus, c, map, tabs)); // c was picked in the merged pane
        Assert.Equal(new Dictionary<Guid, T> { [P2] = b }, map);
        // The neighbour's own tab picked after the close stays shown there.
        T d = new("d", P1), e = new("e", P2), f = new("f", P2);
        tabs = [d, e, f];
        map = new Dictionary<Guid, T> { [P1] = d };
        (undo, layout, focus, _) = Close(Two, P2, e, map, P1, tabs);
        Assert.Equal((Two, P2, f), Undo(undo, layout, focus, f, map, tabs));
        Assert.Equal(new Dictionary<Guid, T> { [P1] = d }, map);
    }

    [Fact]
    public void Undo_TabsClosedOrMovedSince_StayWhereTheyAre()
    {
        T a = new("a", P1), b = new("b", P2), c = new("c", P2), x = new("x", P3);
        var tabs = new List<T> { a, b, c, x };
        var map = new Dictionary<Guid, T> { [P2] = b, [P3] = x };
        var (undo, layout, focus, active) = Close(Three, P1, a, map, P2, tabs); // P2's tabs go to P3
        Assert.Equal((P3, P3), (b.Pane, c.Pane));
        Assert.Equal(new Dictionary<Guid, T> { [P3] = x }, map); // P3 keeps showing its own tab
        tabs.Remove(c);
        tabs.Remove(x); // the neighbour's shown tab closed since (review-259 Low 1)
        map.Remove(P3);
        b.Pane = P1; // moved on since
        Assert.Equal((Three, P1, a), Undo(undo, layout, focus, active, map, tabs));
        Assert.Equal((P1, P3), (b.Pane, c.Pane));
        Assert.Empty(map); // the pane comes back empty, and P3 never shows the closed x again
    }

    [Fact]
    public void Undo_TheTreeChangedSince_DoesNothing()
    {
        T a = new("a", P1), b = new("b", P2);
        var tabs = new List<T> { a, b };
        var map = new Dictionary<Guid, T> { [P2] = b };
        var (undo, _, focus, active) = Close(Two, P1, a, map, P2, tabs);
        var resized = new Split(SplitDir.Horizontal, 0.3, new Pane(P1), new Pane(P3));
        Assert.Null(Undo(undo, resized, focus, active, map, tabs));
        Assert.Equal(P1, b.Pane);
        Assert.Empty(map);
    }

    [Fact]
    public void Undo_AnEmptyFocusedPane_ComesBackEmptyAndFocused()
    {
        T a = new("a", P1);
        var tabs = new List<T> { a };
        var map = new Dictionary<Guid, T> { [P1] = a };
        var (undo, layout, focus, active) = Close(Two, P2, null, map, P2, tabs);
        Assert.Equal((P1, a), (focus, active));
        Assert.Equal((Two, P2, (T?)null), Undo(undo, layout, focus, active, map, tabs));
        Assert.Equal(new Dictionary<Guid, T> { [P1] = a }, map);
    }

    [Fact]
    public void Record_NullForTheLastPane()
    {
        Assert.Null(PaneUndo.Record<T>(new Pane(P1), P1, null, new Dictionary<Guid, T>(), P1, []));
        Assert.Null(PaneUndo.Record<T>(Two, P1, null, new Dictionary<Guid, T>(), P3, []));
    }

    [Fact]
    public void Name_TellsThePanesApart() // review-256 Low 6
    {
        Assert.Equal("Pane 1 tabs, focused", StripRules.Name(0, "tabs", true));
        Assert.Equal("Pane 3 menu", StripRules.Name(2, "menu", false));
    }

    [Fact]
    public void FrontPane_ShownInAnotherPane_OrAnAdminWindowInAnEmptyOne()
    {
        T a = new("a", P1), b = new("b", P2), adm = new("adm", P3), other = new("other", P2);
        var map = new Dictionary<Guid, T> { [P2] = b };
        Assert.Equal(P2, StripRules.FrontPane(Three, P1, map, b, P2, admin: false));
        Assert.Equal(P3, StripRules.FrontPane(Three, P1, map, adm, P3, admin: true)); // P3 shows nothing: the admin window is what is there
        Assert.Null(StripRules.FrontPane(Three, P1, map, adm, P3, admin: false)); // any other window is hidden there
        Assert.Null(StripRules.FrontPane(Three, P1, map, other, P2, admin: true)); // behind P2's shown window
        Assert.Null(StripRules.FrontPane(Three, P1, map, a, P1, admin: true)); // the focused pane already
        Assert.Null(StripRules.FrontPane(new Pane(P1), P1, map, adm, P3, admin: true)); // one pane
        Assert.Null(StripRules.FrontPane(Three, P1, map, null, P3, admin: true));
    }

    [Fact]
    public void FrontPane_AStaleEvent_FocusesNothing() // owner, fractal-j: Stremio and Brave flashing
    {
        T brave = new("brave", P1);
        // A wheel switch focused P2 (Stremio) while Brave's foreground event was still queued; then Stremio came in front.
        var map = new Dictionary<Guid, T> { [P1] = brave };
        Assert.Null(StripRules.FrontPane(Two, P2, map, brave, P1, admin: false, stillInFront: false));
        Assert.Equal(P1, StripRules.FrontPane(Two, P2, map, brave, P1, admin: false, stillInFront: true)); // a real click into Brave
        Assert.Null(StripRules.FrontPane(Two, P2, map, brave, P1, admin: true, stillInFront: false));
    }

    [Fact]
    public void FrontPane_InFlightEvents_SettleInsteadOfFlipping()
    {
        // Two foreground events in flight, handled late. Without the front check each focuses the other's pane, sets
        // its window in front, and queues one more event: the panes swap for as long as they come (the owner's flashing).
        T brave = new("brave", P1), stremio = new("stremio", P2);
        Guid focused = P2;
        T active = stremio;
        var map = new Dictionary<Guid, T> { [P1] = brave };
        var front = stremio;
        var queue = new Queue<T>([brave, stremio]);
        var flips = 0;
        while (queue.Count > 0 && flips < 50)
        {
            var e = queue.Dequeue();
            if (StripRules.FrontPane(Two, focused, map, e, e.Pane, admin: false, stillInFront: e == front) is not { } pane) continue;
            (focused, var next) = PaneRules.Focus(Two, focused, active, map, pane);
            active = next ?? e;
            front = e; // FocusPane's layout gives its window the keyboard: one more event
            queue.Enqueue(e);
            flips++;
        }
        Assert.Equal(0, flips);
        Assert.Equal(P2, focused);
    }

    [Fact]
    public void Stale_WhenAStripMissesOrKeepsATab() // owner, fractal-j: Stremio shown in a pane whose strip had no tab
    {
        T brave = new("brave", P1), stremio = new("stremio", P2);
        var tabs = new List<T> { brave, stremio };
        bool InP2(T t) => ShownRules.PaneOf(Two, t.Pane) == P2;
        Assert.True(StripRules.Stale(new List<T>(), tabs, InP2)); // shown there, not listed
        Assert.False(StripRules.Stale([stremio], tabs, InP2));
        Assert.True(StripRules.Stale([stremio, brave], tabs, InP2)); // lists a tab of another pane
        Assert.False(StripRules.Stale(new List<T>(), new List<T> { brave }, InP2));
    }

    [Fact]
    public void StaleNote_PaneAndCountsOnly()
    {
        Assert.Equal("pane strip listed again: pane 00000000, listed 0, expected 1", StripRules.StaleNote(P2, 0, 1, 0));
        Assert.EndsWith("(4 lines before it left out)", StripRules.StaleNote(P2, 2, 1, 4));
    }

    [Fact]
    public void Realised_CountsDrawnTabs_AndNamesTheFirstGap() // owner, fractal-k: an empty band over Stremio's pane
    {
        StripRules.Container drawn = new(true, true, 120), none = new(false, false, 0),
            hidden = new(true, false, 120), flat = new(true, true, 0.5);
        Assert.Equal((1, (string?)null), StripRules.Realised([drawn], 300));
        Assert.Equal((0, (string?)null), StripRules.Realised([], 0)); // lists nothing: nothing to draw
        Assert.Equal((0, "no container"), StripRules.Realised([none], 300));
        Assert.Equal((1, "not visible"), StripRules.Realised([drawn, hidden, flat], 300));
        Assert.Equal((0, "zero width"), StripRules.Realised([flat], 300));
        Assert.Equal((0, "strip zero width"), StripRules.Realised([drawn], 0));
    }

    [Fact]
    public void UnrealisedNote_PaneCountsAndReasonOnly()
    {
        Assert.Equal("pane strip tab not drawn: pane 00000000, expected 1, realised 0, no container; after layout 1",
            StripRules.UnrealisedNote(P2, 1, 0, "no container", 1, 0));
        Assert.EndsWith("after layout 0 (2 lines before it left out)", StripRules.UnrealisedNote(P2, 1, 0, "zero width", 0, 2));
    }
}
