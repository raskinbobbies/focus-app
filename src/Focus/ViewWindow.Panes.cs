using System.Windows;
using System.Windows.Media;

namespace FocusApp;

/// One window per pane (fractal PR 3b). With Split panes off, or one pane, nothing here runs (PositionActive keeps
/// today's placement). With more, each pane's shown window goes into its body, clipped, with its own edge blockers.
partial class ViewWindow
{
    /// Edge blockers of the windows shown in panes other than the focused one, by window (the focused pane's are _edges).
    readonly Dictionary<IntPtr, EdgeBlockers> _paneEdges = new();
    /// The body each of those windows was last placed in by PlaceOtherPanes; a window placed as the focused one
    /// loses its entry, so it is placed again once another pane takes the focus.
    readonly Dictionary<IntPtr, PxRect> _otherBodies = new();

    /// Split panes was turned on or off on the settings page: every view window shows its panes again.
    public static event Action? SplitPanesToggled;
    public static void SplitPanesChanged() => SplitPanesToggled?.Invoke();

    void InitPanes()
    {
        var on = Settings.Current.SplitPanes;
        // Turned on, the focused pane is the one the shown tab is in, so the tab stays where it is (review-250 Low 2),
        // also during Show all windows (review-250b Low 2). Never while every window is out on the desktop: the strips
        // follow when it ends (InitPaneStrips), and only a window whose view is split resumes: Resume hides what no pane
        // shows, then lays out what they do (review-250 Low 1, PaneRules.OnToggle).
        void Toggled()
        {
            if (Settings.Current.SplitPanes == on) return;
            on = Settings.Current.SplitPanes;
            if (on && _ws is { Layout: Split } split && _active != null) split.FocusedPane = ShownRules.PaneOf(split.Layout, _active.PaneId);
            var (build, resume) = PaneRules.OnToggle(_ws is { Layout: Split }, _views.ShowingAll);
            if (build) BuildPanes();
            if (resume) Resume();
        }
        // A late settings read may change it too (Low 3); it comes from another thread.
        void Merged() => Dispatcher.BeginInvoke(Toggled);
        SplitPanesToggled += Toggled;
        Settings.ReadLateMerged += Merged;
        Closed += (_, _) => { SplitPanesToggled -= Toggled; Settings.ReadLateMerged -= Merged; RemovePaneEdges(); };
    }

    /// The tree this window's view is shown with (ShownRules.LayoutOf); one pane with no view.
    SplitNode ShownLayout() => _ws != null ? ShownRules.LayoutOf(_ws) : new Pane(Guid.Empty);

    /// Each pane's body on screen, from the content area's corners; null with one pane (today's placement).
    IReadOnlyDictionary<Guid, PxRect>? PaneBodies(Point tl, Point br) => ShownLayout() is Pane ? null
        : PanePlacement.Bodies(ShownLayout(), tl.X, tl.Y, br.X, br.Y, VisualTreeHelper.GetDpi(this).DpiScaleX, StripPx(), PaneFloors());

    /// The app windows shown here, one per pane, the focused pane's (_active) last. One pane: just _active.
    IEnumerable<WindowTab> ShownWindowsHere() =>
        ShownRules.ShownFocusedLast(ShownLayout(), _ws?.FocusedPane ?? Guid.Empty, _active, _ws?.PaneShown ?? NoPanes)
            .OfType<WindowTab>().Where(t => !t.Released).ToList();

    static readonly Dictionary<Guid, TabBase> NoPanes = new();

    /// The window cleared is shown in a pane here (ViewManager.RecropWhenCleared). One pane: it is _active's.
    internal bool ShowsWindow(long hwnd) => ShownWindowsHere().Any(t => t.Hwnd.ToInt64() == hwnd);

    /// Every unfocused pane's shown window into its body, clipped, with its own edge blockers; stale blockers go.
    /// focusedOnly: the layout is about the focused pane's window only; a pane whose window and body are as they were
    /// when last placed is left alone (PanePlacement.KeepOther).
    void PlaceOtherPanes(IReadOnlyDictionary<Guid, PxRect> bodies, bool focusedOnly)
    {
        var placed = new HashSet<IntPtr>();
        if (_ws is { } ws)
        {
            var layout = ShownLayout();
            var focus = ShownRules.PaneOf(layout, ws.FocusedPane);
            foreach (var p in SplitTree.Panes(layout))
                if (p.Id != focus && ws.PaneShown.GetValueOrDefault(p.Id) is WindowTab { Released: false, PoppedOut: false } w
                    && bodies.TryGetValue(p.Id, out var body))
                {
                    placed.Add(w.Hwnd);
                    if (PanePlacement.KeepOther(focusedOnly, _otherBodies.TryGetValue(w.Hwnd, out var last) ? last : null, body,
                            _paneEdges.ContainsKey(w.Hwnd))) continue;
                    PlaceShown(w, Corner(body.Left, body.Top), Corner(body.Right, body.Bottom), body, activate: false);
                    _otherBodies[w.Hwnd] = body;
                }
        }
        foreach (var h in _paneEdges.Keys.Where(h => !placed.Contains(h)).ToList()) RemovePaneEdges(h);
    }

    static Point Corner(int x, int y) => new(x, y);

    /// The edge blockers for win: the focused pane's (_edges), or its own for a window in another pane.
    EdgeBlockers EdgesFor(WindowTab win)
    {
        if (win == _active) return _edges;
        if (_paneEdges.TryGetValue(win.Hwnd, out var e)) return e;
        e = new EdgeBlockers { HeldPids = HeldPids };
        e.AskRelayout = (app, ms) => _ = Dispatcher.InvokeAsync(async () =>
        {
            if (ms > 0) await Task.Delay(ms);
            if (ShownWindowsHere().FirstOrDefault(t => t.Hwnd == app) is { } w && !_views.ShowingAll
                && Native.IsWindowVisible(app) && !Native.IsIconic(app))
            {
                if (ms > 0) ReplaceEdgesOnly(w);
                else PositionActiveWindow();
            }
            else RemovePaneEdges(app);
        });
        return _paneEdges[win.Hwnd] = e;
    }

    /// The blockers of one window in another pane go (every window's with none given).
    void RemovePaneEdges(IntPtr? hwnd = null)
    {
        foreach (var h in _paneEdges.Keys.Where(h => hwnd == null || h == hwnd).ToList())
        {
            _paneEdges[h].AskRelayout = null;
            _paneEdges[h].Dispose();
            _paneEdges.Remove(h);
            _edgeFlags.Remove(h);
            _paneLogged.Remove(h); // review-263 Nit 1; a held-back line for it goes too
            _otherBodies.Remove(h);
            _panePending.Remove(h);
            _frameOnLogged.Remove(h); // review-270 N2
            _overflowLogged.Remove(h);
            ForgetWatched(h); // review-287 N5
        }
    }

    /// gone left pane's shown place (an unfocused pane; null: none): a neighbour from that pane shows there, or nothing.
    void FillPane(Workspace ws, Guid? pane, int idx, TabBase gone)
    {
        if (pane is not { } p || ws != _ws) return;
        if (Neighbor(ws, idx, gone) is { } n && n != gone) ws.PaneShown[p] = n;
        else ws.PaneShown.Remove(p);
        SyncPaneStrips(); // its strip and hint follow (review-256 Low 4)
        PositionActiveWindow();
    }
}
