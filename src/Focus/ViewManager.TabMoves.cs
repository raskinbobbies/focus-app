using System.Windows;
using System.Windows.Threading;
using FocusApp.Browser;

namespace FocusApp;

/// Decision 21: a Brave tab moved into a view from its right-click menu (docs/BRAVE_EXTENSION.md). The extension
/// puts the tab in a window of its own, and Focus takes that window. TabMoves decides which one; this gathers
/// the windows and joins it hidden, with an auto-sort rule's toast. Focus never comes forward. Nothing calls
/// OnBrowserRequest yet: the pipe comes next. Logged: the request, its result and the move's id. Never a title.
public sealed partial class ViewManager
{
    readonly TabMoves _tabMoves = new();
    const int MovePollMs = 100;
    const string MoveRunning = "A browser tab is being moved. Try again in a moment.";

    /// It may be a moved tab's window: no new-window rule, sort rule or restore takes it (TabMoves.Keeps).
    bool KeptForMove(IntPtr hwnd, bool byHand = false) => _tabMoves.Keeps(hwnd, Native.GetPid, byHand);

    static bool IsBrave(string app) => app.Equals("brave", StringComparison.OrdinalIgnoreCase);

    /// One request, on the UI thread. connection: the pipe connection it came on. browserPid: the browser that
    /// started that connection's relay, as the pipe found it (never from a message).
    internal async Task<byte[]> OnBrowserRequest(BrowserRequest r, long connection, uint browserPid)
    {
        var now = Environment.TickCount64;
        switch (r.Op)
        {
            case BrowserOp.Views when !Quitting:
                return BrowserProtocol.Views(r.Id, Views.Select(v => (v.Id, v.Name, v.Colour)));
            case BrowserOp.Begin:
                var refused = TargetRefusal(r.View);
                var browser = new BrowserProcess(browserPid, BraveStart(browserPid));
                if (refused == MoveError.None && !StillBrave(browser)) refused = MoveError.BrowserRefused;
                string? move = null;
                // New web tab (Decision 15) or a closed tab's Start is waiting for a window of its own.
                if (refused == MoveError.None && (_pendingBrowser != null || _startsWaiting > 0
                        || (move = _tabMoves.Begin(connection, browser, r.View, WindowsOf(browserPid), now)) == null))
                    refused = MoveError.Busy;
                if (move != null) FinishMoveLater(WatchingLate); // before anything can throw: only it ends the claim
                LogMove("begin", move, refused);
                return move != null ? BrowserProtocol.Begun(r.Id, move) : BrowserProtocol.Failed(r.Id, refused);
            case BrowserOp.Complete:
                var error = _tabMoves.Complete(connection, r.Move!, now) is { } m
                    ? await TakeMovedTab(r.Move!, m.Browser, m.View) : MoveError.UnknownMove;
                LogMove("complete", r.Move, error);
                return error == MoveError.None ? BrowserProtocol.Done(r.Id) : BrowserProtocol.Failed(r.Id, error);
            case BrowserOp.Cancel:
                var cancelled = _tabMoves.Cancel(connection, r.Move!, now) ? MoveError.None : MoveError.UnknownMove;
                LogMove("cancel", r.Move, cancelled);
                return cancelled == MoveError.None ? BrowserProtocol.Done(r.Id) : BrowserProtocol.Failed(r.Id, cancelled);
            default:
                return BrowserProtocol.Failed(r.Id, MoveError.Quitting);
        }
    }

    /// The pipe connection closed, on the UI thread.
    internal void OnBrowserGone(long connection) => _tabMoves.Disconnected(connection, Environment.TickCount64);

    /// Eight digits name the move in the log; the whole id would let a reader of the log go on with it.
    static void LogMove(string what, string? move, MoveError result) =>
        Store.Log($"browser move {move?[..8] ?? "-"}: {what}, {(result == MoveError.None ? "ok" : BrowserProtocol.Name(result))}");

    /// Why nothing can join the view (null: a new one, in the main window) right now.
    MoveError TargetRefusal(Guid? view)
    {
        if (Quitting) return MoveError.Quitting;
        var ws = view is { } id ? Views.FirstOrDefault(v => v.Id == id) : null;
        if (view != null && ws == null) return MoveError.ViewGone;
        if (ShowingAll) return MoveError.ShowingAll;
        return (ws != null ? HostWindowOf(ws) : _main) == null ? MoveError.ViewClosed : MoveError.None;
    }

    /// The process is (still) the browser, and one Focus can take windows from. Asked before the tab moves, at
    /// each look and right before the join.
    static bool StillBrave(BrowserProcess b) =>
        SameProcess(b) && TabMoves.IsBrave(HandsOff.ExeName(b.Pid), b.Start, Settings.Current.IsIgnored("brave"), Native.OutranksFocus(b.Pid));

    /// Asked before its windows are read.
    static bool SameProcess(BrowserProcess b) => b.Start != 0 && BraveStart(b.Pid) == b.Start;

    /// The process's start time. 0, and it isn't opened, unless its name (read at most 250 ms ago) is brave.exe and
    /// isn't on the Hands off list: the pid may be another process's by now. A pid reused since that name was read
    /// can't be told, so a small race remains. One name for both checks: a second read could be another process's.
    static long BraveStart(uint pid) =>
        HandsOff.ExeName(pid, ExeNameCache.NewWindowAgeMs) is { } exe && exe.Equals("brave.exe", StringComparison.OrdinalIgnoreCase)
            && !Settings.Current.HandsOffApps.Matches(exe) ? Native.GetProcessStartTime(pid) : 0;

    static IEnumerable<IntPtr> WindowsOf(uint pid) => TopLevelWindows().Where(h => Native.GetPid(h) == pid);

    /// The process's windows that could hold tabs (TabMoves.CouldBeTab).
    IEnumerable<IntPtr> TabWindows(uint pid) => WindowsOf(pid).Where(h => TabMoves.CouldBeTab(Native.GetClass(h),
        _attached.Contains(h), Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero,
        ((long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE)
            & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST)) != 0));

    /// Why Focus can't take the window now, or null. In front: Windows may activate a hidden window's owner, so
    /// hiding it could bring Focus forward. The extension opens it behind.
    string? NotReady(IntPtr h, uint pid) =>
        _attached.Contains(h) || FindWindowTab(h) != null ? "already in a view"
        : h == _dragHwnd ? "being dragged"
        : Native.IsCloaked(h) ? "cloaked (e.g. on another desktop)"
        : IsInFront(h) ? "in front"
        : JoinRefusal(h, pid) ?? RefusalFor(h)?.Why;

    /// h, or a window it owns, is in front, or that can't be told (OwnerChain.InFront: an unknown name is in front or
    /// up its owner chain). Each window is checked against the Hands off list before it's asked for its owner
    /// (Decision 18), without the saved pids, so an unknown name always stops the walk.
    static bool IsInFront(IntPtr h) =>
        FocusApp.OwnerChain.InFront(h, Native.GetForegroundWindow(), Native.Owner, x => HandsOff.Look(x, 0));

    /// Waits until the move is over, whatever became of its connection. Then restore looks once for windows it
    /// left alone meanwhile, if it was watching for them when the move began (scan).
    async void FinishMoveLater(bool scan)
    {
        List<IntPtr>? windows = null;
        try
        {
            while (!_tabMoves.Due(Environment.TickCount64)) await Task.Delay(MovePollMs);
            if (_tabMoves.ToList is { } browser && SameProcess(browser)) windows = TabWindows(browser.Pid).ToList();
        }
        catch (Exception ex) { Store.Log($"browser move end failed: {ex.GetType().Name}"); }
        finally { scan &= _tabMoves.Finish(windows); } // always: no other move can start before it
        try
        {
            if (scan && AdoptOpenWindows() > 0) RefreshWanted();
        }
        catch (Exception ex) { Store.Log($"restore scan after a browser move failed: {ex.GetType().Name}"); }
    }

    /// Finds the moved tab's window and joins it. On failure every window stays where it is and no view is made.
    async Task<MoveError> TakeMovedTab(string move, BrowserProcess browser, Guid? view)
    {
        var taken = false;
        try
        {
            while (true)
            {
                if (TargetRefusal(view) is var gone && gone != MoveError.None) return gone;
                if (!StillBrave(browser)) return MoveError.BrowserRefused;
                var (hwnd, error) = _tabMoves.Look(move,
                    TabWindows(browser.Pid).Select(h => new MoveWindow(h, NotReady(h, browser.Pid))), Environment.TickCount64);
                if (error != MoveError.None) return error;
                if (hwnd != IntPtr.Zero)
                {
                    error = JoinMovedTab(hwnd, browser, view);
                    taken = error == MoveError.None;
                    return error;
                }
                await Task.Delay(MovePollMs); // resumes on the UI thread
            }
        }
        catch (Exception ex) // never from MoveJoin.Run, so nothing was joined
        {
            Store.Log($"browser move {move[..8]} failed: {ex.GetType().Name}");
            return MoveError.JoinFailed;
        }
        finally { _tabMoves.End(move, taken, Environment.TickCount64); }
    }

    /// Joins the window hidden, always as a tab of its own: never AddWindow, which can open the view, log a title
    /// or (#188) put it in a greyed tab's place. Throws only before anything is done.
    MoveError JoinMovedTab(IntPtr hwnd, BrowserProcess browser, Guid? view)
    {
        var target = view is { } id ? Views.First(v => v.Id == id) : null;
        var host = ((IViewHost)(target != null ? HostWindowOf(target) : _main)!).Handle;
        if (!StillBrave(browser) || NotReady(hwnd, browser.Pid) != null) return MoveError.WindowRefused;
        _closing.Remove(hwnd);
        _born.Remove(hwnd);
        var join = new TabJoin(this, hwnd, browser, host, target);
        var result = MoveJoin.Run(join, (step, ex) => Store.Log($"browser move join: {step} failed: {ex.GetType().Name}"));
        if (result == MoveError.None) TellMoved(join.Tab!);
        else if (result == MoveError.Unknown)
            try
            {
                if (_leftJoins.Note(hwnd, FindWindowTab(hwnd) != null, WindowGuard.Find(hwnd)))
                    ForgetLeftJoin(hwnd, LeftLook.Destroyed); // its destroy event may have come during the join
            }
            catch (Exception ex) { Store.Log($"browser move join: noting what it left failed: {ex.GetType().Name}"); }
        return result;
    }

    // Windows a join may still hold: its result was unknown, and no view has its tab. Noted once the join is over.
    // A newer attach has its own record, so it's never taken for the one the join left.
    readonly LeftJoins<AttachedWindow> _leftJoins = new();
    DispatcherTimer? _leftRecheck; // only on while a noted handle needs a recheck

    /// For every window event. If a join left hwnd with no tab and its window is gone, forget it: a stale handle
    /// would count as held, and a stale record could block SaveGivenBack.
    /// Any other handle: one lookup. The rest is apart, as its lambda would be allocated here on every event.
    void ForgetLeftJoin(IntPtr hwnd, LeftLook why)
    {
        if (_leftJoins.Has(hwnd)) LookAtLeftJoin(hwnd, why);
    }

    /// Reads only Focus's own lists, then at most the handle's pid, once: only if no view has its tab and its record
    /// is still the one the join left (LeftJoinGone). Forgetting them asks about no window (RemoveGone), and no
    /// process is ever opened.
    void LookAtLeftJoin(IntPtr hwnd, LeftLook why)
    {
        var record = WindowGuard.Find(hwnd);
        // No hooks: ReleaseAll has begun (at logoff, Quitting is only true after it).
        if (_leftJoins.Forget(hwnd, why, Quitting || _hooks.Count == 0, FindWindowTab(hwnd) != null, record,
                () => Native.GetPid(hwnd) == record!.Pid))
        {
            _attached.Remove(hwnd);
            ForgetReshow(hwnd);
            if (record != null) WindowGuard.RemoveGone(record); // its window is gone: the pid is another's, or none
        }
        else if (why == LeftLook.Destroyed && _leftJoins.Rechecking.Length > 0)
        {
            _leftRecheck ??= new DispatcherTimer(TimeSpan.FromMilliseconds(LeftJoins<AttachedWindow>.RecheckMs),
                DispatcherPriority.Background, (_, _) => RecheckLeftJoins(), Application.Current.Dispatcher);
            _leftRecheck.Start(); // does nothing if it's on
        }
    }

    void RecheckLeftJoins()
    {
        LookAtLeftJoins(_leftJoins.Rechecking, LeftLook.Recheck);
        if (_leftJoins.Rechecking.Length == 0) _leftRecheck?.Stop();
    }

    /// Outside an event, so a throw is caught here: it would take Focus down, or skip the rest.
    void LookAtLeftJoins(IntPtr[] handles, LeftLook why)
    {
        foreach (var h in handles)
            try { ForgetLeftJoin(h, why); }
            catch (Exception ex) { Store.Log($"browser move join: forgetting what it left failed: {ex.GetType().Name}"); }
    }

    sealed class TabJoin(ViewManager m, IntPtr hwnd, BrowserProcess browser, IntPtr host, Workspace? target) : IMoveJoin
    {
        const string Why = "browser move join failed";
        Workspace? _made; // set before it is published, so a handler's throw can't lose it
        public WindowTab? Tab { get; private set; }

        public void Attach() => Tab = m.Attach(hwnd, host);

        public void AddTab()
        {
            if (Tab is not { } tab) return; // Attach threw: there is none to add
            if (target == null) m.Views.Add(_made = m.NewWorkspace($"View {m.Views.Count + 1}"));
            var to = target ?? _made!;
            ShownRules.MovedIn(to, tab); // the Brave extension: the focused pane (PaneChoice)
            to.Tabs.Add(tab);
        }

        public void Hide() { if (Tab is { } tab) m.HideWindow(tab); }

        /// This attach's own guard record, and never another window's or an earlier attach's to another view window.
        AttachedWindow? Record => WindowGuard.Find(hwnd) is { } g && g.Pid == browser.Pid
            && g.ProcessStart == browser.Start && g.Host == host.ToInt64() ? g : null;

        /// The pid first (its record's, if it has one): another app's window isn't asked for its owner.
        bool OwnedByHost => OwnerRules.OwnedBy(Native.GetPid(hwnd), browser.Pid, host,
            () => Native.GetWindow(hwnd, Native.GW_OWNER));

        /// Read in this order, the owner last: a give-back changes it before its record is Settled.
        public bool Held => OwnerRules.JoinHeld(m._attached.Contains(hwnd), Record?.Settled, OwnedByHost);
        /// Released or not: a tab whose window was given back must still be removed.
        public bool InView => Tab is { } tab && m.Views.Any(v => v.Tabs.Contains(tab));
        /// The owner is read last: a window that closes between the two reads isn't visible, but isn't owned either.
        public bool Hidden => Tab is { Released: false } && !Native.IsWindowVisible(hwnd) && OwnedByHost;

        public void GiveBack()
        {
            if (Tab is { Released: false } tab)
                try { if (m.Release(tab) && !Held) return; }
                catch (Exception ex) { Store.Log($"{Why}: give back failed: {ex.GetType().Name}"); }
            // Acts only if Attach noted it and no view has its tab. Not once its release has started: it would drop
            // the record without looking at the owner.
            if (Record is not { Given: true }) m.GiveBackUntabbed(hwnd, Why);
            // Otherwise by its record. It stays, and the window still counts as held, if a give-back threw partway
            // (Release does nothing more then) or the owner is still Focus. A closed window's record goes. If it
            // stays, it goes when the window is destroyed (with its tab, or ForgetLeftJoin).
            if (Record is not { } g || !g.Release()
                || !OwnerRules.JoinRecordDone(g.Settled, () => Native.GetPid(hwnd) == g.Pid, () => OwnedByHost)) return;
            WindowGuard.Remove(g);
            m._attached.Remove(hwnd);
            m.ForgetReshow(hwnd);
        }

        /// Only the tab: its window, handle and guard record are GiveBack's, and may be gone or another's by now.
        public void RemoveTab()
        {
            if (Tab is not { } tab || m.Views.FirstOrDefault(v => v.Tabs.Contains(tab)) is not { } ws) return;
            m.HostOf(ws)?.TabRemoving(tab);
            ws.Tabs.Remove(tab);
        }

        public void DropView() { if (_made != null) m.DropUnusedView(_made); }
    }

    /// Saves and tells the user. The window is in its view already, so a failure here is only logged.
    void TellMoved(WindowTab tab)
    {
        try
        {
            if (FindWindowTab(tab.Hwnd) is not { } f) return;
            Save();
            HostWindowOf(f.Ws)?.TabJoinedHidden(f.Ws);
            ToldAdded(tab, f.Ws, null);
        }
        catch (Exception ex) { Store.Log($"browser move joined, but telling failed: {ex.GetType().Name}"); }
    }
}

public partial class ViewWindow
{
    /// A tab joined ws hidden. If ws is on screen and was empty, its hint goes; no tab is selected or shown.
    internal void TabJoinedHidden(Workspace ws) { if (ws == _ws) UpdateEmpty(); }
}
