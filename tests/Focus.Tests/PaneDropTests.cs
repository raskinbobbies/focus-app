using System.Text.RegularExpressions;
using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Dragging tabs between panes (fractal PR 5): the drop-zone hit rules, what a drop does, and the wiring that keeps the
/// setting off (or one pane) today's drag and sends a cross-view drop through MoveChecked.
public class PaneDropTests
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
    static readonly PxRect Body = new(100, 200, 500, 600); // 400 by 400

    // ── Hit rules ──

    [Fact]
    public void PaneAt_FindsTheBody_NotAGapOrAnEmptyBody()
    {
        var bodies = new Dictionary<Guid, PxRect> { [P1] = new(0, 36, 100, 200), [P2] = new(106, 36, 200, 200), [P3] = new(300, 0, 300, 50) };
        Assert.Equal(P1, PaneDrop.PaneAt(bodies, 0, 36));
        Assert.Equal(P2, PaneDrop.PaneAt(bodies, 199, 199));
        Assert.Null(PaneDrop.PaneAt(bodies, 103, 100)); // the divider gap
        Assert.Null(PaneDrop.PaneAt(bodies, 50, 10)); // the strip above the body
        Assert.Null(PaneDrop.PaneAt(bodies, 100, 100)); // right edge is exclusive
        Assert.Null(PaneDrop.PaneAt(bodies, 300, 10)); // an empty body never takes a drop
    }

    [Theory]
    [InlineData(300, 400, DropZone.Middle)]
    [InlineData(100, 400, DropZone.Left)]
    [InlineData(199, 400, DropZone.Left)]
    [InlineData(200, 400, DropZone.Middle)] // the first pixel past the quarter (its centre is at 0.25125)
    [InlineData(499, 400, DropZone.Right)]
    [InlineData(300, 200, DropZone.Top)]
    [InlineData(300, 599, DropZone.Bottom)]
    [InlineData(110, 250, DropZone.Left)] // a corner: the nearer edge
    [InlineData(150, 210, DropZone.Top)]
    [InlineData(480, 590, DropZone.Bottom)]
    public void Zone_OuterQuarterIsAnEdge_ElseTheMiddle(int x, int y, DropZone want) =>
        Assert.Equal(want, PaneDrop.Zone(Body, x, y, sideways: true, down: true));

    [Fact]
    public void Zone_APixelCentredOnTheQuarterLineIsTheMiddle()
    {
        var narrow = new PxRect(0, 0, 6, 400); // pixel 1's centre is at 1.5 / 6 = 0.25 exactly
        Assert.Equal(DropZone.Middle, PaneDrop.Zone(narrow, 1, 200, sideways: true, down: true));
        Assert.Equal(DropZone.Left, PaneDrop.Zone(narrow, 0, 200, sideways: true, down: true));
    }

    [Fact]
    public void Zone_AnEdgeThatCantSplitIsTheMiddle_AndOutsideIsNothing()
    {
        Assert.Equal(DropZone.Middle, PaneDrop.Zone(Body, 101, 400, sideways: false, down: true));
        Assert.Equal(DropZone.Middle, PaneDrop.Zone(Body, 498, 400, sideways: false, down: true));
        Assert.Equal(DropZone.Top, PaneDrop.Zone(Body, 300, 201, sideways: false, down: true));
        Assert.Equal(DropZone.Middle, PaneDrop.Zone(Body, 300, 201, sideways: true, down: false));
        Assert.Equal(DropZone.Left, PaneDrop.Zone(Body, 101, 400, sideways: true, down: false));
        Assert.Null(PaneDrop.Zone(Body, 99, 400, true, true));
        Assert.Null(PaneDrop.Zone(Body, 300, 600, true, true));
        Assert.Null(PaneDrop.Zone(Body with { Right = 100 }, 100, 400, true, true));
        Assert.Null(PaneDrop.Zone(Body with { Bottom = 100 }, 300, 150, true, true)); // inside out
    }

    [Fact]
    public void Plan_EdgesSplitThatSide_TheMiddleMoves_AndANoOpIsNull()
    {
        Assert.Equal(((SplitDir?)SplitDir.Horizontal, true), PaneDrop.Plan(DropZone.Left, false, false));
        Assert.Equal(((SplitDir?)SplitDir.Horizontal, false), PaneDrop.Plan(DropZone.Right, false, false));
        Assert.Equal(((SplitDir?)SplitDir.Vertical, true), PaneDrop.Plan(DropZone.Top, false, false));
        Assert.Equal(((SplitDir?)SplitDir.Vertical, false), PaneDrop.Plan(DropZone.Bottom, false, false));
        Assert.Equal(((SplitDir?)null, false), PaneDrop.Plan(DropZone.Middle, false, false));
        Assert.Null(PaneDrop.Plan(DropZone.Middle, allFromHere: true, emptiesHere: false));
        // Splitting off a pane's every tab would only close it again: its middle, and that changes nothing.
        Assert.Null(PaneDrop.Plan(DropZone.Right, allFromHere: true, emptiesHere: true));
        Assert.Equal(((SplitDir?)SplitDir.Vertical, false), PaneDrop.Plan(DropZone.Bottom, allFromHere: true, emptiesHere: false));
    }

    [Fact]
    public void Lit_IsTheHalfTheNewPaneTakes_OrTheBody()
    {
        Assert.Equal(Body, PaneDrop.Lit(Body, DropZone.Middle));
        Assert.Equal(new PxRect(100, 200, 300, 600), PaneDrop.Lit(Body, DropZone.Left));
        Assert.Equal(new PxRect(300, 200, 500, 600), PaneDrop.Lit(Body, DropZone.Right));
        Assert.Equal(new PxRect(100, 200, 500, 400), PaneDrop.Lit(Body, DropZone.Top));
        Assert.Equal(new PxRect(100, 400, 500, 600), PaneDrop.Lit(Body, DropZone.Bottom));
    }

    // ── What a drop does ──

    static (SplitNode Layout, Guid Focused, T? Show) Move(SplitNode layout, Guid focused, T? active, Dictionary<Guid, T> shown,
        List<T> tabs, Guid to, params T[] moving) =>
        PaneDrop.Move(layout, focused, active, shown, tabs, t => t.Pane, moving, to, (t, p) => t.Pane = p);

    [Fact]
    public void Move_OneTab_FocusesItsNewPane_AndThePaneLeftKeepsItsTab()
    {
        T a = new("a", P1), b = new("b", P1), c = new("c", P2);
        var shown = new Dictionary<Guid, T> { [P2] = c };
        var (layout, focused, show) = Move(Two, P1, a, shown, [a, b, c], P2, b);
        Assert.Equal((Two, P2, b), (layout, focused, show));
        Assert.Equal(P2, b.Pane);
        Assert.Equal(new Dictionary<Guid, T> { [P1] = a }, shown); // the focused pane has no entry
    }

    [Fact]
    public void Move_TheShownTab_LeavesItsPaneShowingItsFirstTabLeft()
    {
        T a = new("a", P1), b = new("b", P1), c = new("c", P2), d = new("d", P3), e = new("e", P3);
        var shown = new Dictionary<Guid, T> { [P3] = e };
        var (_, focused, show) = Move(Three, P1, a, shown, [a, b, c, d, e], P2, a, e);
        Assert.Equal((P2, a), (focused, show)); // a selection shows the shown tab when it moved
        Assert.Equal(new Dictionary<Guid, T> { [P1] = b, [P3] = d }, shown);
    }

    [Fact]
    public void Move_ASelection_KeepsWhatTheTargetShowed_WhenTheShownTabStays()
    {
        T a = new("a", P1), b = new("b", P1), c = new("c", P1), d = new("d", P2);
        var shown = new Dictionary<Guid, T> { [P2] = d };
        var (_, focused, show) = Move(Two, P1, a, shown, [a, b, c, d], P2, b, c);
        Assert.Equal((P2, d), (focused, show));
        Assert.Equal(new Dictionary<Guid, T> { [P1] = a }, shown);
        // Into a pane that showed nothing: the first moved tab.
        T x = new("x", P1), y = new("y", P1), z = new("z", P1);
        var none = new Dictionary<Guid, T>();
        Assert.Equal(y, Move(Two, P1, x, none, [x, y, z], P2, y, z).Show);
    }

    [Fact]
    public void Move_TheLastTabOut_ClosesItsPane_ButAnEmptyTargetStays()
    {
        T a = new("a", P1), b = new("b", P2);
        var shown = new Dictionary<Guid, T> { [P2] = b };
        var (layout, focused, show) = Move(Two, P1, a, shown, [a, b], P2, a);
        Assert.Equal(new Pane(P2), layout);
        Assert.Equal((P2, a), (focused, show));
        Assert.Empty(shown);
        // An empty pane that had no tabs (a fresh split) is the target, or just stays.
        T c = new("c", P1), d = new("d", P1);
        var (kept, _, _) = Move(Three, P1, c, new Dictionary<Guid, T>(), [c, d], P3, d);
        Assert.Equal(Three, kept);
    }

    [Fact]
    public void Move_WithinItsOwnPane_ChangesNoPaneAndShowsTheTab()
    {
        T a = new("a", P1), b = new("b", P1), c = new("c", P2);
        var shown = new Dictionary<Guid, T> { [P2] = c };
        Assert.Equal((Two, P1, b), Move(Two, P1, a, shown, [a, b, c], P1, b));
        Assert.Equal(new Dictionary<Guid, T> { [P2] = c }, shown);
        Assert.Equal((Two, P1, a), Move(Two, P1, a, shown, [a, b, c], P1, a, b)); // a selection keeps the shown tab
    }

    [Fact]
    public void Emptied_NamesPanesThatHadTabsAndHaveNone()
    {
        Assert.Equal([P1], PaneDrop.Emptied(Three, [P1, P2], [P2, P2]));
        Assert.Empty(PaneDrop.Emptied(Three, [P1, P2], [P1, P2]));
        Assert.Equal([P1, P3], PaneDrop.Emptied(Three, [P1, P3, P1], [P2])); // each once
        Assert.Empty(PaneDrop.Emptied(Three, [], [])); // an empty pane that had nothing stays
        // An id not in the tree counts as the pane PaneOf gives it (the first): that pane still holds a tab (review-260 R4).
        Assert.Empty(PaneDrop.Emptied(Three, [P1], [Guid.NewGuid()]));
        Assert.Empty(PaneDrop.Emptied(Three, [P1], [Guid.Empty]));
        Assert.Equal([P1], PaneDrop.Emptied(Three, [Guid.Empty], [P2]));
    }

    /// A drag of pane P1's last tab to another view: the move runs (and P1 closes) only when MoveGate allows it, as
    /// DropOnPane's allowed flag does through ViewManager.MoveTabs.
    [Theory]
    [InlineData(MoveSeen.Same, true)]
    [InlineData(MoveSeen.Listed, false)]
    [InlineData(MoveSeen.Unsure, false)]
    public void CrossViewDrop_ClosesTheEmptiedPane_OnlyWhenTheMoveIsAllowed(MoveSeen seen, bool closes)
    {
        T a = new("a", P1), b = new("b", P2);
        var tabs = new List<T> { a, b };
        var from = new[] { P1 };
        var allowed = false;
        MoveGate.Run([a], _ => (false, false), _ => seen, () => { allowed = true; tabs.Remove(a); });
        var layout = Two;
        if (allowed)
            foreach (var pane in PaneDrop.Emptied(layout, from, tabs.Select(t => t.Pane)))
                if (PaneRules.Close(layout, P1, (T?)null, new Dictionary<Guid, T>(), pane, [], (_, _) => { }) is { } done)
                    layout = done.Layout;
        Assert.Equal(closes, allowed);
        Assert.Equal(closes ? new Pane(P2) : Two, layout);
        Assert.Equal(closes ? [b] : [a, b], tabs);
    }

    // ── The wiring (needs WPF: its source is checked) ──

    [Fact]
    public void Wiring_SettingOffOrOnePane_DragsAsToday()
    {
        var drag = Read("ViewWindow.TabDrag.cs");
        Assert.Contains("if (!show || _ws == null || !Host.IsVisible || _strips.Count > 0) return;", Body(drag, "void ITabDragHost.DragZones("));
        Assert.Contains("return PaneSpotAt(tabs, at) || SpotAt(tabs, at) != null;", Body(drag, "bool ITabDragHost.DragOver("));
        Assert.Contains("if (DropOnPane(tabs) || _ws is not { } ws || _dropSpot is not { } spot) return;", Body(drag, "void ITabDragHost.Drop("));
        var pane = Read("ViewWindow.PaneDrag.cs");
        Assert.StartsWith("bool PaneSpotAt(IReadOnlyList<TabBase> tabs, Native.POINT p)\n    {\n        if (!Settings.Current.SplitPanes || _ws is not { } ws) { HidePaneDrop(close: false); return false; }",
            Body(pane, "bool PaneSpotAt("));
        Assert.Contains("if (_ws is not { } ws || _strips.Count == 0 || !IsVisible", Body(pane, "PaneSpot? SpotIn("));
        Assert.Contains("if (_paneSpot is not { } spot || _ws is not { } ws) return false;", Body(pane, "bool DropOnPane("));
        Assert.Contains("if (_strips.Count == 0 || ShownLayout() is not Split layout) return false;", Body(pane, "bool PaneMoveItems("));
        var code = Read("ViewWindow.xaml.cs");
        Assert.Contains("_strips.Count > 0 && ShownLayout() is Split split\n        ? SplitTree.Panes(split)", code);
        Assert.Contains(": Bars.SelectMany(b => b.Shown);", code);
        Assert.Contains("Ordered().Where(t => _strips.Count > 0 || t.Area != TabArea.Left || !ws.CollapsedGroups.Contains(t.Group))", Body(code, "void Pick("));
        Assert.Contains("if (!tab.IsEmail && !PaneMoveItems(menu, ws, tabs))", Body(code, "void TabMenu("));
        Assert.Contains("bar.DragHost = this;", Body(Read("ViewWindow.PaneStrips.cs"), "PaneStrip NewStrip("));
    }

    [Fact]
    public void Wiring_CrossViewGoesThroughMoveTabs_AndNeverSplits()
    {
        var pane = Read("ViewWindow.PaneDrag.cs");
        var drop = Body(pane, "bool DropOnPane(");
        // The target pane is focused, and emptied panes here close, only once MoveChecked has allowed the move.
        Assert.Contains("if (spot.Win != this)\n        {\n            if (spot.Win._ws is not { } to || to == ws) return true;\n"
            + "            var from = moving.Select(t => ShownRules.PaneOf(ws.Layout, t.PaneId)).ToHashSet();\n"
            + "            var allowed = false;\n            \n"
            + "            LeaveMany(ws, moving, () => _views.MoveTabs(moving, ws, to, () => { allowed = true; spot.Win.FocusPane(spot.Pane); }));\n"
            + "            if (allowed) CloseEmptiedPanes(ws, from);\n            return true;\n        }", drop);
        Assert.Single(Regex.Matches(pane, @"FocusPane\("));
        Assert.Single(Regex.Matches(pane, @"CloseEmptiedPanes\(ws"));
        Assert.Contains("MoveChecked(moving, \"move to view\", manual: true, () =>\n        {\n            if (moving.Count > 0) allowed?.Invoke();\n"
            + "            foreach (var t in moving) MoveTab(t, from, to);\n        });", Body(Read("ViewManager.cs"), "public void MoveTabs("));
        // A tab closed during the drag is left out; the move is saved.
        Assert.Contains("var moving = tabs.Where(t => !t.IsEmail && ws.Tabs.Contains(t)).ToList();\n        if (moving.Count == 0) return true;", drop);
        Assert.Contains("ws.FocusedPane = focused;\n        _views.Save();\n        BuildPanes();", Body(pane, "void MoveToPane("));
        var close = Body(pane, "void CloseEmptiedPanes(");
        Assert.Contains("if (_ws != ws || ShownLayout() is not Split) return;", close);
        // Email items never hold a pane open (sweep2 3).
        Assert.Contains("PaneDrop.Emptied(ws.Layout, from, ws.Tabs.Where(t => !t.IsEmail).Select(t => t.PaneId))", close);
        Assert.Contains("PaneRules.Close(ws.Layout, ws.FocusedPane, active, ws.PaneShown, pane, [], (_, _) => { })", close);
        // The focus follows the close, then the strips are rebuilt and the merged pane shows its tab (review-260 R1-R3).
        Assert.Contains("(ws.Layout, ws.FocusedPane, active) = (done.Layout, done.Focused, done.Active);", close);
        Assert.Contains("_views.Save();\n        BuildPanes();\n"
            + "        if (active != null && active != _active) Select(active, remember: false, \"pane emptied\");\n        Resume();", close);
        // Move to view ▸ closes the panes it emptied the same way: only once MoveChecked allowed the move.
        var code = Read("ViewWindow.xaml.cs");
        Assert.Contains("var allowed = false;\n        LeaveMany(ws, tabs, () => _views.MoveTabs(tabs, ws, to, () => allowed = true));\n"
            + "        if (allowed) CloseEmptiedPanes(ws, from);", Body(code, "void MoveToView("));
        Assert.Contains("item.Click += (_, _) => Dispatcher.BeginInvoke(() => MoveToView(ws, tabs, v));", code);
        Assert.Single(Regex.Matches(code, @"_views\.MoveTabs\("));
        Assert.DoesNotContain("CloseWindow", close); // the tree only: no window or app is closed
        Assert.DoesNotContain("CloseTab", close);
        Assert.Single(Regex.Matches(pane, @"_views\.MoveTabs\(")); // MoveChecked runs inside it (ViewManager.MoveTabs)
        Assert.Contains("MoveChecked(moving, \"move to view\", manual: true,", Body(Read("ViewManager.cs"), "public void MoveTabs("));
        var spot = Body(pane, "PaneSpot? SpotIn(");
        Assert.Contains("var (right, down, _) = own && _strips.TryGetValue(pane, out var strip)", spot);
        Assert.Contains("PaneDrop.Plan(zone, own && moving.All(here.Contains), own && here.All(moving.Contains))", spot);
        Assert.Contains("spot = _views.ViewWindows.Where(w => w != this).Select(w => w.SpotIn(moving, p, own: false)).OfType<PaneSpot>().ToList() is [var one] ? one : null;",
            Body(pane, "bool PaneSpotAt("));
        var move = Body(pane, "void MoveToPane(");
        Assert.Contains("PaneDrop.Move(ws.Layout, ws.FocusedPane, _active, ws.PaneShown, ws.Tabs.Where(t => !t.IsEmail).ToList(),", move);
        Assert.Contains("Resume();", move);
    }

    [Fact]
    public void Wiring_TheOverlayTakesNoInput_AndTouchesOnlyItsOwnWindow()
    {
        var pane = Read("ViewWindow.PaneDrag.cs");
        var at = pane.IndexOf("sealed class PaneDropOverlay", StringComparison.Ordinal);
        Assert.True(at > 0);
        // The drag part asks no Win32 about any window: cursor points and its own layout only.
        Assert.DoesNotMatch(@"Native\.(?!POINT\b)", pane[..at]);
        var overlay = pane[at..];
        Assert.Contains("Native.WS_EX_NOACTIVATE", overlay);
        Assert.Contains("Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT", overlay);
        Assert.Contains("IsHitTestVisible = false;", overlay);
        Assert.Contains("ShowActivated = false;", overlay);
        var calls = Regex.Matches(overlay, @"Native\.(\w+)\(([^,)]*)");
        Assert.Equal(3, calls.Count);
        Assert.All(calls, m => Assert.Equal("_hwnd", m.Groups[2].Value));
    }
}
