using System.Windows;

namespace FocusApp;

/// The shown app window's resize edges are covered (EdgeBlockers), so it can't be resized from inside
/// Focus. Laid out with the app window (PositionActiveWindow). Whenever that window isn't on show here
/// they're destroyed (EdgeBlockers.Remove): another tab shown, or the tab closed, given back or dragged out
/// (the _active setter), its view put away or this window minimised or hidden, every window shown (Show all
/// windows), or the window hidden by Focus (HideWindow).
partial class ViewWindow
{
    readonly EdgeBlockers _edges = new();
    TabBase? _shownTab;

    /// The tab on show. A change removes the old app window's edge blockers; PositionActiveWindow places
    /// the new one's.
    TabBase? _active
    {
        get => _shownTab;
        set
        {
            // Whatever is logged, and even from none to none (a switch between empty views): an older look is off.
            if (value == null || !ReferenceEquals(value, _shownTab)) _tabChecks++;
            if (!ReferenceEquals(value, _shownTab)) { _edges.Remove(); _lookOnce.Reset(); }
            _shownTab = value;
        }
    }

    void InitEdges()
    {
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) { _edges.Remove(); RemovePaneEdges(); } };
        IsVisibleChanged += (_, _) => { if (!IsVisible) { _edges.Remove(); RemovePaneEdges(); } };
        _views.ShowingAllChanged += RemoveEdgesForShowAll;
        _views.ForegroundChanged += RetryEdges;
        _edges.HeldPids = HeldPids;
        // A fresh probe to read again (ms > 0), a blocker that found its app moved, or blockers that had no safe place
        // before the foreground changed (EdgeBlockers.AskRelayout).
        _edges.AskRelayout = (app, ms) => _ = Dispatcher.InvokeAsync(async () =>
        {
            if (ms > 0) await Task.Delay(ms);
            // Still the window on show here, and not while every window is out on the desktop: a delayed probe-settle
            // only re-places the edge blockers so the app window never jumps 250 ms later; an immediate relayout
            // (moved app, waiting blockers) lays out the focused pane. Otherwise they go.
            if (_active is WindowTab w && w.Hwnd == app && !w.Released && !_views.ShowingAll
                && Native.IsWindowVisible(app) && !Native.IsIconic(app))
            {
                if (ms > 0) ReplaceEdgesOnly(w);
                else PositionActiveWindow(focusedOnly: true);
            }
            else
            {
                _edgeFlags.Remove(app);
                _edges.RemoveFor(app);
            }
        });
        Closed += (_, _) =>
        {
            _views.ShowingAllChanged -= RemoveEdgesForShowAll;
            _views.ForegroundChanged -= RetryEdges;
            _edges.AskRelayout = null;
            _edges.Dispose();
        };
    }

    void RetryEdges(IntPtr fg) { _edges.RetryWaiting(); foreach (var e in _paneEdges.Values) e.RetryWaiting(); }

    readonly LookOnce _lookOnce = new();

    /// A held app's name couldn't be read (ZGo.Unsure): one layout shortly. No other until the
    /// foreground changes or another tab is shown (LookOnce). Just the overlays if the app is maximised: a layout
    /// restores it, which can activate it. It can still be maximised between this check and the layout.
    void LookAgainOnce()
    {
        if (_lookOnce.Ask()) _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(500);
            if (_edges.AskRelayout is not { } layout) return; // closed
            if (_active is WindowTab { Released: false } w && HandsOff.Look(w.Hwnd, w.Saved.Pid) == ZSeen.Fine
                && !Native.IsHungAppWindow(w.Hwnd) && !Native.IsZoomed(w.Hwnd)) layout(w.Hwnd, 0);
            else RaiseSide(IntPtr.Zero); // just the overlays: no app to lay out, or not now
        });
    }

    /// Every app window this window's views hold, on show or not and popped out or not, with the pid it was held
    /// with. Built once for each window list, from saved state only: no window is asked anything.
    Dictionary<IntPtr, uint> HeldPids()
    {
        var pids = new Dictionary<IntPtr, uint>();
        foreach (var t in _views.Views.Where(v => _views.HostWindowOf(v) == this).SelectMany(v => v.Tabs).OfType<WindowTab>())
            if (!t.Released) pids[t.Hwnd] = t.Saved.Pid;
        return pids;
    }

    void RemoveEdgesForShowAll() { if (_views.ShowingAll) { _edges.Remove(); RemovePaneEdges(); } }

    // Remembered cropped/regionOnly flags from the last PlaceEdges call per window, so a delayed probe-settle
    // relayout can re-place only the edge blockers without triggering a full PositionActiveWindow().
    readonly Dictionary<IntPtr, (bool Cropped, bool RegionOnly)> _edgeFlags = [];

    /// Re-place only win's edge blockers using its current content/pane rect (delayed probe-settle).
    void ReplaceEdgesOnly(WindowTab win)
    {
        if (!IsLoaded || !IsVisible || WindowState == WindowState.Minimized || Native.IsIconic(_hwnd)) return;
        if (Host.ActualWidth < 1 || Host.ActualHeight < 1 || PresentationSource.FromVisual(Host) == null) return;
        var tl = Host.PointToScreen(new Point(0, 0));
        var br = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
        var bodies = PaneBodies(tl, br);
        if (bodies != null && _ws != null)
        {
            var pane = ShownRules.PaneOf(ShownLayout(), win == _active ? _ws.FocusedPane : win.PaneId);
            if (!bodies.TryGetValue(pane, out var body)) return;
            tl = Corner(body.Left, body.Top);
            br = Corner(body.Right, body.Bottom);
        }
        var (cropped, regionOnly) = _edgeFlags.GetValueOrDefault(win.Hwnd);
        PlaceEdges(win, tl, br, cropped, regionOnly);
    }

    /// Cover win's edges round the content area (tl, br: its corners on screen). cropped: its title bar is
    /// cut away (PlaceCropped), or it has none to cut (CropRules.TopEdgeCovered), so its top edge is covered too.
    void PlaceEdges(WindowTab win, Point tl, Point br, bool cropped, bool regionOnly = false)
    {
        // An admin window (held through the admin helper): Focus may not own it or send it WM_NCHITTEST.
        if (win.Saved.ViaHelper) { _edgeFlags.Remove(win.Hwnd); _edges.RemoveFor(win.Hwnd); RemovePaneEdges(win.Hwnd); return; }
        _edgeFlags[win.Hwnd] = (cropped, regionOnly);
        // The focused pane's blockers, or the window's own in another pane (review M1).
        if (!EdgesFor(win).Place(win.Hwnd, win.Saved.Pid, _hwnd,
            new Native.RECT { Left = (int)tl.X, Top = (int)tl.Y, Right = (int)br.X, Bottom = (int)br.Y },
            Native.GetDpiForWindow(_hwnd), cropped, win.Saved.FrameOff, regionOnly)) LookAgainOnce();
    }
}
