using System.Windows;

namespace FocusApp;

/// Getting around (build plan item 3): the global hotkeys, the quick switcher and Show all windows.
public sealed partial class ViewManager
{
    Hotkeys? _hotkeys;
    QuickSwitcher? _switcher;
    readonly AltSync _alt = new();
    readonly TabHistory _tabHistory = new();
    bool _restoringStartup;
    long _switcherClosedAt;

    /// True while a QuickSwitcher is open, or closed within windowMs (e.g. dismissed on SearchButton mouse-down).
    public bool SwitcherOpen => _switcher != null;
    public bool SwitcherJustClosed(long windowMs = 300) =>
        _switcher == null && _switcherClosedAt != 0 && Environment.TickCount64 - _switcherClosedAt < windowMs;

    void WatchSwitcherClose(QuickSwitcher s) =>
        s.Closed += (_, _) => { if (_switcher == s) { _switcher = null; _switcherClosedAt = Environment.TickCount64; } };

    /// Cross-view tab history changed (visit recorded, back/forward stepped, or a view/tab closed or renamed).
    public event Action? HistoryChanged;

    /// Global pinned tabs changed (pinned/unpinned, reordered, view/tab removed, closed, reopened, or replaced).
    public event Action? GlobalPinsChanged;

    internal void NotifyGlobalPinsChanged() => GlobalPinsChanged?.Invoke();

    public int GlobalPinCount =>
        Views.Sum(v => v.Tabs.Count(t => t.GlobalPin && t is not WindowTab { Released: true }));

    internal List<TabBase> OrderedViewTabs(Workspace ws) => GlobalPinRules.MergeOrdered(PillTabs(ws), ws.Tabs);

    /// Globally pinned tabs in Views order and each view's ordered tabs (including popped-out emails), capped at GlobalPinRules.MaxPins.
    public IReadOnlyList<(Workspace View, TabBase Tab)> GlobalPinnedTabs()
    {
        var list = new List<(Workspace View, TabBase Tab)>(GlobalPinRules.MaxPins);
        foreach (var ws in Views)
        {
            foreach (var tab in OrderedViewTabs(ws))
            {
                if (!tab.GlobalPin || tab is WindowTab { Released: true }) continue;
                list.Add((ws, tab));
                if (list.Count >= GlobalPinRules.MaxPins) return list;
            }
        }
        return list;
    }

    public bool SetGlobalPin(Workspace ws, TabBase tab, bool pin)
    {
        if (Quitting || !Views.Contains(ws) || !ws.Tabs.Contains(tab) || tab is WindowTab { Released: true }) return false;
        if (pin && !GlobalPinRules.CanPin(GlobalPinCount, tab.GlobalPin)) return false;
        if (tab.GlobalPin == pin) return true;
        tab.GlobalPin = pin;
        Save();
        NotifyGlobalPinsChanged();
        return true;
    }

    internal bool IsGlobalPinActive(Workspace ws, TabBase tab)
    {
        var hostWin = HostWindowOf(ws);
        var host = hostWin as IViewHost;
        var isPoppedOut = tab is WindowTab { PoppedOut: true };
        var isPoppedVisible = false;
        if (tab is WindowTab { PoppedOut: true, PopHidden: false, PopShown: true, Released: false } pop
            && !pop.GivenBack && pop.Hwnd != IntPtr.Zero && !Settings.Current.HandsOffApps.MatchesOrUnknown(pop.ExeFile))
        {
            var pid = Native.GetPid(pop.Hwnd);
            isPoppedVisible = pid != 0 && pid == pop.Saved.Pid && HandsOff.LookPid(pid, pop.Saved.Pid) == ZSeen.Fine
                && Native.IsWindow(pop.Hwnd) && Native.IsWindowVisible(pop.Hwnd) && !Native.IsIconic(pop.Hwnd);
        }
        var cur = _tabHistory.Current;
        return GlobalPinRules.IsPinActive(
            isShowingView: IsShowing(ws),
            showingAll: ShowingAll,
            hostShown: host is { IsShown: true },
            isClosedTab: tab is ClosedTab,
            isLaunchpadOpen: hostWin?.IsLaunchpadOpen == true,
            isPoppedOut: isPoppedOut,
            isPoppedVisible: isPoppedVisible,
            isHostActiveTab: host?.ActiveTab == tab,
            hasHistoryCurrent: cur != null,
            matchesHistoryCurrent: cur == new TabVisit(ws.Id, tab.TabId));
    }

    public void ClickGlobalPin(Workspace ws, TabBase tab, bool allowToggleBack = true)
    {
        if (Quitting || !Views.Contains(ws) || !ws.Tabs.Contains(tab) || tab is WindowTab { Released: true }) return;
        if (GlobalPinRules.ChooseClickAction(IsGlobalPinActive(ws, tab), CanGoBack, allowToggleBack) == GlobalPinAction.GoBack)
            GoBack();
        else
            PickTab(ws, tab, "global pin");
    }

    public bool CanGoBack => _tabHistory.PeekBack(VisitExists) != null;
    public bool CanGoForward => _tabHistory.PeekForward(VisitExists) != null;
    public (Workspace View, TabBase Tab)? BackTarget => ResolveVisit(_tabHistory.PeekBack(VisitExists));

    /// Last up to <paramref name="max"/> distinct recent cross-view tabs, excluding <paramref name="exclude"/> if given.
    public IReadOnlyList<(Workspace View, TabBase Tab)> RecentTabs(int max = 8, TabBase? exclude = null)
    {
        TabVisit? ex = null;
        if (exclude != null && Views.FirstOrDefault(v => v.Tabs.Contains(exclude)) is { } exWs)
            ex = new TabVisit(exWs.Id, exclude.TabId);
        return RecentTabsFrom(_tabHistory.RecentDistinct(max, VisitExists, ex));
    }

    /// Last up to <paramref name="max"/> distinct recent cross-view tabs, excluding the current history visit
    /// (falling back to <paramref name="fallbackExclude"/> when history has no current visit).
    public IReadOnlyList<(Workspace View, TabBase Tab)> RecentTabsExcludingCurrent(int max = 8, TabBase? fallbackExclude = null)
    {
        var ex = _tabHistory.Current;
        if (ex == null && fallbackExclude != null && Views.FirstOrDefault(v => v.Tabs.Contains(fallbackExclude)) is { } exWs)
            ex = new TabVisit(exWs.Id, fallbackExclude.TabId);
        return RecentTabsFrom(_tabHistory.RecentDistinct(max, VisitExists, ex));
    }

    List<(Workspace View, TabBase Tab)> RecentTabsFrom(IReadOnlyList<TabVisit> visits)
    {
        var list = new List<(Workspace View, TabBase Tab)>(visits.Count);
        foreach (var v in visits)
            if (ResolveVisit(v) is { } found) list.Add(found);
        return list;
    }

    public bool GoBack() => StepTabHistory(forward: false);
    public bool GoForward() => StepTabHistory(forward: true);

    bool StepTabHistory(bool forward)
    {
        if (Quitting) return false;
        var next = forward ? _tabHistory.GoForward(VisitExists) : _tabHistory.GoBack(VisitExists);
        if (next is not { } visit || ResolveVisit(visit) is not var (ws, tab)) return false;
        using (_tabHistory.BeginNavigating())
            PickTab(ws, tab, forward ? "forward" : "back");
        HistoryChanged?.Invoke();
        return true;
    }

    internal void RecordTabVisit(Workspace ws, TabBase tab)
    {
        if (Quitting || _restoringStartup || _tabHistory.IsNavigating) return;
        if (!Views.Contains(ws) || !ws.Tabs.Contains(tab) || tab is WindowTab { Released: true }) return;
        if (_tabHistory.Record(ws.Id, tab.TabId))
            HistoryChanged?.Invoke();
    }

    void PruneTabHistory()
    {
        if (_tabHistory.Prune(VisitExists))
            HistoryChanged?.Invoke();
    }

    bool VisitExists(TabVisit v) => ResolveVisit(v) != null;

    (Workspace View, TabBase Tab)? ResolveVisit(TabVisit? visit)
    {
        if (visit is not { } v) return null;
        var ws = Views.FirstOrDefault(w => w.Id == v.WorkspaceId);
        if (ws == null) return null;
        var tab = ws.Tabs.FirstOrDefault(t => t.TabId == v.TabId && t is not WindowTab { Released: true });
        return tab != null ? (ws, tab) : null;
    }

    /// Show all windows ("Step out"): every attached window of every view is visible, still attached and
    /// owned by its view window, and the view windows say "Not focused". Picking a view (Open) ends it:
    /// that view shows and every other view's windows hide again. Not saved: a restart starts focused.
    public bool ShowingAll { get; private set; }

    /// ShowingAll changed (the view windows' pill and title follow it).
    public event Action? ShowingAllChanged;

    void StartHotkeys()
    {
        _hotkeys = new Hotkeys(HeldPids, Settings.Current.SwitcherShortcut);
        _manual.HeldPids = HeldPids; // set here, at start, as it needs the views
        _hotkeys.Pressed += OnHotkey;
        _hotkeys.Cycling = () => _switcher is { Stepping: true };
        ForegroundChanged += fg => _hotkeys?.CheckLayout(fg); // the app in front may type with another layout
        ViewOverlay.ShellFullScreen += HotkeysCheckSoon; // an app left or entered full screen in front
        ForegroundChanged += fg => _alt.Foreground(!KeysReadable(fg));
        Settings.ReadLateMerged += () => Application.Current?.Dispatcher.BeginInvoke(() => _hotkeys?.SetSwitcherShortcut(Settings.Current.SwitcherShortcut));
        Application.Current.Exit += (_, _) => StopHotkeys();
    }

    /// Whether a global hotkey (a Hotkeys id) is registered now: Settings lists only the keys that work.
    public bool HotkeyRegistered(int id) => _hotkeys?.IsRegistered(id) == true;

    /// True while the configured Quick Switcher shortcut is enabled but held by another app.
    public bool SwitcherConflict => _hotkeys?.SwitcherConflict == true;

    /// Settings → Quick switcher shortcut: applies at once and saves settings.json.
    /// False if saving failed (the change still applies until Focus quits).
    public bool SetSwitcherShortcut(SwitcherShortcut shortcut)
    {
        Settings.Current.SwitcherShortcut = shortcut;
        _hotkeys?.SetSwitcherShortcut(shortcut);
        return Settings.Current.Save();
    }

    void HotkeysCheckSoon() => _hotkeys?.CheckSoon();

    void StopHotkeys()
    {
        ViewOverlay.ShellFullScreen -= HotkeysCheckSoon;
        _hotkeys?.Dispose();
        _hotkeys = null;
        _switcher?.Dismiss();
    }

    void OnHotkey(int id, uint at)
    {
        if (Quitting) { Store.Log($"hotkey {id} ignored: Focus is quitting"); return; }
        // Alt let go before this press but still waiting behind queued keys: that switch comes first. Here,
        // before anything below reads the open switcher or the window in front, as it changes both.
        _switcher?.SettleRelease(at);
        if (id == Hotkeys.Switcher) ToggleSwitcher();
        else if (id is Hotkeys.CycleNext or Hotkeys.CyclePrev) CycleViews(back: id == Hotkeys.CyclePrev);
        else if (id == Hotkeys.Overview) ToggleOverview("Alt+Q");
        else if (id == Hotkeys.Glitch) SaveGlitchReport();
        else if (id == Hotkeys.DigitBase) ShowAll();
        else if (id > Hotkeys.DigitBase && id - Hotkeys.DigitBase <= Views.Count)
        {
            _switcher?.Dismiss();
            Open(Views[id - Hotkeys.DigitBase - 1]); // the pill menu's order
        }
    }

    /// Ctrl+Alt+G: a glitch report of this moment (Glitch.WriteReport), no trip through the tray. A click on the
    /// message shows the file in Explorer.
    void SaveGlitchReport()
    {
        if (Glitch.WriteReport() is not { } path) { _tray?.Hint("Couldn't save the glitch report. See debug.log."); return; }
        _tray?.Notify("Glitch report saved.", "to show it", () => ShowInExplorer(path), TimeSpan.FromSeconds(20));
    }

    /// Explorer's window of the folder, with the file selected. Explorer from the Windows folder, not by search path.
    static void ShowInExplorer(string path)
    {
        try
        {
            var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex) { Store.Log($"glitch report: couldn't show it in Explorer: {ex.Message}"); }
    }

    /// Ctrl+Alt+Space: open the search (the quick switcher), or close it if it's open, however it was opened.
    /// While the Alt+` list is up, the search takes its place, nothing switched: a new one, as that works
    /// when Alt can't be read too. While a pick runs (it came through a nested message pump) it does
    /// nothing, however long that takes: the pick's end always clears InPick (Pick's finally), and should one
    /// never end, Alt+` (after StuckMs) and the pill's search still start a new switcher.
    public void ToggleSwitcher()
    {
        var over = BehindSwitcher;
        if (_switcher is { } open)
        {
            if (open.InPick) { Store.Log($"quick switcher: Ctrl+Alt+Space ignored: a pick is running ({open.State})"); return; }
            if (!open.Cycling) { open.Dismiss(); return; }
            if (open.IsClosing) open.ForceClose();
            else open.Dismiss();
            Store.Log("quick switcher: Ctrl+Alt+Space replaces the Alt+` list");
        }
        if (Quitting) return;
        var s = _switcher = new QuickSwitcher(this, over);
        WatchSwitcherClose(s);
        s.Show();
    }

    /// The window behind the open switcher, for one that takes its place; null with none open, or when it is
    /// closing (it may have switched since): the window in front then.
    IntPtr? BehindSwitcher => _switcher is { IsClosing: false } s ? s.OpenedOver : null;

    /// Alt+` (back: Alt+Shift+`), like Alt+Tab: the first press opens the cycle switcher with the
    /// previous view highlighted (it shows only if Alt stays down a moment), later presses move the
    /// highlight, and letting go of Alt switches. Typing while Alt is held turns it into the search
    /// (QuickSwitcher.StartSearch); until Alt is let go a press still moves its highlight, later presses
    /// start a new cycle. Alt already up (the tap was over before this ran):
    /// switch at once. The source app then saw a bare Alt press, which may open its menu bar or
    /// KeyTips; the switch takes the foreground from it, which closes them (no keys are sent to cancel it).
    /// Every press and every way out is logged: a press that "does nothing" must show why in debug.log.
    /// Over an elevated window Windows reads Alt as up (UIPI), so the press opens the switcher, which
    /// reads Alt once it has the foreground (ViewCyclePress).
    void CycleViews(bool back)
    {
        var key = back ? "Alt+Shift+`" : "Alt+`";
        Glitch.UserCycled(); // cycling views is the user's doing, not a flicker (review-265 N1)
        var keyboard = Native.GetForegroundWindow();
        if (_switcher is { Stepping: true } open)
        {
            if (!open.IsClosing)
            {
                Store.Log($"view cycle: {key} steps the open switcher ({open.State})");
                open.Step(back);
                return;
            }
            // Mid-switch: this press came through a nested message pump while the pick runs.
            if (!open.Stuck) { Store.Log($"view cycle: {key} ignored: the switcher is switching ({open.State})"); return; }
            // A switcher that never finished closing would swallow every later press.
            Store.Log($"view cycle: {key}: the last switcher hadn't closed ({open.State}); starting a new one");
            _switcher = null;
            open.ForceClose();
        }
        // A search (Alt already let go, Ctrl+Alt+Space, or the pill's) gives way; the view in front is the one behind it.
        var fg = _switcher?.OpenedOver is { } over && over != IntPtr.Zero ? over : keyboard;
        _switcher?.Dismiss();
        // Every window is checked against the Hands off list before it's asked anything (Decision 18).
        var chain = Chain(fg);
        var front = (HostIn(chain) as IViewHost)?.CurrentView;
        var order = SwitchOrder();
        var first = ViewCycle.Start(order.Count, order.Count > 0 && order[0] == front);
        var focusKeys = front == null && fg != IntPtr.Zero && ViewCyclePress.KeyboardIsFocus(
            HandsOff.Look(fg, HeldPids().GetValueOrDefault(fg)), () => Native.IsWindowVisible(fg),
            chain.Windows.Select(Native.GetPid), (uint)Environment.ProcessId);
        var start = ViewCyclePress.FirstPick(order, first, front, focusKeys, IsShowing);
        var readable = KeysReadable(keyboard);
        if (!readable) _alt.Foreground(hidesKeys: true); // in case the foreground event was missed
        // The hotkey is MOD_ALT: Windows had Alt down when it fired. A reading of up is believed only when
        // Focus has seen Alt since the keyboard was last with an elevated window (AltSync).
        var alt = ViewCyclePress.AltAtPress(readable, ReadAlt(), _alt.Stale);
        var action = ViewCyclePress.Decide(order.Count, alt);
        Store.Log($"view cycle: {key} over 0x{keyboard.ToInt64():X} [{(keyboard != IntPtr.Zero ? Native.GetProcessName(keyboard) : "none")}]"
            + ", Alt " + alt switch
            {
                ViewCyclePress.AltAt.Down => "down",
                ViewCyclePress.AltAt.Up => "up",
                ViewCyclePress.AltAt.Unknown => "unreadable (an elevated, Hands off or unknown app has the keyboard)",
                _ => "reads up but unconfirmed (it went down while an elevated window had the keyboard), counts as held",
            }
            + $", in front: {front?.Name ?? $"no view (view windows: {ViewWindowList()})"}, {order.Count} view(s): {action}"
            + (first >= 0 ? $", order[{first}] {order[first].Name} {(IsShowing(order[first]) ? "showing" : "not showing")}" : "")
            + (start != first ? $" (Focus has the keyboard) so skipped to {order[start].Name}" : "")
            + (start >= 0 ? $", highlight {order[start].Name}" : "")
            + $"; owner chain: {OwnerChain(keyboard)}");
        if (action == ViewCyclePress.PressAction.Nothing) return;
        if (action == ViewCyclePress.PressAction.SwitchAtOnce)
        {
            if (Open(order[start]) == null) Store.Log($"view cycle: {order[start].Name} didn't open");
            return;
        }
        var s = _switcher = new QuickSwitcher(this, order, start, front, fg, altUnknown: alt == ViewCyclePress.AltAt.Unknown,
            altStale: alt == ViewCyclePress.AltAt.Unconfirmed);
        WatchSwitcherClose(s);
        s.Show();
        s.StartWatching();
    }

    /// The views as Alt+` and the view overlay offer them: most recently used first (ViewCycle.Order).
    public List<Workspace> SwitchOrder() => ViewCycle.Order(_recent, Views);

    /// The view used last (the first of SwitchOrder), or the first view before any was used.
    public Workspace? LastView => _recent.FirstOrDefault(Views.Contains) ?? Views.FirstOrDefault();

    /// LastView may have changed (a view was activated or opened).
    public event Action? RecentChanged;

    /// Alt's state now (GetAsyncKeyState), kept in AltSync: a reading of down makes it trusted again.
    public bool ReadAlt() => _alt.Read(Native.AltDown);

    /// The cycle hook saw an Alt key event: readings of Alt can be trusted again.
    public void AltKeySeen() => _alt.KeySeen();

    /// Keys pressed with fg in front reach Focus. False if it outranks Focus (UIPI) or its level isn't known. A
    /// Hands off process, or one whose name can't be read, is never opened to find out.
    bool KeysReadable(IntPtr fg)
    {
        var pid = fg == IntPtr.Zero ? 0 : Native.GetPid(fg);
        return ViewCyclePress.AltReadable(pid, (uint)Environment.ProcessId,
            HandsOff.LookPid(pid, HeldPids().GetValueOrDefault(fg)), () => Native.OutranksFocus(pid));
    }

    /// For the log: hwnd [process] visible/hidden for fg and each owner up its chain that may be asked.
    string OwnerChain(IntPtr fg)
    {
        var chain = Chain(fg);
        var parts = chain.Windows.Select(h => $"0x{h.ToInt64():X} [{Native.GetProcessName(h)}] {(Native.IsWindowVisible(h) ? "visible" : "hidden")}").ToList();
        if (chain.Stopped is { } s) parts.Add(s == ZSeen.Listed ? "a Hands off app" : "an app whose name can't be read");
        return parts.Count == 0 ? "none" : string.Join(" -> ", parts);
    }

    /// For the log when no view is in front: each view window and the view it shows.
    string ViewWindowList() => string.Join(", ", AllWindows.Select(w =>
        $"0x{((IViewHost)w).Handle.ToInt64():X} {((IViewHost)w).CurrentView?.Name ?? "no view"}{(w.IsVisible ? "" : " hidden")}"));

    /// Show every hidden attached window of every view where it was before Focus took it, uncropped
    /// (nothing is released or re-owned), in front of other apps; the view windows say "Not focused".
    /// Windows a view shows as its active tab stay in their view window.
    public void ShowAll()
    {
        if (Quitting || Views.Count == 0) return;
        SetShowingAll(true);
        var shown = new List<IntPtr>();
        foreach (var t in Views.SelectMany(v => v.Tabs).OfType<WindowTab>())
        {
            // Visible with a posted hide still to land: shown too, posted after it (HungRule.NeedsShow, review-290 M1).
            if (t.Released || !Native.IsWindow(t.Hwnd) || !HungRule.NeedsShow(Native.IsWindowVisible(t.Hwnd), WindowOps.HidePending(t.Saved))) continue;
            Efficiency.InUse(t.Saved.Pid, "show all windows");
            if (t.Saved.ShowAtOriginalPlace()) shown.Add(t.Hwnd);
        }
        // The open view windows first (activating one lifts the windows it owns too; the main window
        // last), then the shown windows above them: with every view window hidden to the tray, nothing
        // else would bring them over the app in front. A hotkey or a menu click lets Focus do this.
        var anyHost = false;
        foreach (var w in AllWindows.Where(w => w.IsVisible).ToList()) // popped-out ones, then the main window
        {
            w.Activate();
            anyHost = true;
        }
        // Async: posted to the app's thread, so a hung app can't stall Focus.
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_ASYNCWINDOWPOS = 0x4000;
        foreach (var h in shown)
            Native.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | Native.SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        if (!anyHost && shown.Count > 0) Native.SetForegroundWindow(shown[^1]);
    }

    /// A view was picked (Open), a tab chosen (click, Ctrl+Tab), or a view window minimized or hidden
    /// (✕ to the tray, which would hide its windows anyway): leave Show all windows. Every window not on screen
    /// hides again, and each visible view window lays out and crops its active window again (a
    /// popped-out view's window may have been shown at its original place meanwhile).
    public void EndShowAll()
    {
        if (!ShowingAll) return;
        SetShowingAll(false);
        foreach (var ws in Views)
            foreach (var t in ws.Tabs.OfType<WindowTab>())
                if (!t.Released && !OnScreen(ws, t)) HideWindow(t);
        foreach (var w in AllWindows.Where(w => w.IsVisible))
        {
            w.PlaceActive();
            w.ShowPoppedAfterShowAll(); // a view opened during Show all didn't show its popped-out windows
        }
    }

    void SetShowingAll(bool on)
    {
        if (ShowingAll == on) return;
        ShowingAll = on;
        Store.Log(on ? "show all windows" : "show all windows ended");
        ShowingAllChanged?.Invoke();
    }

    /// t is shown in a pane of ws, or popped out (and not hidden) of it (Decision 19), in a host that is on screen and showing ws.
    bool OnScreen(Workspace ws, WindowTab t) =>
        HostOf(ws) is { IsShown: true } h && h.CurrentView == ws && (ShownRules.HostShows(h, ws, t) || (t.PoppedOut && !t.PopHidden));
}
