using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace FocusApp;

/// Dragging tabs between panes (fractal PR 5). With Split panes on, a tab (or the selection) dragged from a pane strip
/// lands on another pane's strip, in front of the marked tab, or on a pane's body: the middle moves it there, an edge
/// splits the pane there with it (PaneDrop). The drag stays with TabListBase; this window only answers where the cursor
/// is, from its own layout, and a click-through overlay lights the target. A pane of another view window takes the
/// tabs through ViewManager.MoveTabs, so MoveChecked runs. With the setting off nothing here runs: the areas drag as today.
partial class ViewWindow
{
    /// Where the last DragOver would drop on a pane: the window and pane, the tab they land in front of on its strip
    /// (null: the end, or the body), and for the body the split the drop makes and the part the overlay lights.
    sealed record PaneSpot(ViewWindow Win, Guid Pane, TabBase? Before, SplitDir? Split, bool SplitBefore, PxRect? Lit);

    PaneSpot? _paneSpot;
    PaneDropOverlay? _dropOverlay;

    /// The cursor is at p: true when a pane here, or of another view window, takes the drop there (marked).
    bool PaneSpotAt(IReadOnlyList<TabBase> tabs, Native.POINT p)
    {
        if (!Settings.Current.SplitPanes || _ws is not { } ws) { HidePaneDrop(close: false); return false; }
        var moving = tabs.Where(t => !t.IsEmail && ws.Tabs.Contains(t)).ToList();
        var spot = moving.Count == 0 ? null : SpotIn(moving, p, own: true);
        // Another view window only where this one isn't, and only when just one is there (their z-order isn't read).
        if (spot == null && moving.Count > 0 && !Covers(p))
            spot = _views.ViewWindows.Where(w => w != this).Select(w => w.SpotIn(moving, p, own: false)).OfType<PaneSpot>().ToList() is [var one] ? one : null;
        foreach (var w in _views.ViewWindows) w.HideStripMarks();
        if (spot is { Lit: null }) spot.Win.SpotIn(moving, p, own: spot.Win == this); // the strip's mark again
        _paneSpot = spot;
        if (spot?.Lit is { } lit) (_dropOverlay ??= new PaneDropOverlay()).ShowAt(lit);
        else _dropOverlay?.Hide();
        if (spot == null) return false;
        foreach (var bar in Bars) bar.HideMark();
        LightZone(null);
        _dropSpot = null;
        return true;
    }

    /// p is inside this window.
    bool Covers(Native.POINT p) => IsVisible && new Rect(PointToScreen(new Point()), PointToScreen(new Point(ActualWidth, ActualHeight)))
        .Contains(new Point(p.X, p.Y));

    /// Where moving would land at p in this window's split view: a pane strip, else a pane body (PaneDrop.Zone and Plan).
    /// own: the tabs are this view's. Another view's pane takes them in its middle only (a refused move splits nothing).
    PaneSpot? SpotIn(IReadOnlyList<TabBase> moving, Native.POINT p, bool own)
    {
        if (_ws is not { } ws || _strips.Count == 0 || !IsVisible || WindowState == WindowState.Minimized
            || ShownLayout() is not Split layout) return null;
        foreach (var (id, s) in _strips)
            if (s.Bar.MarkAt(p, moving, out var before)) return new(this, id, before, null, false, null);
        var tl = Host.PointToScreen(new Point());
        var br = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
        if (PaneBodies(tl, br) is not { } bodies || PaneDrop.PaneAt(bodies, p.X, p.Y) is not { } pane) return null;
        var (right, down, _) = own && _strips.TryGetValue(pane, out var strip)
            ? PaneRules.Menu(layout, pane, strip.Frame.ActualWidth, strip.Frame.ActualHeight) : (false, false, false);
        var zone = PaneDrop.Zone(bodies[pane], p.X, p.Y, right, down) ?? DropZone.Middle;
        var here = ws.Tabs.Where(t => ShownRules.PaneOf(layout, t.PaneId) == pane).ToList();
        if (PaneDrop.Plan(zone, own && moving.All(here.Contains), own && here.All(moving.Contains)) is not { } plan) return null;
        return new(this, pane, null, plan.Split, plan.Before, PaneDrop.Lit(bodies[pane], plan.Split == null ? DropZone.Middle : zone));
    }

    void HideStripMarks()
    {
        foreach (var s in _strips.Values) s.Bar.HideMark();
    }

    void HidePaneDrop(bool close)
    {
        foreach (var w in _views.ViewWindows) w.HideStripMarks();
        if (close) { _dropOverlay?.Close(); _dropOverlay = null; }
        else _dropOverlay?.Hide();
    }

    /// Let go where the last DragOver marked a pane: false when it marked none. Another view's pane is focused, then
    /// takes the tabs as Move to view does (ViewManager.MoveTabs, so MoveChecked). Here: split first if the spot says
    /// so, then the tabs move into the pane.
    bool DropOnPane(IReadOnlyList<TabBase> tabs)
    {
        if (_paneSpot is not { } spot || _ws is not { } ws) return false;
        _paneSpot = null;
        var moving = tabs.Where(t => !t.IsEmail && ws.Tabs.Contains(t)).ToList();
        if (moving.Count == 0) return true;
        if (spot.Win != this)
        {
            if (spot.Win._ws is not { } to || to == ws) return true;
            var from = moving.Select(t => ShownRules.PaneOf(ws.Layout, t.PaneId)).ToHashSet();
            var allowed = false;
            // Only a move MoveChecked allowed focuses the target pane and closes the panes it emptied here.
            LeaveMany(ws, moving, () => _views.MoveTabs(moving, ws, to, () => { allowed = true; spot.Win.FocusPane(spot.Pane); }));
            if (allowed) CloseEmptiedPanes(ws, from);
            return true;
        }
        var pane = spot.Pane;
        if (spot.Split is { } dir)
        {
            var (tree, fresh) = SplitTree.SplitPane(ws.Layout, ShownRules.PaneOf(ws.Layout, pane), dir, spot.SplitBefore);
            if (fresh == Guid.Empty) return true;
            ws.Layout = tree;
            pane = fresh;
        }
        MoveToPane(ws, moving, pane, spot.Before);
        return true;
    }

    /// Panes of ws in from that the tabs' move to another view left empty close, as a drag inside the view closes them
    /// (PaneDrop.Emptied, then PaneRules.Close with no tabs to move). Only the tree and the shown tabs change: no window
    /// or app is closed. Nothing when ws left this window (it auto-closed) or isn't split here.
    void CloseEmptiedPanes(Workspace ws, IEnumerable<Guid> from)
    {
        if (_ws != ws || ShownLayout() is not Split) return;
        var active = _active;
        // Email items don't hold a pane open (sweep2 3): they show in the email panel, not in a pane.
        var gone = PaneDrop.Emptied(ws.Layout, from, ws.Tabs.Where(t => !t.IsEmail).Select(t => t.PaneId)).ToList();
        foreach (var pane in gone)
            if (PaneRules.Close(ws.Layout, ws.FocusedPane, active, ws.PaneShown, pane, [], (_, _) => { }) is { } done)
                (ws.Layout, ws.FocusedPane, active) = (done.Layout, done.Focused, done.Active);
        if (gone.Count == 0) return;
        Store.Log($"{gone.Count} emptied pane(s) closed in \"{ws.Name}\"");
        _views.Save();
        BuildPanes();
        if (active != null && active != _active) Select(active, remember: false, "pane emptied");
        Resume();
    }

    /// The tabs move into pane (in front of before, else where they are in the view's order) and it is focused
    /// (PaneDrop.Move); a pane left empty closes. Drops and the tab menu's Move to pane come here.
    void MoveToPane(Workspace ws, IReadOnlyList<TabBase> moving, Guid pane, TabBase? before = null)
    {
        if (_ws != ws || moving.Count == 0) return;
        if (before != null)
            foreach (var t in moving)
                if (ws.Tabs.IndexOf(t) is var from and >= 0 && ws.Tabs.IndexOf(before) is var at and >= 0 && from != at)
                    ws.Tabs.Move(from, from < at ? at - 1 : at);
        // Never an email: it neither keeps a pane open nor becomes a pane's shown tab (sweep2 3).
        var (tree, focused, show) = PaneDrop.Move(ws.Layout, ws.FocusedPane, _active, ws.PaneShown, ws.Tabs.Where(t => !t.IsEmail).ToList(),
            t => t.PaneId, moving, pane, (t, p) => t.PaneId = p);
        Store.Log($"{moving.Count} tab(s) moved to a pane in \"{ws.Name}\"");
        ws.Layout = tree;
        ws.FocusedPane = focused;
        _views.Save();
        BuildPanes();
        if (show != null && show != _active) Select(show, cause: "moved to a pane");
        Resume(); // hides what no pane shows now, and lays out the rest
    }

    /// The tab menu's Move to pane ▸ Pane 1, Pane 2…, in a split view (in place of Move to ▸ an area). False: one pane.
    bool PaneMoveItems(ContextMenu menu, Workspace ws, IReadOnlyList<TabBase> tabs)
    {
        if (_strips.Count == 0 || ShownLayout() is not Split layout) return false;
        var move = new MenuItem { Header = "Move to pane" };
        var n = 0;
        foreach (var id in SplitTree.Panes(layout).Select(p => p.Id))
        {
            var all = tabs.All(t => ShownRules.PaneOf(layout, t.PaneId) == id);
            move.Items.Add(MenuRow($"Pane {++n}{(all ? " (here)" : "")}", !all,
                () => Dispatcher.BeginInvoke(() => MoveToPane(ws, tabs.Where(t => !t.IsEmail && ws.Tabs.Contains(t)).ToList(), id))));
        }
        menu.Items.Add(move);
        return true;
    }
}

/// The lit target of a pane drop: a see-through accent box over the pane body (or the half an edge drop splits off).
/// Click-through (layered and WS_EX_TRANSPARENT), never activated, never in the taskbar: it takes no input, and the
/// drag is hit-tested by cursor position (review M6), as the drag ghost and DropStrip are.
sealed class PaneDropOverlay : Window
{
    IntPtr _hwnd;

    public PaneDropOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Theme.Track(this);
        var fill = new Border { CornerRadius = new CornerRadius(8), Opacity = 0.18 };
        fill.SetResourceReference(Border.BackgroundProperty, "Accent");
        var edge = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2) };
        edge.SetResourceReference(Border.BorderBrushProperty, "Accent");
        Content = new Grid { Children = { fill, edge } };
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE
                | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT));
        };
    }

    /// Over r, in screen pixels. Its own window only: it never moves or asks about any other.
    public void ShowAt(PxRect r)
    {
        if (_hwnd == IntPtr.Zero) new WindowInteropHelper(this).EnsureHandle();
        Native.SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        if (!IsVisible) Show();
    }
}
