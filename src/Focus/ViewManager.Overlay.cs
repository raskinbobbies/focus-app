using System.Windows;

namespace FocusApp;

/// The view overlay (Decision 16): shown while its setting is on, closed while Focus quits or logs off.
public sealed partial class ViewManager
{
    ViewOverlay? _overlay;

    void StartOverlay()
    {
        ViewOverlay.Toggled += SyncOverlay;
        // The setting and the spot read late (settings.json was locked at start): applied now.
        Settings.ReadLateMerged += () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            SyncOverlay();
            _overlay?.Place();
        });
        SyncOverlay();
    }

    /// Opens or closes the overlay to match the setting.
    void SyncOverlay()
    {
        if (!Settings.Current.ShowViewOverlay || Quitting) { StopOverlay(); return; }
        if (_overlay != null) return;
        var o = _overlay = new ViewOverlay(this);
        o.Closed += (_, _) => { if (_overlay == o) _overlay = null; };
        o.Show();
    }

    void StopOverlay()
    {
        var o = _overlay;
        _overlay = null;
        o?.CloseForGood();
    }

    /// The view overlay's search section (added 2026-11-29, owner): the quick switcher's search, lined up with the
    /// pill. Still only ever one switcher: one opened from the keyboard (Alt+` or Ctrl+Alt+Space) gives way.
    public void OpenPillSearch(SwitcherAnchor anchor)
    {
        if (Quitting) return;
        var over = BehindSwitcher; // not the closing switcher: Esc gives the keyboard back to it
        _switcher?.Dismiss();
        var s = _switcher = QuickSwitcher.AtPill(this, anchor, over);
        WatchSwitcherClose(s);
        s.Show();
    }

    /// The pill's search closes (clicked again, a list of the pill's opening, the pill dragged or closed, the work
    /// area changed) and gives the keyboard back to the window that had it before. Another switcher the user moved
    /// on to stays. Whether a pill search was open.
    public bool ClosePillSearch()
    {
        if (_switcher is not { AtPillSearch: true } s) return false;
        s.DismissBack();
        return true;
    }

    /// The pill's search is open or closing. A click on the pill never takes activation from it (MA_NOACTIVATE), so
    /// a press on its search section finds it still open: no time window is needed for a deactivate-then-click race.
    public bool PillSearchOpen => _switcher is { AtPillSearch: true };

    /// ws's tabs in tab-bar order across its areas: as its view window shows them,
    /// else top, left by group, bottom.
    public List<TabBase> PillTabs(Workspace ws) =>
        HostWindowOf(ws)?.TabOrder(ws)
        ?? PillWheel.ByArea(ws.Tabs, t => (int)t.Area, t => (int)t.Group);

    /// A tab picked on the view overlay (its list, or the wheel over its apps half) or in the quick switcher: what a click on that tab
    /// does in its view, with the view opened first as a click on it in the view list does. A popped-out tab's
    /// window comes to the front; a greyed closed tab shows its pane and is reopened; an admin tab whose helper
    /// stopped is taken back or the helper restart offered (TellHelperStopped), even if the view window didn't get
    /// the foreground to do that itself.
    public void PickTab(Workspace ws, TabBase tab, string cause = "quick switcher")
    {
        if (Quitting || !Views.Contains(ws) || !ws.Tabs.Contains(tab)) return;
        var tabId = tab.TabId;
        var alreadyNavigating = _tabHistory.IsNavigating;
        using (_tabHistory.BeginNavigating())
        {
            if (Open(ws, cause) is not IViewHost host || host.CurrentView != ws) { Store.Log($"tab pick: {ws.Name} didn't open for a tab"); return; }
            var told = _helperTells;
            host.ShowTab(ws, tab, cause);
            if (tab is ClosedTab c) Reopen(ws, c);
            else if (tab is WindowTab { HelperStopped: true } w && _helperTells == told) TellHelperStopped(w);
        }
        var current = ws.Tabs.Contains(tab) ? tab : ws.Tabs.FirstOrDefault(t => t.TabId == tabId);
        if (!alreadyNavigating && current != null) RecordTabVisit(ws, current);
    }

    /// After a wheel switch over a pill (ViewWheel, the overlay's apps half): ws's window comes to the front as a
    /// click on the pill would bring it, raised without activation when Windows refuses the wheel the foreground
    /// (ViewWindow.RaiseUnactivated). Then, once a wheel run (PillWheel.RunGapMs): a log line, and while the view
    /// shows over the app in front a short hint that a click gives it the keyboard.
    public void WheelFront(Workspace ws, string log)
    {
        if (Quitting || HostWindowOf(ws) is not { } w || w.View != ws) return;
        var (activated, raised, tabRaised, fg) = w.RaiseUnactivated();
        var now = Environment.TickCount64;
        if (PillWheel.NewRun(now, _wheelAt)) _wheelNoted = false;
        _wheelAt = now;
        if (_wheelNoted || PillWheel.FrontNote(activated, raised, tabRaised,
                PillWheel.FrontName(fg == IntPtr.Zero, () => HandsOff.WindowOrUnknown(fg), () => Native.GetClass(fg))) is not { } note)
            return;
        _wheelNoted = true;
        Store.Log($"{log}: wheel {note}");
        if (raised) w.ShowHint("Click the view to type in it.");
    }

    long _wheelAt = long.MinValue / 2;
    bool _wheelNoted;
}
