namespace FocusApp;

/// debug.log lines about the shown tab (owner report 2026-11-29: a launcher seemed to stay on show): each change
/// with its cause, a click that showed nothing, and two looks for windows left over the shown tab. Handles and
/// process names only.
partial class ViewWindow
{
    // Why the Select under way was asked for; null when the tab list changed by itself (a click, a key).
    string? _selectCause;
    readonly LogLimit _tabLog = new(20, 10_000), _leftLog = new(10, 10_000), _clickLog = new(10, 10_000);
    // Counts each change of the shown tab, to another or to none (the _active setter), and its value at the last
    // press on a tab. A look only runs while the count is what it was when it was asked for.
    int _tabChecks, _pressCheck;
    // The processes whose tabs were shown before the switches being looked at (pid and name), and the last one's time.
    readonly Dictionary<uint, string> _leftProcesses = [];
    long _leftAt;

    /// tab stops being the shown tab. Only for the log, and never throws: it runs during a switch.
    void NoteLeaving(TabBase? tab)
    {
        try
        {
            // An older run whose looks were called off (by an empty view, say) isn't part of this one.
            var now = Environment.TickCount64;
            if (now - _leftAt > TabShowRules.CheckAgainMs) _leftProcesses.Clear();
            _leftAt = now;
            if (tab is WindowTab { Released: false } w) _leftProcesses[w.Saved.Pid] = w.Process;
        }
        catch (Exception ex) { Store.Log($"left tab note failed: {ex.GetType().Name}"); }
    }

    /// Only logs, and never throws: it runs halfway through a tab switch.
    void NoteShown(TabBase? was, TabBase tab)
    {
        if (was == tab) return;
        try
        {
            NoteLeaving(was);
            var cause = _selectCause ?? ListFor(tab).PickCause(tab);
            LogLimited(_tabLog, $"shown tab: {TabLabel(tab)} ({cause}){(was == null ? "" : $", was {TabLabel(was)}")}, view {_ws?.Id.ToString("N")[..8]}", was, tab);
            _ = CheckLeftShowing(_tabChecks);
        }
        catch (Exception ex) { Store.Log($"shown tab log failed: {ex.GetType().Name}"); }
    }

    readonly LogLimit _unknownFrontLog = TabShowRules.UnknownFrontLog();

    /// Focus didn't try to give the shown tab the keyboard because OwnsForeground was null. Only logs, never throws
    /// (it runs in layout), and names no window or process. Skipped once a crash has started (Releasing); a write
    /// already under way can still finish.
    void NoteUnknownFront()
    {
        try
        {
            if (WindowGuard.Releasing) return;
            LogLimited(_unknownFrontLog, "Focus didn't try to give the shown tab the keyboard: it couldn't tell if the window in front "
                + $"belongs to this view, view {_ws?.Id.ToString("N")[..8]}");
        }
        catch { }
    }

    /// about: the tabs the line names. One of a Hands off app keeps the line out of the glitch report.
    static void LogLimited(LogLimit limit, string line, params TabBase?[] about)
    {
        if (!limit.Allow(Environment.TickCount64, out var dropped)) return;
        line = dropped == 0 ? line : $"{line} ({dropped} lines before it left out)";
        Store.Log(line);
        // A tab shown or left showing wrongly: part of a glitch report too. Admin tabs stay in (admin: false):
        // "admin window over the shown tab" is a glitch, and the line is made from Focus's own records.
        if (GlitchRules.MayWatch(false, () => about.Any(t => t is WindowTab w && HandsOff.Pid(w.Saved.Pid))))
            Glitch.Note(line);
    }

    /// A click on a tab ended (TabListBase.PressEnded): logged if it didn't show the tab, before anything is done
    /// about it. The cause to show the tab with, or null to leave it.
    string? CheckClick(TabListBase.Press p)
    {
        if (_ws?.Tabs.Contains(p.Tab) != true) return null;
        var changed = p.ShownSince || _tabChecks != _pressCheck;
        var next = TabShowRules.AfterClick(p.Plain, p.Selected, ShownHere(p.Tab), changed, IsPopped(p.Tab), p.Tab.IsClosed);
        if (next == TabShowRules.ClickNext.Nothing) return null;
        try
        {
            var fg = Native.GetForegroundWindow();
            var front = TabShowRules.FrontKind(fg == IntPtr.Zero, _active is WindowTab s && s.Hwnd == fg,
                () => Native.GetPid(fg) == Environment.ProcessId, () => HandsOff.WindowOrUnknown(fg));
            LogLimited(_clickLog, $"click didn't show its tab: {TabLabel(p.Tab)}, {(p.WasSelected ? "selected" : "not selected")} at the press, "
                + $"{(p.Selected ? "selected" : "not selected")} now, {(p.ShownSince ? "shown during the press" : changed ? "another change during the press" : "not shown by the press")}, "
                + $"list {(p.ListHasFocus ? "has" : "doesn't have")} focus, in front: {front}, shown: {(_active == null ? "none" : TabLabel(_active))}", p.Tab, _active);
        }
        catch (Exception ex) { Store.Log($"tab click log failed: {ex.GetType().Name}"); }
        return next == TabShowRules.ClickNext.LogAndShow ? "click (press refused)" : null;
    }

    /// Two looks after the last of a run of switches: one once a late show or hide has landed, one for a window
    /// its app shows again a little later. The next change of the shown tab, to none too, calls off both.
    async Task CheckLeftShowing(int check)
    {
        try
        {
            await Task.Delay(TabShowRules.CheckAfterMs);
            if (check != _tabChecks) return;
            LookForLeftShowing("0.7 s");
            await Task.Delay(TabShowRules.CheckAgainMs - TabShowRules.CheckAfterMs);
            if (check != _tabChecks) return;
            LookForLeftShowing("2.5 s");
            _leftProcesses.Clear();
        }
        catch (Exception ex) { Store.Log($"tab switch check failed: {ex.GetType().Name}"); }
    }

    /// Log what is on show and shouldn't be: held windows of every view this window hosts, admin windows (never
    /// hidden) above the shown tab, and windows no tab holds, above it, of the apps whose tabs were just left. A
    /// Hands off app's window is asked nothing.
    void LookForLeftShowing(string when)
    {
        if (_ws is not { } ws || _views.Quitting || _views.ShowingAll || !((IViewHost)this).IsShown) return;
        var shown = _active is WindowTab { Released: false, PoppedOut: false } s ? s.Hwnd : _hwnd;
        var order = Native.TopDown();
        var inPanes = ShownWindowsHere().ToHashSet(); // every pane's shown window of this view (one pane: _active's)
        foreach (var v in _views.Views.Where(v => _views.HostWindowOf(v) == this))
            foreach (var t in v.Tabs.OfType<WindowTab>())
            {
                var meant = TabShowRules.ShownAfterSwitch(t == _active, v == ws, inPanes.Contains(t));
                if (t.Saved.ViaHelper)
                {
                    if (!meant && !t.GivenBack && !HandsOff.WindowOrUnknown(t.Hwnd) && Native.IsWindowVisible(t.Hwnd)
                        && !Native.IsIconic(t.Hwnd) && TabShowRules.Above(order, t.Hwnd, shown))
                        LogLimited(_leftLog, $"admin window over the shown tab {when} after a switch: {TabLabel(t)}{InFront(t.Hwnd)}", t);
                }
                else if (TabShowRules.LeftShowing(meant, t.GivenBack, t.PoppedOut && !t.PopHidden && v == ws, admin: false,
                             () => HandsOff.WindowOrUnknown(t.Hwnd), () => Native.IsWindowVisible(t.Hwnd)))
                    LogLimited(_leftLog, $"left showing {when} after a switch: {TabLabel(t)}{(v == ws ? "" : " of another view")}, "
                        + $"{(Native.IsIconic(t.Hwnd) ? "minimised" : "not minimised")}, "
                        + $"{(TabShowRules.Above(order, t.Hwnd, shown) ? "above" : "below")} the shown tab{InFront(t.Hwnd)}", t);
            }
        var apps = _leftProcesses.Where(p => !HandsOff.Pid(p.Key)).ToDictionary();
        foreach (var h in order.TakeWhile(h => h != shown))
            // The pid is all that is read until it is one of these apps', none of them Hands off.
            if (apps.TryGetValue(Native.GetPid(h), out var process) && !HandsOff.WindowOrUnknown(h) && _views.FindWindowTab(h) == null
                && Native.IsWindowVisible(h) && !Native.IsCloaked(h) && !Native.IsIconic(h))
                LogLimited(_leftLog, $"unheld window over the shown tab {when} after a switch: 0x{h.ToInt64():X} [{process}]{InFront(h)}");
    }

    static string InFront(IntPtr h) => Native.GetForegroundWindow() == h ? ", in front" : "";

    /// The helper's raise of an admin window has landed. Still the shown tab: the overlays go back on top. Another
    /// tab shown meanwhile: its window goes back above, if the raise put the admin one over it.
    void AfterAdminRaise(WindowTab raised)
    {
        if (!IsVisible) return;
        if (_active == raised) { RaiseSide(IntPtr.Zero); return; }
        if (_active is not WindowTab now) return; // a web or greyed tab is inside this window, below any admin one
        var local = !now.Released && !now.PoppedOut && !now.Saved.ViaHelper && Native.IsWindow(now.Hwnd);
        var fg = Native.GetForegroundWindow();
        var popped = fg != IntPtr.Zero && _views.FindWindowTab(fg) is { Tab.PoppedOut: true };
        if (!TabShowRules.PutShownBack(false, local, ViewOnTop(), fg == raised.Hwnd, popped, () => Above(raised.Hwnd, now.Hwnd))) return;
        WindowOps.Raise(now.Saved);
        // An always-on-top admin window stays above whatever is raised.
        LogLimited(_leftLog, $"late admin raise: {TabLabel(raised)} lay over {TabLabel(now)}, "
            + (Above(raised.Hwnd, now.Hwnd) ? "and still does (always on top?)" : "put back"), raised, now);
        RaiseSide(IntPtr.Zero);
    }
}
