using System.Windows;

namespace FocusApp;

/// Decision 19: an app tab popped out of the content area into its own window that stays in the view. It keeps
/// its tab (badged), and stays owned by this window: Windows then hides it with this window's minimise and
/// shows it again on restore, and the crash records, Quit and the grey and red ✕ treat it like any held
/// window. The cost of owning it: it always stays above this view window (owned windows sit above their owner),
/// as every held window already does. Laid out once when it pops out, then never again: the user moves it.
public partial class ViewWindow
{
    static bool IsPopped(TabBase? t) => t is WindowTab { PoppedOut: true };

    // Reselect is putting the tab lists' selection back on _active: no tab is shown again for it.
    bool _reselecting;

    /// Tab menu → Pop out. The window gets its title bar and frame back, goes where it was last popped out (or
    /// just off the content area) and comes to the front.
    void PopOut(WindowTab t)
    {
        if (_ws is not { } ws || !ws.Tabs.Contains(t) || t.PoppedOut || !Native.IsWindow(t.Hwnd)
            || PopOutRule.Refusal(appWindow: true, t.IsEmail, t.GivenBack, t.Saved.ViaHelper) != null) return;
        t.PoppedOut = true;
        t.PopHidden = false;
        TakeOut(t, front: true);
        Store.Log($"pop out 0x{t.Hwnd.ToInt64():X} [{t.Process}] in \"{ws.Name}\"");
        _views.Save();
    }

    /// A popped-out tab leaves the content area: if it was the shown tab, or nothing is shown (its greyed
    /// placeholder was, before a restart found its window), a neighbour takes the content area, never another
    /// popped-out tab. Its window goes to its place and shows.
    void TakeOut(WindowTab t, bool front)
    {
        if (_ws is not { } ws) return;
        var content = ContentRect();
        if (_active == t || _active == null) LeaveContent(ws, t);
        else { RemovePaneEdges(t.Hwnd); FillPane(ws, ShownRules.OtherPaneOf(ws, t), ws.Tabs.IndexOf(t), t); } // another pane's
        PlacePopped(t, content);
        ShowPopped(t, front);
        UpdateEmpty();
    }

    /// t no longer takes the content area: a neighbour does (never another popped-out tab), or nothing.
    void LeaveContent(Workspace ws, WindowTab t)
    {
        _edges.RemoveFor(t.Hwnd);
        var idx = ws.Tabs.IndexOf(t);
        if (_active == t) { _active = null; ws.ActiveTab = null; }
        ListFor(t).Select(null);
        SyncEmailSelection();
        Select(Neighbor(ws, idx, t), remember: false, "the shown tab popped out");
    }

    /// Tab menu → Pop back in: remembered where it was, then shown in the content area as the active tab.
    void PopIn(WindowTab t)
    {
        if (_ws is not { } ws || !ws.Tabs.Contains(t) || !t.PoppedOut) return;
        t.RememberPop();
        t.PoppedOut = false;
        t.PopHidden = false;
        ShownRules.Back(ws, t, t.PaneId); // the pane it popped out of, else the first
        Store.Log($"pop back in 0x{t.Hwnd.ToInt64():X} [{t.Process}] in \"{ws.Name}\"");
        Select(t, cause: "popped back in"); // Activate lays it out (and crops it, if the view hides title bars)
        _views.Save();
    }

    void HidePopped(WindowTab t) => HideWindow(t);

    /// Tuck a popped-out window away while keeping it owned by this view (in-memory for this session).
    void HidePoppedPopup(WindowTab t)
    {
        if (_ws == null || !_ws.Tabs.Contains(t) || !t.PoppedOut || t.GivenBack) return;
        t.RememberPop();
        t.PopHidden = true;
        HidePopped(t);
        Store.Log($"hide popup 0x{t.Hwnd.ToInt64():X} [{t.Process}] in \"{_ws.Name}\"");
    }

    static bool IsPopupVisible(WindowTab t) =>
        !t.PopHidden && t.PopShown && Native.IsWindow(t.Hwnd) && Native.IsWindowVisible(t.Hwnd) && !Native.IsIconic(t.Hwnd);

    /// Restore a tucked-away (or backgrounded) popped-out window where the user left it and bring it to front.
    void ExposePoppedPopup(WindowTab t)
    {
        if (_ws == null || !_ws.Tabs.Contains(t) || !t.PoppedOut || t.GivenBack || !Native.IsWindow(t.Hwnd)) return;
        var place = t.PopHidden || !t.PopShown;
        t.PopHidden = false;
        if (!_noKeyboard && TabHistory.ShouldRecordCause(_selectCause)) _views.RecordTabVisit(_ws, t);
        if (!((IViewHost)this).IsShown) return;
        ShowPopped(t, front: true, place: place);
        Store.Log($"show popup 0x{t.Hwnd.ToInt64():X} [{t.Process}] in \"{_ws.Name}\"");
    }

    /// 1-click hide/expose toggle for a floating popup: if visible, hide it; if hidden or minimized, expose it
    /// right where the user left it.
    void TogglePoppedVisible(WindowTab t)
    {
        if (!t.PoppedOut) return;
        if (IsPopupVisible(t)) HidePoppedPopup(t);
        else ExposePoppedPopup(t);
    }

    /// Put a popped-out window at its remembered place (kept on a monitor that is still there), else just off the
    /// content area: no crop or frame change, restored from maximised or minimised first, shown, not activated.
    void PlacePopped(WindowTab t, (int X, int Y, int W, int H) content, bool activate = true)
    {
        if (t.GivenBack || !Native.IsWindow(t.Hwnd)) return;
        Guarded($"[{t.Process}] pop out", () =>
        {
            t.OverflowCut = null; // review-283 N4
            t.Saved.ClearCrop(); // its own title bar, frame and shadow (Decision 12's crop and PlaceFrameless's frame off)
            var (x, y, cx, cy) = Fit(t, content);
            var target = new Native.RECT { Left = x, Top = y, Right = x + cx, Bottom = y + cy };
            if (Native.IsZoomed(t.Hwnd) || Native.IsIconic(t.Hwnd)) WindowOps.RestoreToRect(t.Saved, target, activate);
            WindowOps.Place(t.Saved, x, y, cx, cy, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            t.PopRect = new PixelRect(x, y, cx, cy);
            t.PopShown = true;
        });
    }

    /// Where t goes: its remembered place kept inside the nearest monitor's work area, so its title bar can be
    /// reached even if that monitor is gone, else just off the content area (PopOutRule.Place).
    static (int X, int Y, int W, int H) Fit(WindowTab t, (int X, int Y, int W, int H) content)
    {
        (int X, int Y, int W, int H)? was = t.PopRect is { } p ? (p.X, p.Y, p.Width, p.Height) : null;
        (int X, int Y, int W, int H)? work = null;
        if (was is { } w)
        {
            var r = new Native.RECT { Left = w.X, Top = w.Y, Right = w.X + w.W, Bottom = w.Y + w.H };
            var a = Native.MonitorInfo(Native.MonitorFromRect(ref r, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
            if (a.Width > 0 && a.Height > 0) work = (a.Left, a.Top, a.Width, a.Height);
        }
        var b = t.Saved.Borders();
        return PopOutRule.Place(was, work, content, (b.Left, b.Top, b.Right, b.Bottom), WorkAreas());
    }

    /// Every monitor's work area (screen pixels).
    static List<(int X, int Y, int W, int H)> WorkAreas()
    {
        var all = new List<(int X, int Y, int W, int H)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (mon, _, _, _) =>
        {
            var w = Native.MonitorInfo(mon).rcWork;
            if (w.Width > 0 && w.Height > 0) all.Add((w.Left, w.Top, w.Width, w.Height));
            return true;
        }, IntPtr.Zero);
        return all;
    }

    delegate bool MonitorEnumProc(IntPtr mon, IntPtr hdc, IntPtr rect, IntPtr data);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    /// Popped out again (PopOutAgain) while this window doesn't show its view, or is minimised: if it was the
    /// shown tab, a neighbour takes the content area now, so a restore never fits the popped-out window into it.
    /// Its window isn't shown.
    void IViewHost.PoppedHidden(Workspace ws, WindowTab tab)
    {
        if (ws.ActiveTab == tab) ws.ActiveTab = null;
        if (ws == _ws && _active != tab) FillPane(ws, ShownRules.OtherPaneOf(ws, tab), ws.Tabs.IndexOf(tab), tab); // another pane's
        if (ws != _ws || _active != tab) return;
        LeaveContent(ws, tab);
        UpdateEmpty();
    }

    /// The content area in screen pixels; this window's monitor's work area while it isn't laid out (hidden,
    /// minimised, before the first show).
    (int X, int Y, int W, int H) ContentRect()
    {
        if (IsLoaded && IsVisible && WindowState != WindowState.Minimized && !Native.IsIconic(_hwnd) && Host.ActualWidth > 0)
        {
            var tl = Host.PointToScreen(new Point(0, 0));
            var br = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
            return ((int)tl.X, (int)tl.Y, (int)(br.X - tl.X), (int)(br.Y - tl.Y));
        }
        var work = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
        return (work.Left, work.Top, work.Width, work.Height);
    }

    /// Show a popped-out window where it is (it was hidden with the view); front: restore it if the app
    /// minimised it, and bring it to the front (a click on its tab: Focus has the foreground then).
    /// place: back where it was even though it's shown (Show all windows showed it at its original place).
    void ShowPopped(WindowTab t, bool front, bool place = false)
    {
        if (t.GivenBack || !Native.IsWindow(t.Hwnd)) return;
        if (t.PopRect == null)
        {
            PlacePopped(t, ContentRect(), activate: front);
            Efficiency.InUse(t.Saved.Pid, "popped out in its view");
            if (!front) return;
            if (Native.IsIconic(t.Hwnd)) WindowOps.Restore(t.Saved);
            Native.SetForegroundWindow(t.Hwnd);
            return;
        }
        t.PopShown = true;
        Efficiency.InUse(t.Saved.Pid, "popped out in its view");
        // Visible but with a posted hide still to land (HungRule.NeedsShow, review-290 M1): shown again too, posted after it.
        if (place || HungRule.NeedsShow(Native.IsWindowVisible(t.Hwnd), WindowOps.HidePending(t.Saved)))
        {
            // Back where it was (Show all windows may have shown it at its original place while it was hidden),
            // kept on a monitor that is still there. A maximised or minimised one just shows, so it stays that way,
            // unless it was maximised on a monitor that went away while it was hidden: restored, then placed (sweep3 finding 3).
            // It stays un-maximised there: Windows has no maximise that leaves the keyboard alone (SW_MAXIMIZE
            // activates), and the view in front must keep it. Needs a device check.
            var zoomedGone = Native.IsZoomed(t.Hwnd) && Native.MonitorFromWindow(t.Hwnd, Native.MONITOR_DEFAULTTONULL) == IntPtr.Zero;
            if (t.PopRect != null && (!Native.IsZoomed(t.Hwnd) || zoomedGone) && !Native.IsIconic(t.Hwnd))
                Guarded($"[{t.Process}] pop-out show", () =>
                {
                    var (x, y, cx, cy) = Fit(t, ContentRect());
                    var target = new Native.RECT { Left = x, Top = y, Right = x + cx, Bottom = y + cy };
                    if (zoomedGone) WindowOps.RestoreToRect(t.Saved, target, activate: false);
                    WindowOps.Place(t.Saved, x, y, cx, cy, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                });
            else WindowOps.ShowPosted(t.Saved);
        }
        if (!front) return;
        if (Native.IsIconic(t.Hwnd)) WindowOps.Restore(t.Saved);
        Native.SetForegroundWindow(t.Hwnd);
    }

    /// The view is on screen here: its popped-out windows show with it. One the user minimised with its own
    /// button comes back too, without the keyboard: it has no taskbar button and no Alt+Tab entry (owned by the
    /// view window), so this is the only way back besides its tab (sweep3 finding 2).
    void ShowPoppedWindows(bool place = false)
    {
        if (_ws == null || !((IViewHost)this).IsShown || _views.ShowingAll) return;
        foreach (var t in _ws.Tabs.OfType<WindowTab>().Where(t => t.PoppedOut && !t.PopHidden).ToList())
        {
            ShowPopped(t, front: false, place: place);
            if (!t.GivenBack && Native.IsWindow(t.Hwnd) && Native.IsIconic(t.Hwnd)) WindowOps.Restore(t.Saved, activate: false);
        }
    }

    /// Show all windows ended with the view on screen here (ViewManager.EndShowAll): its popped-out windows
    /// that Show all showed at their original place (hidden before, so not PopShown) go back where they were
    /// and count as shown again. ShowPoppedWindows skipped them while Show all lasted.
    public void ShowPoppedAfterShowAll()
    {
        if (_ws == null || !((IViewHost)this).IsShown) return;
        foreach (var t in _ws.Tabs.OfType<WindowTab>().Where(t => PopOutRule.ShouldShowPopped(t.PoppedOut, t.PopShown, t.PopHidden)).ToList())
            ShowPopped(t, front: false, place: true);
    }

    /// A popped-out tab was clicked: it never takes the content area, so the tab lists' selection goes back to
    /// the tab that does (or to none).
    void Reselect()
    {
        _reselecting = true;
        try
        {
            foreach (var list in Bars)
                list.Select(_active != null && !_active.IsEmail && list == ListFor(_active) ? _active : null);
            SyncEmailSelection();
        }
        finally { _reselecting = false; }
    }

    /// A restart or Resume found this popped-out tab's window again (ViewManager.Adopt, JoinAt): back where it
    /// was last. It may have joined as the shown tab (JoinAt): a neighbour takes the content area.
    void IViewHost.ShowPopped(WindowTab tab, bool front)
    {
        if (_ws == null || !_ws.Tabs.Contains(tab) || !tab.PoppedOut) return;
        tab.PopHidden = false;
        TakeOut(tab, front);
    }
}
