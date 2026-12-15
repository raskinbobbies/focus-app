using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace FocusApp;

/// Changed 2026-11-26 (owner report): app windows that were tabs at quit come back with their view. Quit
/// gives them back to the desktop, so they are usually still open at the next start: each closed app tab
/// (ClosedTab.IsApp) takes its window back. The rule: never pull in a window you didn't have in that view,
/// unless you pressed Start and it is the app's new window. Per tab, each window to one tab:
///   1. the same window: its saved handle, still of the same process (pid and process start time) and class;
///   2. a window an app restored from its last session, with the same exe, class and title: its process
///      started after the last run quit (QuitAt) and it was made within a minute of that; the title isn't a
///      generic one ("New Tab - Brave", "Untitled - Notepad", "Brave"); and there are no more such windows
///      than tabs waiting for that title in views with a window (so which window is whose can't be wrong);
///      and Focus knows the window: it was open when Focus started, or its create event passed EventRules
///      (WindowAges). One it doesn't know still counts as one of "such windows";
///   3. only after Start, for the tab started: the first window of that exe and class that didn't exist
///      when Start was pressed, once its title has the same ending (" - Brave").
///      None is chosen as the first until Focus has the creation time of every one.
/// Each pass runs over all the tabs before the next starts. Only windows a new window may join with
/// (CanJoin: not Outlook's main window, an ignored app's, an admin window's while Focus isn't one), never a
/// console, never one in a view. No match: the tab stays greyed; a click looks again (1-2), Start runs the app.
public sealed partial class ViewManager
{
    // For this long after Focus starts (not a hidden start: nothing can own the windows yet), newly shown
    // windows are matched (1-2) too: an app restoring its session after a reboot.
    const long LateWindowMs = 180_000;
    const int StartWaitMs = 20_000;
    long _lateUntil; // Environment.TickCount64; 0 when not watching
    // The window classes and exes closed app tabs wait for (RefreshWanted).
    HashSet<string> _lateClasses = new(StringComparer.Ordinal);
    HashSet<string> _lateExes = new(StringComparer.OrdinalIgnoreCase);

    void RefreshWanted()
    {
        _lateClasses = ClosedApps().Select(t => t.Window!.Class!).ToHashSet(StringComparer.Ordinal);
        _lateExes = ClosedApps().Select(t => t.Window!.Exe).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    DispatcherTimer? _lateScan;
    int _lateTicks;

    // Which windows Focus knows and, only while watching late or after Start, when it saw them made (WindowAges).
    readonly WindowAges _ages = new();
    int _startsWaiting;

    /// New windows are timed (WindowAges) while watching late, while a Start waits or while retries are on.
    bool TimingNew => RestoreRetry.Timing(_lateUntil, _startsWaiting, _retry.On);

    /// Times are dropped only once nothing times new windows. What's known stays known.
    void ForgetTimes() { if (!TimingNew) _ages.ForgetTimes(); }

    /// EVENT_OBJECT_CREATE of any window: keep it cheap. Runs only after EventRules.Decide's Hands off check.
    void NoteCreatedForRestore(IntPtr hwnd) =>
        _ages.Created(hwnd, timing: TimingNew, _lateClasses, _lateExes,
            static h => ((long)Native.GetWindowLongPtr(h, Native.GWL_STYLE) & Native.WS_CHILD) != 0,
            Native.GetClass, TabNative.ExePath, static () => DateTime.UtcNow.ToFileTimeUtc());

    readonly long _selfStart = Native.GetProcessStartTime((uint)Environment.ProcessId);

    bool HasClosedApps() => ClosedApps().Any();

    IEnumerable<ClosedTab> ClosedApps() => Views.SelectMany(v => v.Tabs).OfType<ClosedTab>().Where(CanMatch);

    /// A greyed app tab restore may match: not one whose app is on the Hands off list now (D-d).
    static bool CanMatch(ClosedTab t) => t is { IsApp: true, Window.Class: not null } && !TabListed(t);

    static bool TabListed(ClosedTab t) => RestoreListed.Tab(Settings.Current.HandsOffApps, t.Window?.Exe, t.App);

    void StartWatchingLate()
    {
        if (!HasClosedApps()) return;
        _lateUntil = Environment.TickCount64 + LateWindowMs;
        RefreshWanted();
    }

    bool WatchingLate => _lateUntil != 0 && Environment.TickCount64 < _lateUntil;

    /// EVENT_OBJECT_SHOW of any window: keep it cheap. While watching, an unowned top-level window of a class
    /// a closed tab waits for starts a scan shortly after (its title comes a moment later), then a few more.
    /// A scan already waiting isn't put off.
    void NoteShownForRestore(IntPtr hwnd)
    {
        if (_lateUntil == 0) return;
        if (!WatchingLate) { StopWatchingLate(); return; }
        if (_lateScan is { IsEnabled: true } || _attached.Contains(hwnd)
            || Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero
            || ((long)Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE) & Native.WS_CHILD) != 0
            || !_lateClasses.Contains(Native.GetClass(hwnd))) return;
        _lateTicks = 0;
        _lateScan ??= new DispatcherTimer(TimeSpan.FromMilliseconds(1500), DispatcherPriority.Background,
            (_, _) => LateScan(), Application.Current.Dispatcher);
        _lateScan.Start();
    }

    void LateScan()
    {
        if (!WatchingLate || Quitting || !HasClosedApps()) { StopWatchingLate(); return; }
        AdoptOpenWindows();
        RefreshWanted();
        if (++_lateTicks >= 3) _lateScan?.Stop();
    }

    void StopWatchingLate()
    {
        _lateUntil = 0;
        _lateScan?.Stop();
        ForgetTimes();
    }

    readonly RestoreRetry _retry = new();
    DispatcherTimer? _retryTimer;
    RestoreCost? _retryCost;

    /// After each automatic scan: start or keep the retries (RestoreRetry), or stop them and drop the times.
    void RetryAfter(bool retry, bool useful)
    {
        var was = _retry.On;
        if (_retry.After(retry, useful))
        {
            RefreshWanted(); // for NoteCreatedForRestore
            _retryCost ??= new();
            _retryTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(RestoreRetry.GapMs), DispatcherPriority.Background,
                (_, _) => Retry(), Application.Current.Dispatcher);
            if (!_retryTimer.IsEnabled) _retryTimer.Start();
        }
        else if (was) RetriesStopped();
    }

    void Retry()
    {
        switch (_retry.Due(Quitting, ShowingAll, Wanted().Count > 0))
        {
            case RestoreRetry.Go.Scan: AdoptOpenWindows(retry: true, cost: _retryCost); break; // ends in RetryAfter
            case RestoreRetry.Go.Stop: RetriesStopped(); break;
        }
    }

    void RetriesStopped()
    {
        _retryTimer?.Stop();
        if (_retryCost is { } cost) Store.Log($"restore retries: {cost}");
        _retryCost = null;
        ForgetTimes();
    }

    List<(Workspace Ws, ClosedTab Tab)> Wanted(Func<ClosedTab, bool>? which = null) =>
        Views.Where(v => HostOf(v) != null).SelectMany(v => v.Tabs.OfType<ClosedTab>()
            .Where(t => CanMatch(t) && (which == null || which(t))).Select(t => (v, t))).ToList();

    static RestoreTab ForMatch(ClosedTab t) => new(t.Window!.Class!, t.Window.Exe, t.Window.Title, t.Window.Hwnd, t.Window.Pid,
        t.Window.Start, ByTitle: () => !IsGenericTitle(t));

    /// Match closed app tabs (which: only those) to open windows, and put each match in its tab's place.
    /// started: Start was pressed for the one tab in which, so pass 3 runs too. Views with no window yet are
    /// skipped (a window needs its view's window as owner): they're matched when they open. Returns how many joined.
    /// Only automatic scans (which == null) start, keep or stop retries (retry: this is one). cost: adds this scan's.
    int AdoptOpenWindows(Func<ClosedTab, bool>? which = null, Started? started = null, bool retry = false, RestoreCost? cost = null)
    {
        if (Quitting || ShowingAll) return 0;
        var wanted = Wanted(which);
        if (wanted.Count == 0) return 0;
        var at = Stopwatch.GetTimestamp();
        var ask = new ScanAsk(this, byHand: which != null);
        var scan = new RestoreScan(ask, Store.LastQuitAt, _selfStart, TopLevelWindows);
        var candidates = scan.Candidates(TopLevelWindows(), wanted.Select(w => ForMatch(w.Tab)).ToList());
        if (candidates.Count == 0) return Scanned(0);
        var taken = new HashSet<IntPtr>();
        var adopted = 0;
        AppMatch[] passes = started == null ? [AppMatch.Same, AppMatch.Title] : [AppMatch.Same, AppMatch.Title, AppMatch.NewWindow];
        foreach (var pass in passes)
            foreach (var (ws, tab) in wanted)
            {
                if (!ws.Tabs.Contains(tab)) continue; // took a window in an earlier pass
                var t = ForMatch(tab);
                int Waiting() => Wanted(o => o.Window is { } w && w.Class == t.Class && w.Title == t.Title
                    && string.Equals(w.Exe, t.Exe, StringComparison.OrdinalIgnoreCase)).Count;
                if (scan.Pick(t, pass, candidates, taken, Waiting, started) is not { } c) continue;
                taken.Add(c.Hwnd); // tried once per scan, taken or not
                if (Adopt(ws, tab, c, pass, scan)) adopted++;
            }
        if (adopted > 0) { Save(); HideStrays("restore"); }
        return Scanned(adopted);

        int Scanned(int adopted)
        {
            cost?.Add(ask.Snapshots, 1 + scan.Lists, Stopwatch.GetTimestamp() - at);
            if (which == null)
                RetryAfter(retry, wanted.Any(w => w.Ws.Tabs.Contains(w.Tab)
                    && scan.MayMatchLater(ForMatch(w.Tab), () => !IsGenericTitle(w.Tab, readAppName: false))));
            return adopted;
        }
    }

    static readonly string[] GenericStarts = ["New Tab", "Untitled", "Document", "Book"];

    /// A title every fresh window of the app has ("New Tab - Brave", "Untitled - Notepad", "Book1 - Excel",
    /// or just the app's name): it says nothing about which window is the view's. readAppName: false never reads
    /// the app's file description (AppName reads the exe file: D-c), so a title only that would catch counts.
    static bool IsGenericTitle(ClosedTab tab, bool readAppName = true)
    {
        var title = tab.Window!.Title ?? "";
        var end = RestoreScan.Ending(title);
        // " - Brave" (nothing before the ending) leaves "Brave", the app's own name.
        var head = (end != null ? title[..^end.Length] : title).Trim().TrimStart('-', '\u2014', ' ');
        var own = end?[3..].Trim();
        if (head.Length == 0 || head.Equals(tab.App, StringComparison.OrdinalIgnoreCase)
            || readAppName && head.Equals(tab.AppName, StringComparison.OrdinalIgnoreCase)
            || own != null && head.Equals(own, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var p in GenericStarts)
            if (head.StartsWith(p, StringComparison.OrdinalIgnoreCase) && (head.Length == p.Length || !char.IsLetter(head[p.Length])))
                return true;
        return false;
    }

    static HashSet<IntPtr> TopLevelWindows()
    {
        var all = new HashSet<IntPtr>();
        Native.EnumWindows((h, _) => { all.Add(h); return true; }, IntPtr.Zero);
        return all;
    }

    /// What a scan asks Windows and Focus (RestoreScan decides when).
    /// Its process list is taken at the first check, after AdoptOpenWindows' window list (ScanNames).
    sealed class ScanAsk(ViewManager m, bool byHand) : IRestoreAsk
    {
        readonly ScanNames _names = new(() => Settings.Current.HandsOffApps, HandsOff.Snapshot,
            pid => HandsOff.LookPid(pid, heldPid: 0, maxAgeMs: ExeNameCache.MaxAgeMs));
        public uint Pid(IntPtr h) => Native.GetPid(h);
        public bool Skip(IntPtr h, uint pid) => pid == (uint)Environment.ProcessId || m._attached.Contains(h)
            || m.FindWindowTab(h) != null || m.KeptForMove(h, byHand);
        public ZSeen? SeenFirst(uint pid) => _names.SeenFirst(pid);
        public ZSeen? SeenNow(uint pid) => _names.SeenNow(pid);
        public string? ProcessName(uint pid) => _names.Name(pid, p => HandsOff.ExeName(p, maxAgeMs: ExeNameCache.MaxAgeMs));
        public int Snapshots => _names.Snapshots;
        public bool Visible(IntPtr h) => Native.IsWindowVisible(h);
        public string Class(IntPtr h) => Native.GetClass(h);
        public bool Cloaked(IntPtr h) => Native.IsCloaked(h);
        public string? Exe(IntPtr h) => TabNative.ExePath(h);
        public string Name(IntPtr h) => Native.GetProcessName(h);
        public bool CanJoin(IntPtr h, uint pid, string name) => ViewManager.CanJoin(h, pid, name, minimizedOk: true);
        public string Title(IntPtr h) => Native.GetTitle(h);
        public long Start(uint pid) => Native.GetProcessStartTime(pid);
        public bool Known(IntPtr h) => m._ages.Known(h);
        public long? MadeAt(IntPtr h) => m._ages.MadeAt(h);
    }

    /// A window added to ws (an admin one dropped in again, most often: restore never takes those) that a greyed
    /// tab there waits for: it takes that tab's place and area. Matched as restore's "same window" is, and only
    /// greyed tabs go, never one holding a window. Its saved pop-out place is kept for the next pop-out. False when
    /// none waits for it (the caller adds the tab). wasActive, onScreen: a greyed tab it replaced was the view's
    /// shown tab, and was on show in its window.
    bool TakePlaceholder(Workspace ws, WindowTab tab, out bool wasActive, out bool onScreen)
    {
        wasActive = onScreen = false;
        var me = new WindowIdentity(tab.Hwnd.ToInt64(), tab.Saved.Pid, tab.Saved.ProcessStart, tab.WindowClass);
        var waiting = ws.Tabs.OfType<ClosedTab>()
            .Where(t => t.Window is { } w && new WindowIdentity(w.Hwnd, w.Pid, w.Start, w.Class).Same(me)).ToList();
        if (waiting.Count == 0) return false;
        var host = HostOf(ws);
        wasActive = waiting.Any(t => ShownRules.Shows(ws, t));
        onScreen = waiting.Any(t => ShownRules.HostShows(host, ws, t));
        if (tab.PopRect == null && waiting.Select(t => PopOutRule.FromSaved(t.Window!.Pop).Place).FirstOrDefault(p => p != null) is { } pop)
            tab.PopRect = new PixelRect(pop.X, pop.Y, pop.W, pop.H);
        foreach (var t in waiting) host?.TabRemoving(t);
        ShownRules.Replace(ws, waiting[0], tab); // its area and pane
        foreach (var t in waiting.Skip(1)) ws.Tabs.Remove(t);
        Store.Log($"added window 0x{tab.Hwnd.ToInt64():X} [{tab.Process}] took its greyed tab's place ({waiting.Count})");
        return true;
    }

    /// c's window takes the closed app tab's place in ws, quietly: no view switch, no foreground change. It shows
    /// only if that tab is the one on screen; otherwise it is hidden like any tab not on screen. Nothing asks the
    /// window anything before scan's check (a gone one fails it); RefusalFor lets unknown names through, so the
    /// check runs again after it, and Attach checks the list last.
    bool Adopt(Workspace ws, ClosedTab tab, AppCandidate c, AppMatch how, RestoreScan scan)
    {
        var hwnd = c.Hwnd;
        if (Quitting || !ws.Tabs.Contains(tab) || HostOf(ws) is not { } host) return false;
        if (!scan.MayAdopt(c, () => _attached.Contains(hwnd) || FindWindowTab(hwnd) != null, h => RefusalFor(h) != null)) return false;
        var onScreen = ShownRules.HostShows(host, ws, tab);
        if (Attach(hwnd, host.Handle) is not { } fresh) return false;
        _born.Remove(hwnd);
        if (onScreen) host.TabRemoving(tab);
        ShownRules.Replace(ws, tab, fresh);
        if (!PopOutAgain(ws, fresh, tab.Window?.Pop))
        {
            if (onScreen) ShowRestored(host, ws, fresh, "restore"); // takes the foreground only if Focus has it here already
            if (!onScreen || !host.IsShown) HideWindow(fresh);
        }
        host.SyncStrips(ws); // the replace dropped its strip's selection; PlaceShown, if it ran, synced already
        Store.Log($"app window back in \"{ws.Name}\" ({how}): [{fresh.Process}] \"{fresh.Title}\"");
        return true;
    }

    /// Popped out at the last save (Decision 19, saved: the tab's Pop): t pops out again, where it was, and shows
    /// if its view is on screen (a neighbour takes the content area if it joined as the shown tab), else hides.
    /// False when it wasn't popped out (or can't be: an admin window).
    bool PopOutAgain(Workspace ws, WindowTab t, int[]? saved)
    {
        var (popped, place) = PopOutRule.FromSaved(saved);
        if (!popped || PopOutRule.Refusal(appWindow: true, t.IsEmail, t.GivenBack, t.Saved.ViaHelper) != null) return false;
        t.PoppedOut = true;
        if (place is { } p) t.PopRect = new PixelRect(p.X, p.Y, p.W, p.H);
        if (HostOf(ws) is { IsShown: true } host && host.CurrentView == ws) host.ShowPopped(t, front: false);
        else
        {
            HostOf(ws)?.PoppedHidden(ws, t); // it may have joined as the shown tab of a minimised window
            HideWindow(t);
        }
        return true;
    }

    /// A quietly restored tab, shown where host shows it (ShownRules.ShowWhereShown). When host is behind another
    /// Focus view window (one EnumWindows list, no window asked), the layout takes no keyboard, and the app's own
    /// window goes where StrayRule.AfterBehindRestore says: never over another app, never leaving the keyboard in
    /// a covered window. cause: the restore's own cause when host is in front.
    void ShowRestored(IViewHost host, Workspace ws, TabBase tab, string cause)
    {
        var top = Native.TopDown();
        // On screen (not minimised, review-285 N5): a minimised window over host isn't in front of it.
        var others = AllWindows.Where(v => ((IViewHost)v).IsShown && ((IViewHost)v).Handle != host.Handle).Select(v => ((IViewHost)v).Handle).ToHashSet();
        var front = StrayRule.FrontOver(top, host.Handle, others);
        // Before Focus touches the window (review-285 R1): who had the keyboard then, not what the layout did.
        var fgBefore = Native.GetForegroundWindow();
        ShownRules.ShowWhereShown(host, ws, tab, front == IntPtr.Zero ? cause : StrayRule.RestoreCause(front));
        if (front == IntPtr.Zero || tab is not WindowTab { Released: false, Saved.ViaHelper: false } win || !host.IsShown
            || HandsOff.Look(win.Hwnd, win.Saved.Pid) != ZSeen.Fine) return;
        top = Native.TopDown(); // after the layout
        switch (StrayRule.AfterBehindRestore(true, fgBefore == win.Hwnd, fgBefore != win.Hwnd && FocusHad(fgBefore, host.Handle, others),
                    TabShowRules.Above(top, win.Hwnd, front)))
        {
            case StrayRule.Behind.LiftHost:
                if (HostWindowOf(ws) is { } w && ((IViewHost)w).Handle == host.Handle) w.LiftUnderRestored();
                Store.Log($"restore behind another Focus window: [{win.Process}] has the keyboard, its view window came up under it");
                break;
            case StrayRule.Behind.SinkUnderFront:
                const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2;
                Native.SetWindowPos(win.Hwnd, front, 0, 0, 0, 0,
                    HungRule.PlaceFlags(SWP_NOMOVE | SWP_NOSIZE | Native.SWP_NOACTIVATE, WindowOps.Posting(win.Saved))); // review-290 N3
                Store.Log($"restore behind another Focus window: [{win.Process}] was over it, put under it");
                break;
        }
    }

    /// fg was Focus's (review-285 R2): a Focus view window, or a window held in one (an app in the main window), or a
    /// window owned by either. The owner chain is read as OwnsForeground reads it: it stops at a Hands off window,
    /// which is never asked anything else.
    bool FocusHad(IntPtr fg, IntPtr host, HashSet<IntPtr> views)
    {
        if (fg == IntPtr.Zero) return false;
        uint Held(IntPtr h) => FindWindowTab(h) is { } f ? f.Tab.Saved.Pid : 0;
        return FocusApp.OwnerChain.Owns(fg, h => h == host || views.Contains(h) || FindWindowTab(h) is { Tab.Released: false },
            Native.Owner, h => HandsOff.Look(h, Held(h))) == true;
    }

    /// A closed app tab was clicked (start: false) or its Start pressed: look for its window again (1-2);
    /// with start, run the app (no arguments) and wait for its new window to take this tab's place.
    async void ReopenApp(ClosedTab tab, bool start)
    {
        if (_tabMoves.Watching && IsBrave(tab.App)) { Tell(MoveRunning); return; } // the moved tab's window could be taken for it
        if (AdoptOpenWindows(t => t == tab) > 0 || !start || tab.StartPath is not { } exe) return;
        tab.State = ClosedState.Opening;
        try
        {
            // Before the yield, so no browser tab's move begins meanwhile. From here, windows made are timed
            // (NoteCreatedForRestore): the first one wins.
            _startsWaiting++;
            try
            {
                await Task.Yield(); // after the click that asked for it has finished
                // Read now, with nothing awaited from here to Process.Start: the list may have changed since the click.
                if (RestoreListed.StartRefusal(() => Settings.Current.HandsOffApps, tab.Window?.Exe, tab.App, exe) is { } no)
                {
                    tab.State = ClosedState.Ready;
                    Store.Log($"not started \"{exe}\": Hands off");
                    Tell(no);
                    return;
                }
                var before = TopLevelWindows();
                RefreshWanted();
                uint pid = 0;
                using (var p = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) }))
                    try { pid = p != null ? (uint)p.Id : 0; } catch (InvalidOperationException) { }
                Store.Log($"started {exe} for \"{tab.Title}\"");
                var started = new Started(before, pid);
                var since = Environment.TickCount64;
                var cost = new RestoreCost();
                // Re-checked every poll: the tab may have moved views, been removed, or found its window.
                while (Environment.TickCount64 - since < StartWaitMs && tab.State == ClosedState.Opening && !Quitting
                       && ViewHolding(tab) != null)
                {
                    await Task.Delay(ReopenPollMs);
                    AdoptOpenWindows(t => t == tab, started, cost: cost);
                }
                Store.Log($"start wait \"{Path.GetFileName(exe)}\": {cost}");
            }
            finally
            {
                _startsWaiting--;
                ForgetTimes();
            }
        }
        catch (Exception ex) { Store.Log($"start \"{exe}\": {ex.GetType().Name}: {ex.Message}"); }
        if (tab.State == ClosedState.Opening) tab.State = ClosedState.Ready; // no window came: Start again
    }
}
