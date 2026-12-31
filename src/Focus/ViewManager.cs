using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FocusApp.Tasks;
using FocusApp.Updates;
using Microsoft.Web.WebView2.Core;

namespace FocusApp;

/// The window that shows a view's tabs and owns its app windows (a ViewWindow): the shared main window
/// for every view not popped out, else the view's own window. It shows one view at a time (CurrentView).
public interface IViewHost
{
    /// The owner given to attached windows.
    IntPtr Handle { get; }
    bool IsMinimized { get; }
    /// Visible and not minimized: its active tab may be on screen.
    bool IsShown { get; }
    Workspace? CurrentView { get; }
    TabBase? ActiveTab { get; }
    /// A tab is about to leave its view's tab list: stop treating it as the active tab.
    void TabRemoving(TabBase tab);
    /// Show a tab that is already in this view. cause: why, for debug.log.
    void ShowTab(Workspace ws, TabBase tab, string cause);
    /// Lay out every pane's shown window again (a tab of another pane changed; ShownRules.ShowWhereShown).
    void PlaceShown();
    /// ws's tabs changed with no tab shown or picked (a tab replaced in place, or moved in): if this host shows ws, each
    /// pane strip selects its pane's shown tab again. Focus's own controls only.
    void SyncStrips(Workspace ws);
    /// A window was just added to ws (and made its active tab): show it and bring the host to the front.
    void ShowAdded(Workspace ws, WindowTab tab, string cause);
    /// The window is gone (destroyed, or hidden after the red ✕): drop its tab and show a neighbour.
    void TabGone(Workspace ws, TabBase tab);
    /// A window finished a move or resize that wasn't a drop on the strip.
    void WindowMoved(IntPtr hwnd);
    /// Show a popped-out tab's window where it was (Decision 19); front: and bring it to the front.
    void ShowPopped(WindowTab tab, bool front);
    /// tab of ws popped out again while ws isn't on screen here: it stops being the shown tab, not shown.
    void PoppedHidden(Workspace ws, WindowTab tab);
    /// ws's windows were re-attached after a cancelled logoff; wasActive was the host's active tab before.
    void Reattached(Workspace ws, TabBase? wasActive, WindowTab? newActive);
}

/// App-level state, one per process: the views, which windows are attached, the WinEvent hooks,
/// drag tracking and the drop strip, logoff handling and the shared WebView2 environment.
public sealed partial class ViewManager
{
    public ObservableCollection<Workspace> Views { get; } = new();
    readonly HashSet<IntPtr> _attached = new();
    // Windows the red ✕ asked to close, with when (Environment.TickCount64). If one hides soon after
    // (apps that close to the tray), its tab goes. A cancelled "save?" never clears the entry, so it
    // only counts for ClosePendingMs; a later hide must not be taken for the close.
    readonly Dictionary<IntPtr, long> _closing = new();
    const long ClosePendingMs = 3000;
    DropStrip _strip = null!;
    readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    // The shared main window (Decision 6): it shows one view at a time and owns the app windows of
    // every view not popped out, shown or not. ✕ only hides it, so those are never orphaned; it's
    // destroyed only on Quit (or a logoff), after they are given back.
    ViewWindow? _main;
    // Popped-out views' own windows, made on Pop out or the first time one is opened. Also only hidden
    // on ✕; one is destroyed on Delete, Pop back in or Quit.
    readonly Dictionary<Workspace, ViewWindow> _popped = new();
    Workspace? _lastFocused;
    // Views by when their window was last activated, most recent first (for "the previously used view").
    readonly List<Workspace> _recent = new();
    bool _quitting;
    // Close-all detection (Decision 10): a ✕ that comes within CloseAllGap of the previous ✕-hide finishing
    // (the taskbar's "Close all windows" closes each window in turn, back to back) joins its batch.
    static readonly TimeSpan CloseAllGap = TimeSpan.FromSeconds(1);
    DateTime _lastCloseDone = DateTime.MinValue;
    readonly List<Workspace> _closeBatch = new();
    Tray? _tray;
    Task<CoreWebView2Environment>? _env;
    // Hidden top-level window that receives WM_ENDSESSION (message-only windows don't get it).
    HwndSource? _sessionWindow;
    readonly GitHubReleaseUpdater _updateClient;
    readonly CancellationTokenSource _updateCts = new();
    string? _notifiedUpdateTag;
    internal UpdateService Updates { get; }

    // Window-event hooks. The delegate must stay referenced or the GC collects it.
    readonly Native.WinEventProc _onWinEvent;
    readonly List<IntPtr> _hooks = new();

    // Drag tracking: only runs between a window's move-start and move-end, so idle CPU is zero.
    IntPtr _dragHwnd;
    Native.POINT _dragStartCursor;
    bool _stripShown;
    // An app moving its own window (no system move loop): ends when the button is released.
    readonly ManualDrag _manual = new() { Log = Store.Log };
    bool _manualDrag;
    long _buttonUpAt; // when the button was released on a manual drag (0 = still held)
    Native.POINT _buttonUpCursor; // where: the drop target, even if the app keeps the capture a while
    const int CaptureWaitMs = 500;

    /// A view was added or removed, renamed, recoloured, or its tab count changed. For UI that
    /// lists the views outside a view window (the tray, the quick switcher).
    public event Action? ViewsChanged;
    /// Another window came to the front (EVENT_SYSTEM_FOREGROUND): view windows put their overlays back on top.
    public event Action<IntPtr>? ForegroundChanged;

    /// hwnd is still the window in front, for a ForegroundChanged handler that runs later (BeginInvoke). Only
    /// compares: no call takes the handle.
    public bool InFront(IntPtr hwnd) => Native.GetForegroundWindow() == hwnd;

    public ViewManager()
    {
        _onWinEvent = OnWinEvent;
        _updateClient = new GitHubReleaseUpdater();
        Updates = new UpdateService(
            _updateClient,
            AppVersion.Current(),
            ApplyUpdateAndQuit,
            action => Application.Current?.Dispatcher.BeginInvoke(action));
        HelperClient.Barred = HandsOff.Window; // never named to the admin helper (Decision 18)
        Settings.Current.HandsOffApps.Changed += () => Application.Current?.Dispatcher.BeginInvoke(() => GiveBackHandsOff());
        _dragTimer.Tick += (_, _) => DragTick();
        _manual.Started += BeginManualDrag;
        WindowGuard.ClearFinished = RecropWhenCleared;
        OfficeDocs.MultiWorkbookClosing += OnOfficeMultiWorkbookClose;
        Views.CollectionChanged += (_, e) =>
        {
            foreach (var w in e.OldItems?.Cast<Workspace>() ?? []) { w.PropertyChanged -= ViewChanged; w.Tabs.CollectionChanged -= ViewTabsChanged; }
            foreach (var w in e.NewItems?.Cast<Workspace>() ?? []) { w.PropertyChanged += ViewChanged; w.Tabs.CollectionChanged += ViewTabsChanged; }
            if (e.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove
                or System.Collections.Specialized.NotifyCollectionChangedAction.Reset
                or System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
                PruneTabHistory();
            if (e.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove
                or System.Collections.Specialized.NotifyCollectionChangedAction.Reset
                or System.Collections.Specialized.NotifyCollectionChangedAction.Replace
                or System.Collections.Specialized.NotifyCollectionChangedAction.Move
                || e.NewItems?.Cast<Workspace>().Any(v => v.Tabs.Any(t => t.GlobalPin)) == true)
                NotifyGlobalPinsChanged();
            ViewsChanged?.Invoke();
        };
        // A view added or closed mid-drag: the strip must never offer a deleted view.
        ViewsChanged += () =>
        {
            if (!_stripShown) return;
            Native.GetCursorPos(out var p);
            _strip.ShowAt(Views, p);
        };
    }

    void ViewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Workspace.Name) or nameof(Workspace.Colour) or nameof(Workspace.TabCount))
            ViewsChanged?.Invoke();
        if (e.PropertyName == nameof(Workspace.TabCount)) PruneTabHistory();
        if (e.PropertyName is nameof(Workspace.Name) or nameof(Workspace.Colour))
        {
            if (sender is Workspace ws) CategoryChanged(ws);
            HistoryChanged?.Invoke();
            if (sender is Workspace w && w.Tabs.Any(t => t.GlobalPin)) NotifyGlobalPinsChanged();
        }
    }

    void ViewTabsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset
            || e.OldItems?.OfType<TabBase>().Any(t => t.GlobalPin) == true
            || e.NewItems?.OfType<TabBase>().Any(t => t.GlobalPin) == true)
            NotifyGlobalPinsChanged();
    }

    /// The WebView2 environment every web tab shares. May be faulted (no runtime, a broken install).
    public Task<CoreWebView2Environment> WebEnvironment => _env!;

    /// False when no WebView2 Runtime is installed: new web tabs then open in the default browser.
    public bool WebRuntimeAvailable { get; private set; } = true;

    Task<CoreWebView2Environment> CreateWebEnvironment()
    {
        try
        {
            var opts = new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = true };
            var env = CoreWebView2Environment.CreateAsync(null, Store.WebDataDir, opts);
            // Observed here (and logged once), so a failure is never an unobserved task exception.
            env.ContinueWith(t => Store.Log($"web environment failed: {t.Exception?.GetBaseException().Message}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return env;
        }
        catch (Exception ex)
        {
            Store.Log($"web environment failed: {ex.GetType().Name}: {ex.Message}");
            return Task.FromException<CoreWebView2Environment>(ex);
        }
    }

    /// A web page couldn't get the environment: try a fresh one next time (the runtime may have been
    /// installed or repaired since).
    public void RetryWebEnvironment()
    {
        if (_env is { IsFaulted: true }) _env = CreateWebEnvironment();
    }

    /// dead's browser process exited: later pages start in a new environment. Every page of dead
    /// reports the exit; only the first replaces it.
    public void RenewWebEnvironment(CoreWebView2Environment dead)
    {
        if (_env is { IsCompletedSuccessfully: true } t && t.Result == dead) _env = CreateWebEnvironment();
    }

    /// The main window's placement (Decision 10), shared by its views; saved with them.
    public ViewPlacement? MainPlacement { get; set; }

    /// ws is on screen in a visible window: the main window showing it, or its own popped-out window.
    public bool IsShowing(Workspace ws) => HostWindowOf(ws) is { IsVisible: true } w && w.View == ws;

    IEnumerable<ViewWindow> AllWindows => _main == null ? _popped.Values : _popped.Values.Append(_main);

    /// Every view window, for a tab drag onto another window's pane (ViewWindow.PaneDrag.cs).
    public IEnumerable<ViewWindow> ViewWindows => AllWindows;

    /// The window hosting ws: its own if popped out, else the main window (null before it exists).
    public ViewWindow? HostWindowOf(Workspace ws) => ws.PoppedOut ? _popped.GetValueOrDefault(ws) : _main;

    (bool Ok, string? Error) ApplyUpdateAndQuit(string stagedDir)
    {
        if (!UpdateApplier.LaunchAndPrepareQuit(stagedDir, out var error))
            return (false, error);
        Native.AllowSetForegroundWindow(Native.ASFW_ANY);
        Application.Current?.Dispatcher.BeginInvoke(Quit);
        return (true, null);
    }

    void StartUpdateCheck()
    {
        var ct = _updateCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(UpdateCheckPolicy.InitialDelay, ct).ConfigureAwait(false);
                await RunPeriodicUpdateCheckAsync(ct).ConfigureAwait(false);
                using var timer = new PeriodicTimer(UpdateCheckPolicy.CheckInterval);
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    await RunPeriodicUpdateCheckAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    async Task RunPeriodicUpdateCheckAsync(CancellationToken ct)
    {
        if (!Settings.Current.CheckForUpdates) return;
        try
        {
            var res = await Updates.CheckAsync(quiet: true, ct).ConfigureAwait(false);
            if (res?.Status == UpdateCheckStatus.UpdateAvailable && res.Release is { } rel && !ct.IsCancellationRequested)
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (Quitting || _hotkeys?.IsQuietInFront() == true) return;
                    if (!UpdateCheckPolicy.ShouldNotifyToast(_notifiedUpdateTag, rel.Tag)) return;
                    _notifiedUpdateTag = rel.Tag;
                    TellWith($"Focus {rel.Tag} is available.", "Update",
                        () => SettingsWindow.Open(FrontWindow, this, page: SettingsIndex.UpdatesPage));
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Store.Log($"[updates] periodic check failed: {ex.Message}"); }
    }

    /// The hidden window every web page is born in (see WebKeeper). Closed only when Focus ends.
    public WebKeeper Keeper => _keeper!;
    WebKeeper? _keeper;

    /// Move a web tab's live page from one view window to another with no reload (for 2g and pop out /
    /// pop back in). The caller moves the tab between the views' tab lists first.
    public static void MoveWebView(WebTab tab, ViewWindow from, ViewWindow to)
    {
        from.DetachWeb(tab);
        to.AttachWeb(tab);
    }

    /// settings.json was held at start (a scan at logon, say): tried every 5 s for 2 minutes, not only at the next
    /// change, so the user's Hands off and ignore lists apply this run.
    static void RetrySettingsRead()
    {
        var left = 24;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            if (Settings.Current.RetryRead() || --left == 0) timer.Stop();
        };
        timer.Start();
    }

    /// Called once at startup. Restores crash orphans, hooks window events, loads the views, reopens
    /// every popped-out view that was open at quit and opens the main window on the last-used view (Decision 10).
    /// Hidden (--startup, Start with Windows): no window yet; the first Open or ShowLast opens them.
    public void Start(bool hidden = false)
    {
        _strip = new DropStrip();
        HookHelper();
        TaskbarButtons.Warm(); // its COM object made early, off the UI thread, before any give-back
        WindowGuard.RestoreOrphans();
        Efficiency.RestoreOrphans(); // processes a crashed or killed run left in efficiency mode

        try { WebRuntimeAvailable = !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch (Exception ex)
        {
            WebRuntimeAvailable = false;
            Store.Log($"no WebView2 runtime ({ex.GetType().Name}): new web tabs open in the default browser");
        }
        _env = CreateWebEnvironment();
        _keeper = new WebKeeper();
        _keeper.Prepare();

        InstallHooks();
        _ages.ListOpen(TopLevelWindows); // straight after: no window event may be handled in between

        // A saved file that couldn't be read isn't written over: said once per file (Store, Settings).
        Store.NotSaving += text => Application.Current?.Dispatcher.BeginInvoke(() => Tell(text));
        WindowGuard.Notice = text => Application.Current?.Dispatcher.BeginInvoke(() => Tell(text));
        var (list, active, main, fromFile) = Store.Load();
        MainPlacement = main;
        // Only load views that were actually saved in workspaces.json: a fresh start or a 0-view save
        // opens cleanly to the "No views yet" empty state without auto-creating a default view.
        if (fromFile)
        {
            foreach (var ws in list) Views.Add(ws);
            EnforceGlobalPinCap();
            Settings.Current.ForgetViewsExcept(Views.Select(w => w.Id));
        }
        StartOutlook(); // after the views are loaded: each one gets its category
        if (Settings.Current.Unread) RetrySettingsRead();

        // WPF doesn't raise Closing on logoff/shutdown, so save and give windows back here too.
        // SessionEnding fires at the query stage, and the logoff can still be cancelled; the released
        // tabs stay in their views so WM_ENDSESSION(FALSE) can put the windows back where they were.
        Application.Current.SessionEnding += (_, _) =>
        {
            Store.Log("logoff: start");
            // As in Quit: nothing before ReleaseAll may stop it running.
            try
            {
                OfficeDocs.RefreshNow(Views.SelectMany(v => v.Tabs.OfType<WindowTab>()), 1000); // a Save As just before logoff
                Store.Quitting();
                SaveNow();
            }
            catch (Exception ex) { Store.Log($"logoff: save failed, giving windows back anyway: {ex}"); }
            ReleaseAll("logoff");
            _sessionReleased = true;
            StopOverlay();
            StopTaskPipe();
        };
        const int WS_POPUP = unchecked((int)0x80000000), WS_EX_TOOLWINDOW = 0x80;
        _sessionWindow = new HwndSource(new HwndSourceParameters("Focus session")
        {
            WindowStyle = WS_POPUP, ExtendedWindowStyle = WS_EX_TOOLWINDOW, Width = 0, Height = 0,
        });
        _sessionWindow.AddHook(SessionProc);

        // Removed on Quit, and on any other shutdown (WPF shuts down at logoff unless it's cancelled).
        _tray = new Tray(this);
        // No flush on a crash (review-291 S1): the exception may have struck mid-change, so the file keeps the last
        // finished state, at most SaveDebounce.MaxWaitMs old, rather than a half-done one.
        Application.Current.Exit += (_, _) => { FlushSave(); Efficiency.RestoreAll("Focus exits"); _tray?.Dispose(); StopOutlook(); };
        StartHotkeys();
        StartOverview();
        StartEfficiency();
        StartOverlay();
        StartTaskPipe();
        StartUpdateCheck();

        _lastFocused = active;
        // App windows that show soon after start (an app restoring its session) can take their closed tabs.
        // Not for a hidden start: no view window can own them yet, and the first open matches once.
        if (!hidden) StartWatchingLate();
        if (hidden) _startWindowsPending = true;
        else OpenStartWindows();
    }

    // Set by a hidden start until the windows a normal start opens have been opened.
    bool _startWindowsPending;

    /// Every popped-out view that was open at quit, then the main window on the last-used view it hosts
    /// (last, so it's in front). With no views at all, opens the main window in its "No views yet" empty state.
    void OpenStartWindows()
    {
        _startWindowsPending = false;
        if (Views.Count == 0)
        {
            OpenEmptyMain();
            Application.Current.Dispatcher.BeginInvoke(() => OfferHiddenAdminOrphans(), DispatcherPriority.Background);
            return;
        }
        var active = _lastFocused;
        _restoringStartup = true;
        try
        {
            // A parked view stays asleep (Decision 17): its tabs reopen only when it is opened.
            foreach (var ws in Views.Where(w => w.PoppedOut && w.IsOpen && !w.Parked).ToList()) Open(ws);
            var first = active is { PoppedOut: false, Parked: false } ? active : Views.FirstOrDefault(w => !w.PoppedOut && !w.Parked);
            if (first != null) Open(first);
            else if (_popped.Count == 0 && Views.Count > 0) Open(Views.FirstOrDefault(w => !w.Parked) ?? active ?? Views[0]); // every view popped out and closed: show one
        }
        finally { _restoringStartup = false; }
        if (FrontWindow is { View: { } startWs } && ((IViewHost)FrontWindow).ActiveTab is { } startTab)
            RecordTabVisit(startWs, startTab);
        // App windows still open from before go back into their views, once the view windows have loaded.
        Application.Current.Dispatcher.BeginInvoke(() => { AdoptOpenWindows(); OfferHiddenAdminOrphans(); }, DispatcherPriority.Background);
    }

    /// Show the shared main window unbound in its "No views yet" empty state, creating it if needed.
    ViewWindow? OpenEmptyMain()
    {
        if (Quitting) return null;
        _startWindowsPending = false;
        var w = _main ??= new ViewWindow(this, null, shared: true);
        if (w.View != null) w.Unbind();
        w.EnterCompactEmpty();
        w.ShowView(place: false);
        return w;
    }

    /// True once Quit (or a logoff) has given the windows back: view windows may really close.
    public bool Quitting => _quitting || _sessionReleased;

    /// Show a view and bring its window to the front: the main window switches to it, or a popped-out
    /// view's own window opens. Makes the window the first time. Null once Quit or a logoff has given
    /// the windows back: no window may take tabs then.
    /// cause: why, for debug.log, when it isn't just to see the view.
    /// positionActive false: the caller selects a tab next (ShowAdded), so the window's current tab isn't placed first.
    public ViewWindow? Open(Workspace ws, string? cause = null, bool positionActive = true)
    {
        // A deleted view (e.g. picked on the drop strip just before it auto-closed) gets no window:
        // it would never be saved, and windows attached to it would never be given back.
        if (Quitting || !Views.Contains(ws)) return null;
        var keepPlacedBySwitch = !positionActive;
        if (ws.Parked) Unpark(ws); // Decision 17: opening a parked view in any way resumes it
        // After a hidden start, the first view shown brings back the rest of a normal start's windows.
        if (_startWindowsPending) OpenStartWindows();
        ViewWindow w;
        if (ws.PoppedOut)
        {
            if (!_popped.TryGetValue(ws, out w!)) _popped[ws] = w = new ViewWindow(this, ws, shared: false);
            ws.IsOpen = true;
        }
        else
        {
            w = _main ??= new ViewWindow(this, ws, shared: true);
            if (w.View != ws)
            {
                var wasShown = ((IViewHost)w).IsShown;
                using (_tabHistory.BeginNavigating())
                    if (wasShown) w.PrepareForSwitch();
                w.SwitchTo(ws, cause);
                // SwitchTo already placed and foregrounded the active tab on a visible host.
                if (wasShown) positionActive = false;
            }
        }
        w.ShowView(positionActive);
        EndShowAll(); // Show all windows ends on picking a view: the others' windows hide again
        // A popped-out view's window made just now can take its windows.
        if (WatchingLate) Application.Current.Dispatcher.BeginInvoke(() => AdoptOpenWindows(), DispatcherPriority.Background);
        Focused(ws); // Activated doesn't fire again when the main window was already in front
        Save();
        if (!keepPlacedBySwitch) w.ClearPlacedBySwitch();
        HideStrays("view switch");
        return w;
    }

    /// Pop out (Decision 6): ws gets its own window at its saved placement (or just off the main
    /// window's) and its tabs move there: app windows are re-owned by it, pages move live. The main
    /// window shows the most recent other view it hosts, or hides when it hosts none.
    public void PopOut(Workspace ws)
    {
        if (Quitting || !Views.Contains(ws) || ws.PoppedOut || _main is not { } main || AdminCantMove(ws.Tabs, "pop out")) return;
        MoveChecked(ws.Tabs, "pop out", manual: true, () => PopOutNow(ws, main));
    }

    void PopOutNow(Workspace ws, ViewWindow main)
    {
        if (main.View == ws)
        {
            if (main.IsVisible) main.SavePlacement();
            main.Unbind();
        }
        ws.Placement ??= MainPlacement is { Bounds: { } b } m
            ? m with { Bounds = b with { X = b.X + 40, Y = b.Y + 40 }, Maximized = false } : null;
        ws.PoppedOut = true; // before any show: HostWindowOf(ws) is its own window from here on
        ws.IsOpen = true;
        var w = _popped[ws] = new ViewWindow(this, ws, shared: false);
        w.EnsureHandle(); // places it; the owner handle must exist before the windows move
        MoveTabs(ws, main, w);
        if (main.View == null && NextShared(ws) is { } next)
            using (_tabHistory.BeginNavigating()) main.SwitchTo(next);
        Open(ws);
        if (main.View == null) HideMainIfOtherVisible(main, "pop out left no docked view");
        if (!main.IsVisible) main.HandToastTo(w); // a pending Undo stays reachable
    }

    /// Pop back in: ws's tabs move into the main window, which shows it; its own window is destroyed.
    public void PopIn(Workspace ws)
    {
        if (Quitting || !Views.Contains(ws) || !ws.PoppedOut || !_popped.TryGetValue(ws, out var w)) return;
        if (AdminCantMove(ws.Tabs, "pop back in")) return; // its window would be destroyed while it still owns them
        MoveChecked(ws.Tabs, "pop back in", manual: true, () => PopInNow(ws, w));
    }

    void PopInNow(Workspace ws, ViewWindow w)
    {
        if (w.IsVisible) w.SavePlacement(); // where it reopens if popped out again
        w.Unbind();
        ws.PoppedOut = false;
        ws.IsOpen = false;
        var main = _main ??= new ViewWindow(this, ws, shared: true);
        main.EnsureHandle();
        MoveTabs(ws, w, main);
        Open(ws); // first: the view is never without a window, and its app window is placed at once; saves
        w.HandToastTo(main); // a pending Undo isn't destroyed with the window
        DestroyPopped(ws, w); // owns none of them now
    }

    /// Move ws's tabs to another window: the new one owns its app windows (recorded first, for a crash
    /// restore) and takes its live pages. Pages still starting go to it when ready (ShowWeb).
    static void MoveTabs(Workspace ws, ViewWindow from, ViewWindow to)
    {
        var handle = ((IViewHost)to).Handle;
        foreach (var t in ws.Tabs)
        {
            if (t is WindowTab { Released: false } win) win.Rehost(handle);
            else if (t is WebTab web && web.HostWindow == from)
            {
                from.DetachWeb(web);
                to.AttachWeb(web, select: false);
            }
        }
    }

    /// The window that hosts ws, made (not shown) if it has none yet this run, so its handle can own
    /// windows moved into ws. A view that isn't on screen keeps its window hidden until it's opened.
    ViewWindow EnsureHost(Workspace ws)
    {
        if (HostWindowOf(ws) is { } w) return w;
        w = ws.PoppedOut ? _popped[ws] = new ViewWindow(this, ws, shared: false) : _main = new ViewWindow(this, ws, shared: true);
        w.EnsureHandle();
        return w;
    }

    /// Move to view (2g): the tab leaves from and goes to the end of to's tabs. An app window is re-owned
    /// by to's host (recorded first, for a crash restore); a page moves live. On screen if to is showing
    /// (and then its active tab), else hidden or frozen. If from is left empty, it auto-closes (Decision 9);
    /// its Undo doesn't bring the tab back. The caller has checked every window it moves (MoveChecked).
    void MoveTab(TabBase tab, Workspace from, Workspace to)
    {
        if (from == to || !Views.Contains(to) || !CanMove(tab, from) || HostWindowOf(from) is not { } source) return;
        if (HostWindowOf(to) != source && AdminCantMove([tab], "move to view")) return; // same window: no owner change
        var target = EnsureHost(to);
        // Bound and visible: it becomes to's active tab. Minimized too: then it stays hidden or frozen
        // until the window is restored (Resume shows the active tab).
        var showing = IsShowing(to);
        var shown = showing && ((IViewHost)target).IsShown;
        switch (tab)
        {
            case WindowTab win:
                win.Rehost(((IViewHost)target).Handle); // before it leaves: the source never sees it as its own
                _closing.Remove(win.Hwnd);
                ((IViewHost)source).TabGone(from, win);
                ShownRules.MovedIn(to, win); // after TabGone: the source picks a neighbour in the pane it left
                to.Tabs.Add(win);
                if (to.ShowTitleBars) win.Saved.ClearCrop(); // the target's PositionActiveWindow crops if it hides them
                if (showing) ((IViewHost)target).ShowTab(to, win, "moved here");
                if (win.IsEmail) TagEmail(to, win, from); // the category moves with it
                if (!shown) HideWindow(win);
                break;
            case ClosedTab closed:
                ((IViewHost)source).TabGone(from, closed);
                ShownRules.MovedIn(to, closed);
                to.Tabs.Add(closed);
                if (closed.IsEmail) MoveClosedEmail(closed, from, to);
                ((IViewHost)target).SyncStrips(to);
                break;
            case WebTab web:
                if (web.HostWindow is { } page) page.DetachWeb(web); // the window the page is in, not the keeper
                ((IViewHost)source).TabGone(from, web);
                ShownRules.MovedIn(to, web);
                to.Tabs.Add(web);
                target.AttachWeb(web, select: showing);
                if (!shown) _ = ViewWindow.FreezeWeb(web);
                break;
        }
        Store.Log($"moved a tab from \"{from.Name}\" to \"{to.Name}\"");
        if (from.Tabs.Count == 0) Focused(to); // the view to stay in front if from auto-closes
        Save();
        TabLeft(from); // no URL: Undo must not bring a copy of a moved page back
        // The emptied source auto-closes (queued above, so it runs first); then a popped-out target comes
        // forward rather than whichever docked view the main window switched to.
        if (from.Tabs.Count == 0 && to.PoppedOut)
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (!Views.Contains(from) && Views.Contains(to)) Open(to);
            }, DispatcherPriority.Background);
    }

    /// Move to view on several tabs: each goes as MoveTab moves it. Admin windows that can't change view window
    /// (no helper) stay, told once. If any other fails its check, none moves.
    /// allowed: runs once the check has passed, just before the first tab moves (a pane drop focuses its pane there).
    public void MoveTabs(IReadOnlyList<TabBase> tabs, Workspace from, Workspace to, Action? allowed = null)
    {
        if (from == to || !Views.Contains(to) || HostWindowOf(from) is not { } source) return;
        var moving = tabs.Where(t => CanMove(t, from)).ToList();
        if (HostWindowOf(to) != source && AdminCantMove(moving, "move to view"))
            moving = moving.Where(t => t is not WindowTab { Saved.ViaHelper: true }).ToList();
        MoveChecked(moving, "move to view", manual: true, () =>
        {
            if (moving.Count > 0) allowed?.Invoke();
            foreach (var t in moving) MoveTab(t, from, to);
        });
    }

    /// Move to view ▸ New view: a new view takes the tabs (in order) and the main window switches to it.
    public ViewWindow? MoveTabsToNewView(IReadOnlyList<TabBase> tabs, Workspace from)
    {
        var moving = tabs.Where(t => CanMove(t, from)).ToList();
        if (HostWindowOf(from) != _main && AdminCantMove(moving, "move to a new view")) moving = moving.Where(t => t is not WindowTab { Saved.ViaHelper: true }).ToList();
        if (moving.Count == 0 || HostWindowOf(from) == null) return null; // never an empty new view
        ViewWindow? opened = null;
        MoveChecked(moving, "move to a new view", manual: true, () =>
        {
            var ws = AddWorkspace($"View {Views.Count + 1}");
            foreach (var t in moving) MoveTab(t, from, ws);
            opened = Open(ws);
        });
        return opened;
    }

    /// Runs change, which re-owns tabs' app windows, if each is still the one Focus holds (MoveGate). False: one
    /// failed its check, so nothing was changed. That never means it's gone. manual: you asked for the move, so
    /// you're told. Otherwise it's only logged.
    bool MoveChecked(IEnumerable<TabBase> tabs, string what, bool manual, Action change)
    {
        if (MoveGate.Run(tabs.OfType<WindowTab>(), t => (t.Released, t.GivenBack), CheckMove, change) is not { } no) return true;
        Store.Log($"{what}: refused, nothing moved: 0x{no.Window.Hwnd.ToInt64():X} [{no.Window.Process}] {no.Why}");
        // Not a toast: it resizes the content area, so Focus would place the shown window, which may be this one.
        if (manual) _tray?.Hint(MoveCheck.Message(no.Why, no.Window.Process, Settings.Current.HandsOffApps));
        return false;
    }

    static MoveSeen CheckMove(WindowTab t) => MoveReads.Check(t.Hwnd, t.Saved.Pid, t.Saved.ProcessStart);

    /// Runs add, which puts hwnd in target (null: a new view). If that moves a live tab from another view, its
    /// window is checked first. False only if that check fails (MoveChecked).
    bool AddChecked(IntPtr hwnd, Workspace? target, bool manual, Action add)
    {
        if (FindWindowTab(hwnd) is not { Tab.Released: false } found || found.Ws == target) { add(); return true; }
        const string what = "join another view";
        // Into another view window, an admin window needs the helper to change owner (as Move to view).
        if (HostWindowOf(found.Ws) is { } old && old != (target == null ? _main : HostWindowOf(target))
            && AdminCantMove([found.Tab], what)) return true;
        return MoveChecked([found.Tab], what, manual, add);
    }

    /// Only the admin helper can re-own an admin window: with none running, tabs holding one can't move to
    /// another view window (told, with Restart helper).
    bool AdminCantMove(IEnumerable<TabBase> tabs, string what)
    {
        var windows = tabs.OfType<WindowTab>().Select(t => (t.Released, t.Saved.ViaHelper));
        if (!OwnerRules.MoveBlocked(AdminHelper.Client != null, windows)) return false;
        Store.Log($"{what}: refused, an admin window can't move while the helper isn't running");
        TellRestart("The admin helper isn't running, so Focus can't move admin windows.");
        return true;
    }

    /// tab is still in from (its window may have closed while the menu was open) and can leave it.
    bool CanMove(TabBase tab, Workspace from) =>
        !Quitting && Views.Contains(from) && from.Tabs.Contains(tab) && tab is not WindowTab { Released: true };

    /// The view the main window shows next when ws leaves it: the most recent other docked view.
    Workspace? NextShared(Workspace ws) =>
        _recent.FirstOrDefault(v => v != ws && Views.Contains(v) && !v.PoppedOut && !v.Parked)
        ?? Views.FirstOrDefault(v => v != ws && !v.PoppedOut && !v.Parked);

    public void Focused(Workspace ws, bool recordVisit = true)
    {
        _lastFocused = ws;
        var moved = _recent.Count == 0 || _recent[0] != ws;
        _recent.Remove(ws);
        _recent.Insert(0, ws);
        if (moved) RecentChanged?.Invoke();
        if (recordVisit && HostWindowOf(ws) is IViewHost { ActiveTab: { } tab } && ws.Tabs.Contains(tab))
            RecordTabVisit(ws, tab);
    }

    bool HasOtherVisibleWindow(ViewWindow exclude) => AllWindows.Any(v => v != exclude && v.IsVisible);

    /// Hide an unbound shared main window only when another Focus view window is visible on the taskbar;
    /// otherwise keep main visible/minimized so Focus never disappears from the taskbar.
    void HideMainIfOtherVisible(ViewWindow main, string reason, bool keepToast = false)
    {
        if (TaskbarRules.ShouldHideMainWhenUnbound(HasOtherVisibleWindow(main)))
        {
            if (keepToast) KeepToast(main);
            main.HideView(reason);
        }
        else
        {
            Store.Log($"view window (main) kept on taskbar ({reason}): no other Focus window is visible");
        }
    }

    /// Ensures the shared main window is visible (minimized) on the taskbar before hiding or destroying
    /// the last visible popped-out window so Focus never disappears from the Windows taskbar.
    void EnsureMainOnTaskbarMinimized(string reason)
    {
        if (Quitting) return;
        var main = _main ??= new ViewWindow(this, null, shared: true);
        if (!main.IsVisible) main.ShowMinimizedOnTaskbar(reason);
    }

    /// The main window's ✕ minimizes to the taskbar so Focus stays reachable there; a popped-out view's ✕
    /// hides it to the tray (Decision 5). Only the tray's Quit ends Focus.
    public void CloseView(ViewWindow w)
    {
        var batch = w.IsVisible && DateTime.UtcNow - _lastCloseDone < CloseAllGap;
        if (!batch) _closeBatch.Clear();
        if (TaskbarRules.CloseAction(w.Shared) == MainCloseAction.Minimize)
        {
            ClearPendingCloses(w);
            w.MinimizeFromClose();
            if (batch)
                foreach (var v in _closeBatch)
                    if (Views.Contains(v) && v.PoppedOut && !v.IsOpen) v.ReopenAtStart = true;
            Save();
            _lastCloseDone = DateTime.UtcNow;
            return;
        }
        var last = !AllWindows.Any(v => v != w && v.IsVisible);
        if (last) EnsureMainOnTaskbarMinimized("last popped-out window closed");
        w.HideView("popped-out window close"); // sets a popped-out view's IsOpen = false (and clears ReopenAtStart)
        if (!w.Shared && w.View is { } ws) _closeBatch.Add(ws);
        // Part of a close-all: every popped-out view closed in it reopens at the next start.
        if (batch) foreach (var v in _closeBatch) if (Views.Contains(v) && v.PoppedOut && !v.IsOpen) v.ReopenAtStart = true;
        Save();
        _lastCloseDone = DateTime.UtcNow; // after the work: a slow hide doesn't split a close-all
        if (last && !Settings.Current.TrayHintShown)
        {
            Settings.Current.TrayHintShown = true;
            Settings.Current.Save();
            _tray?.Hint("Focus is still running in the tray.");
        }
    }

    /// Tray click or a second launch: show the last-used view, opening its window if it's closed,
    /// or open the main window in its "No views yet" empty state when there are no views.
    public void ShowLast()
    {
        if (Quitting) return;
        if (Views.Count == 0) { OpenEmptyMain(); return; }
        var ws = _lastFocused is { Parked: false } && Views.Contains(_lastFocused) ? _lastFocused
            : Views.FirstOrDefault(v => v.IsOpen && !v.Parked) ?? Views.FirstOrDefault(v => !v.Parked) ?? Views[0];
        Open(ws);
    }

    /// A view window really closed (Delete, Quit, or during a logoff query). Drop it, so a cancelled
    /// logoff never re-attaches tabs to a dead window; the view gets a new window when next opened.
    public void WindowClosed(ViewWindow w)
    {
        if (w == _main) _main = null;
        var ws = _popped.FirstOrDefault(p => p.Value == w).Key;
        if (ws != null) _popped.Remove(ws);
    }

    /// Delete a popped-out view whose tabs were already released: destroy its window, never with
    /// windows still owned by it. Never the main window: it hosts the other views.
    void DeletePopped(Workspace ws, ViewWindow w)
    {
        KeepToast(w);
        ForgetView(ws);
        if (!HasOtherVisibleWindow(w)) EnsureMainOnTaskbarMinimized("last popped-out view deleted");
        DestroyPopped(ws, w);
        Save();
    }

    /// w is about to be destroyed or hidden: a pending Undo toast it shows moves to the most recent other
    /// window open, or with none open to a tray balloon (a hidden window's toast would expire unseen).
    void KeepToast(ViewWindow w)
    {
        var to = _recent.Select(HostWindowOf).FirstOrDefault(v => v != null && v != w && v.IsVisible)
            ?? AllWindows.FirstOrDefault(v => v != w && v.IsVisible);
        if (to != null) w.HandToastTo(to);
        else if (w.ToastBar.Take() is { } t)
            _tray?.Notify(t.Text, $"to {t.Action.ToLowerInvariant()}", t.OnAction, t.Left,
                prompts: t.Action != "Undo"); // any other button may lead to a prompt (the admin helper's offers)
    }

    /// Destroy a popped-out view's window once its tabs were released or moved, never with windows
    /// still owned by it.
    void DestroyPopped(Workspace ws, ViewWindow w)
    {
        _popped.Remove(ws);
        var handle = ((IViewHost)w).Handle;
        // An admin window moving out of it (pop in, Move to view): the helper's Rehost may not have taken yet,
        // and destroying the window now would give it back and drop its tab. Wait for the reply (bounded by
        // its timeout), hidden.
        if (WindowOps.RehostsFrom(handle) is { Count: > 0 } moving)
        {
            w.Hide();
            _ = DestroyWhenRehosted(w, handle, moving);
            return;
        }
        DestroyNow(w, handle);
    }

    async Task DestroyWhenRehosted(ViewWindow w, IntPtr handle, List<(IntPtr Hwnd, Task<(HelperStatus Status, int Value)> Reply)> moving)
    {
        var keep = false;
        try
        {
            foreach (var (h, reply) in moving)
            {
                var (s, _) = await reply;
                var owner = Native.GetWindow(h, Native.GW_OWNER);
                if (s == HelperStatus.Ok || owner != handle) continue;
                // Still owned by it: the helper gives it back (its tab goes), or, with no helper, the window
                // stays alive (hidden) so it never ends up owned by a destroyed window.
                var f = FindWindowTab(h);
                Store.Log($"move 0x{h.ToInt64():X}: Rehost {s}, still owned by the old window");
                if (f is { Tab: var t } && !t.Released)
                {
                    t.Release();
                    if (t.Released) { ForgetWindow(f.Value.Ws, t); Tell($"Focus couldn't move {t.Process}, so it's back on the desktop."); }
                    else keep = true;
                }
            }
        }
        catch (Exception ex) { Store.Log($"move: waiting for the admin helper failed: {ex.Message}"); keep = true; }
        if (keep)
        {
            // Restart helper takes its admin window back and then destroys it (FinishKeptPopouts).
            Store.Log($"view window 0x{handle.ToInt64():X} kept (hidden): it still owns an admin window");
            _keptPopouts.Add((w, handle));
            return;
        }
        DestroyNow(w, handle);
    }

    void DestroyNow(ViewWindow w, IntPtr handle)
    {
        // Should be empty (the tabs were released or moved). Not an assert: without a debugger that would
        // fail fast and skip the give-back below.
        foreach (var g in WindowGuard.HostedBy(handle))
        {
            // Windows doesn't destroy another app's window with its owner: it would leave it ownerless and,
            // if hidden, hidden with no taskbar button (lost to the user). Give it back first.
            Store.Log($"delete view: {g.Hwnd} still owned by it, giving it back");
            var released = false;
            try
            {
                released = g.Release();
                Store.Log($"delete view: {g.Hwnd}: {WindowGuard.OwnerNow(new IntPtr(g.Hwnd))}; {g.TaskbarNote}");
                if (g.TaskbarPending) _ = RecheckTaskbarSoon(g, $"delete view: {g.Hwnd}");
            }
            catch (Exception ex) { Store.Log($"release {g.Hwnd} failed: {ex.Message}"); }
            // Not given back (an admin window with no helper, or the give-back threw): its record and a tab
            // holding it stay, so Focus keeps track of a window it still owns.
            if (released)
            {
                WindowGuard.Remove(g);
                ForgetStaleTabs(new IntPtr(g.Hwnd));
            }
            else { _attached.Remove(new IntPtr(g.Hwnd)); ForgetReshow(new IntPtr(g.Hwnd)); }
        }
        // Anything else it still owns (checked with GW_OWNER): a record that was replaced or is missing, or one
        // whose host moved on while the owner write didn't take (a Rehost the helper never got).
        var stillOwned = new List<IntPtr>();
        foreach (var h in WindowGuard.GiveBackOwnedBy(handle, line => Store.Log($"delete view: {line}"), stillOwned))
            ForgetStaleTabs(h);
        if (stillOwned.Count > 0)
        {
            // Destroyed, it would leave them ownerless and, if hidden, lost. Kept hidden until no admin window
            // is owned by it (FinishKeptPopouts, when the helper runs again) or Quit gives them back. One with no
            // tab in any view (a stray or replaced record) isn't among the admin tabs FinishKeptPopouts waits on:
            // its view window is only tried again when the helper next starts, or stays until Quit. Hidden and
            // harmless, and Quit still gives the window back.
            Store.Log($"view window 0x{handle.ToInt64():X} kept (hidden): it still owns {string.Join(", ", stillOwned.Select(h => $"0x{h.ToInt64():X}"))}");
            w.Hide();
            if (!_keptPopouts.Contains((w, handle))) _keptPopouts.Add((w, handle));
            return;
        }
        w.Destroy();

        // A tab still holding a window given back here (its Host was stale) goes too, so no later switch
        // hides, and no Move to view re-owns, a given-back window.
        void ForgetStaleTabs(IntPtr h)
        {
            _attached.Remove(h);
            ForgetReshow(h);
            var stale = Views.SelectMany(v => v.Tabs.OfType<WindowTab>().Where(t => t.Hwnd == h).Select(t => (v, t))).ToList();
            foreach (var (v, t) in stale) ForgetWindow(v, t);
        }
    }

    /// A join of hwnd threw inside AddWindow: Attach may have made Focus its owner (guard record, _attached)
    /// before the tab was added, which would leave it hidden with no tab until Quit. Give that one window
    /// back. Only this hwnd: another window's async attach may be mid-flight with no tab yet.
    void GiveBackUntabbed(IntPtr h, string why)
    {
        try
        {
            if (h == IntPtr.Zero || !_attached.Contains(h) || FindWindowTab(h) != null) return;
            if (WindowGuard.Find(h) is not { } g)
            {
                _attached.Remove(h);
                ForgetReshow(h);
                Store.Log($"{why}: {h} attached with no tab and no guard record, forgotten");
                return;
            }
            Store.Log($"{why}: {g.Hwnd} owned with no tab, giving it back");
            if (!g.Release())
            {
                // An admin window with no helper to give it back: its record stays, so the helper's
                // ReleaseAll (or the next start) still covers it.
                Store.Log($"{why}: {g.Hwnd}: give-back not sent (no admin helper), record kept");
                return;
            }
            Store.Log($"{why}: {g.Hwnd}: {WindowGuard.OwnerNow(h)}; {g.TaskbarNote}");
            if (g.TaskbarPending) _ = RecheckTaskbarSoon(g, $"{why}: {g.Hwnd}");
            WindowGuard.Remove(g);
            _attached.Remove(h);
            ForgetReshow(h);
        }
        catch (Exception ex) { Store.Log($"{why}: give-back of {h} failed: {ex.Message}"); }
    }

    void ForgetView(Workspace ws)
    {
        CancelLaunchpadForView(ws);
        Views.Remove(ws);
        Settings.Current.ForgetView(ws.Id);
        if (_lastFocused == ws) _lastFocused = null;
        _recent.Remove(ws);
    }

    /// Give every window back, then close the view windows and end the process. Nothing before ReleaseAll
    /// may stop it running: a window left owned by a Focus window that's destroyed is left hidden by Windows.
    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        Store.Log($"quit: start; {Views.Count} views, {Views.Sum(v => v.Tabs.OfType<WindowTab>().Count())} window tabs");
        try
        {
            foreach (var w in AllWindows.Where(v => v.IsVisible)) w.SavePlacement();
            OfficeDocs.RefreshNow(Views.SelectMany(v => v.Tabs.OfType<WindowTab>()), 1500); // picks up a Save As
            Store.Quitting(); // the quit time, for matching app windows an app restores at the next start
            SaveNow();
        }
        catch (Exception ex) { Store.Log($"quit: save failed, giving windows back anyway: {ex}"); }
        StopOverlay(); // gone at once: nothing may be picked while the windows are given back
        StopLaunchpad();
        OfficeDocs.MultiWorkbookClosing -= OnOfficeMultiWorkbookClose;
        StopBridgeWatcher();
        StopTaskPipe();
        try { _updateCts.Cancel(); } catch { }
        _updateCts.Dispose();
        _updateClient.Dispose();
        ReleaseAll("quit"); // before any window is destroyed: see WindowGuard.EnsureUnowned
        foreach (var w in AllWindows.ToList()) w.Close(); // each disposes its pages
        _keeper?.Close(); // after the view windows: any page left in it closes with it
        _strip.Close();
        StopHotkeys();
        _sessionWindow?.Dispose();
        _sessionWindow = null;
        _tray?.Dispose();
        StopOutlook();
        Store.Log("quit: end");
        Application.Current.Shutdown();
    }

    /// Writes workspaces.json SaveDebounce.DelayMs after the last ask (sweep-app 6: each write flushes to disk on
    /// the UI thread, so a burst of asks at the end of an action cost one stall each). At once while Quit or a logoff
    /// saves, and off the UI thread; a waiting save is written at exit too (FlushSave), but not on a crash.
    public void Save()
    {
        var ui = Application.Current?.Dispatcher;
        if (ui == null || !ui.CheckAccess()) { Store.Save(Views, _lastFocused, MainPlacement); return; }
        if (_quitting || Store.IsQuitting || _saveDebounce.Ask(Environment.TickCount64)) { SaveNow(); return; }
        if (_saveTimer == null)
        {
            // Normal, not Background: busy input mustn't push the write past the cap (review-291 N2).
            _saveTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(SaveDebounce.DelayMs) };
            _saveTimer.Tick += (_, _) => SaveNow();
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// Writes workspaces.json now, with any save that was waiting (UI thread). True only when it was written.
    public bool SaveNow()
    {
        _saveTimer?.Stop();
        _saveDebounce.Done();
        return Store.Save(Views, _lastFocused, MainPlacement);
    }

    /// A waiting save is written (Focus exiting): never throws.
    void FlushSave()
    {
        try { if (_saveDebounce.Pending) SaveNow(); }
        catch (Exception ex) { Store.Log($"save on the way out failed: {ex.Message}"); }
    }

    readonly SaveDebounce _saveDebounce = new();
    DispatcherTimer? _saveTimer;

    IViewHost? HostOf(Workspace ws) => HostWindowOf(ws);

    public bool IsAttached(IntPtr hwnd) => _attached.Contains(hwnd);

    /// + New view (view menu or tray): a new view opens in the main window with its name selected.
    public void NewView()
    {
        if (Open(AddWorkspace($"View {Views.Count + 1}")) is { } w)
            w.Dispatcher.InvokeAsync(w.BeginRename, DispatcherPriority.Input);
    }

    public Workspace AddWorkspace(string name, bool namedFromTask = false)
    {
        var ws = NewWorkspace(name);
        ws.NamedFromTask = namedFromTask; // before Views.Add: CollectionChanged runs Outlook Ensure immediately
        Views.Add(ws);
        return ws;
    }

    /// A new view, not in Views yet.
    Workspace NewWorkspace(string name) =>
        // The next free colour (Store.Save would also give it one, but only once saved).
        new(name)
        {
            Colour = ViewColours.NextFree(Views.Select(v => v.Colour)),
            ShowTitleBars = Settings.Current.NewViewsShowTitleBars, // the settings page's default (6a)
        };

    bool _sessionReleased;
    const int WM_ENDSESSION = 0x0016;

    IntPtr SessionProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_ENDSESSION && wParam != IntPtr.Zero)
            StopTaskPipe();
        else if (msg == WM_ENDSESSION && wParam == IntPtr.Zero && _sessionReleased)
            _sessionWindow!.Dispatcher.BeginInvoke(ReattachAfterCancelledLogoff);
        return IntPtr.Zero;
    }

    void InstallHooks()
    {
        const uint flags = Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS;
        _hooks.Add(Native.SetWinEventHook(Native.EVENT_SYSTEM_MOVESIZESTART, Native.EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero, _onWinEvent, 0, 0, flags));
        // Mouse capture: the button went down in an app, which may drag its own window (ManualDrag).
        _hooks.Add(Native.SetWinEventHook(ManualDrag.EVENT_SYSTEM_CAPTURESTART, ManualDrag.EVENT_SYSTEM_CAPTURESTART,
            IntPtr.Zero, _onWinEvent, 0, 0, flags));
        // CREATE too: a new window of an app in a view may join it (ViewManager.NewWindows.cs).
        _hooks.Add(Native.SetWinEventHook(Native.EVENT_OBJECT_CREATE, Native.EVENT_OBJECT_DESTROY,
            IntPtr.Zero, _onWinEvent, 0, 0, flags));
        _ages.Hooked(_hooks[^1] != IntPtr.Zero);
        _hooks.Add(Native.SetWinEventHook(TabNative.EVENT_OBJECT_SHOW, TabNative.EVENT_OBJECT_HIDE,
            IntPtr.Zero, _onWinEvent, 0, 0, flags));
        // Silent tab opens in hidden browsers change the window title without SHOW/FOREGROUND.
        _hooks.Add(Native.SetWinEventHook(TabNative.EVENT_OBJECT_NAMECHANGE, TabNative.EVENT_OBJECT_NAMECHANGE,
            IntPtr.Zero, _onWinEvent, 0, 0, flags));
        // Our own windows too: which view was in front when an app made a new window.
        _hooks.Add(Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _onWinEvent, 0, 0, Native.WINEVENT_OUTOFCONTEXT));
    }

    /// The logoff was cancelled: re-attach every window we gave back, in its old view and position,
    /// with a fresh capture, guard entry and owner. Windows that closed or were replaced are dropped.
    void ReattachAfterCancelledLogoff()
    {
        if (!_sessionReleased) return;
        _sessionReleased = false;
        Store.NotQuitting();
        if (_hooks.Count == 0) // windows destroyed meanwhile weren't seen
        {
            _tabMoves.Reset();
            _ages.Missed();
            InstallHooks();
            LookAtLeftJoins(_leftJoins.Handles, LeftLook.Destroyed); // the rest stay noted
        }
        var adminLeft = new List<string>();
        foreach (var ws in Views)
        {
            // Each tab goes back to its own view's host. Views the main window isn't showing stay hidden:
            // wasActive is the shown view's tab, so none of theirs matches it.
            var host = HostOf(ws);
            var wasActive = host?.ActiveTab;
            WindowTab? newActive = null;
            for (var i = ws.Tabs.Count - 1; i >= 0; i--)
            {
                if (ws.Tabs[i] is not WindowTab { Released: true } old) continue;
                WindowTab? fresh = null;
                var what = $"re-attach 0x{old.Hwnd.ToInt64():X} [{old.Process}]";
                try
                {
                    if (host == null || !old.Saved.StillSameWindow() || _attached.Contains(old.Hwnd)) Store.Log($"{what}: gone, replaced or held already, tab dropped");
                    // An admin window: the logoff gave it back, so the helper no longer holds it, and it adopts
                    // only a window it saw dropped on its strip. Focus can't own it itself (UIPI).
                    else if (old.Saved.ViaHelper) { Store.Log($"{what}: admin window, the helper needs a fresh drop, tab dropped"); adminLeft.Add(old.Process); }
                    else if (RefusalFor(old.Hwnd, old.Process) is { } no) Store.Log($"{what}: refused, tab dropped: {no.Why}");
                    // Through Attach, as any attach: the guard record is saved first and the owner change checked.
                    else if ((fresh = Attach(old.Hwnd, host.Handle)) == null) Store.Log($"{what}: attach failed, tab dropped");
                }
                catch (Exception ex) { Store.Log($"{what} failed: {ex.Message}"); }
                if (fresh == null) { ws.Tabs.RemoveAt(i); if (ws.ActiveTab == old) ws.ActiveTab = null; continue; }
                // Attach tracked it already (OfficeDocs.Track): a file it found just now wins over the old one.
                fresh.MailEntryId ??= old.MailEntryId;
                fresh.MailStoreId ??= old.MailStoreId;
                fresh.FilePath ??= old.FilePath;
                fresh.PoppedOut = old.PoppedOut;
                fresh.PopRect = old.PopRect;
                fresh.PopHidden = old.PopHidden;
                var onScreen = ShownRules.HostShows(host, ws, old); // in any pane of the view the host shows
                ShownRules.Replace(ws, old, fresh);
                if (wasActive == old && !fresh.PoppedOut) newActive = fresh;
                if (!host!.IsShown || (!onScreen && !(fresh.PoppedOut && !fresh.PopHidden && host.CurrentView == ws))) fresh.Hide();
            }
            host?.Reattached(ws, wasActive, newActive);
        }
        if (adminLeft.Count > 0) Tell($"Drag {string.Join(", ", adminLeft.Distinct())} onto the strip to add it back.");
        ApplyTaskPipe();
        SyncOverlay();
    }

    // ───────────── Attached windows ─────────────

    /// Red ✕: ask the app to close the window. The tab goes when the window is destroyed
    /// (EVENT_OBJECT_DESTROY); if the app's "save?" prompt is cancelled, the tab stays. If a check fails (CloseRule),
    /// it isn't asked: its tab and _closing stay as they are, and a tray balloon says so. Not a toast, which can
    /// resize the content area and so move the very window that failed. A click can run a newer balloon's action.
    /// show: shows its tab, only once a first check has passed. RedX has the steps.
    public void CloseWindow(WindowTab w, Action show) =>
        RedX.Close(Held, w, w.Hwnd, w.Process, new(
            inView => CloseAsk.Check(w, inView), show, (inView, mark) => CloseAsk.Run(w, inView, () => { mark(); ClearCrossClaimForClose(w); }),
            () => Environment.TickCount64, Store.Log,
            app => CloseRule.AppListed(Settings.Current.HandsOffApps, app), () => _tray));

    RedXState<Workspace, TabBase> Held => new(Views, v => v.Tabs, _closing, () => Quitting, () => WindowGuard.Releasing);

    bool Holds(Workspace? ws, WindowTab w) => Held.Holds(ws, w);

    void ClearCrossClaimForClose(WindowTab w)
    {
        _officeProbes.ClearMultiWorkbookClose(w.Hwnd);
        var closingView = Views.FirstOrDefault(v => v.Tabs.Contains(w));
        if ((closingView != null && ReferenceEquals(_cross.View, closingView)) || ReferenceEquals(_crossOpener, w))
        {
            _cross.ClearClaim();
            _crossOpener = null;
        }
    }

    /// The red ✕ asked this window to close within the last ClosePendingMs, and its view's host
    /// isn't minimized (then Windows hides our owned windows itself). Stale entries are dropped.
    bool IsClosePending(IntPtr hwnd)
    {
        if (!_closing.TryGetValue(hwnd, out var at)) return false;
        if (Environment.TickCount64 - at > ClosePendingMs) { _closing.Remove(hwnd); return false; }
        return FindWindowTab(hwnd) is { } f && HostOf(f.Ws) is { IsMinimized: false };
    }

    /// The host is being minimized, which makes Windows hide the windows it owns; that is not an app
    /// closing to the tray. Only that host's entries go.
    public void ClearPendingCloses(IViewHost host)
    {
        foreach (var t in host.CurrentView?.Tabs.OfType<WindowTab>() ?? []) _closing.Remove(t.Hwnd);
    }

    /// Our own hiding (switching tabs or views) must not count as the app closing to the tray.
    public HideEnd HideWindow(WindowTab t) => HideWindow(t, recordHidden: true);

    HideEnd HideWindow(WindowTab t, bool recordHidden)
    {
        _closing.Remove(t.Hwnd);
        if (recordHidden) _lastHiddenAt[t.Hwnd] = Environment.TickCount64;
        if (recordHidden && !t.GivenBack && !t.Saved.ViaHelper
            && HiddenBrowserRule.IsBrowserProcess(t.ExeFile ?? t.Process) && StillThere(t.Hwnd))
            t.RefreshTitle();
        return t.Hide();
    }

    /// After a restore or a view switch: a held window of a view that isn't on screen found visible is hidden, with
    /// a debug line (process name only). A Hands off app's window is passed by before any call takes its handle.
    void HideStrays(string after)
    {
        if (Quitting || ShowingAll) return;
        foreach (var ws in Views.ToList())
        {
            var host = HostWindowOf(ws);
            bool shows = host != null && host.View == ws, shown = host is IViewHost h && h.IsShown;
            foreach (var t in ws.Tabs.OfType<WindowTab>().ToList())
            {
                if (t.Released || !_attached.Contains(t.Hwnd) || HandsOff.Look(t.Hwnd, t.Saved.Pid) != ZSeen.Fine) continue;
                if (!StrayRule.Hide(Native.IsWindowVisible(t.Hwnd), shows, shown, ShowingAll, t.Saved.ViaHelper)) continue;
                var end = HideWindow(t);
                Store.Log(StrayRule.HideLine(after, t.Process, end == HideEnd.Hidden, end.ToString(), Native.IsWindowVisible(t.Hwnd)));
            }
        }
    }

    /// Grey ✕ or a deleted view: give the window back to the desktop. False: an admin window with no helper
    /// to give it back, so it is still held and its tab must stay (the user was told).
    public bool Release(WindowTab win, Native.POINT? dropAt = null)
    {
        var given = !win.Released;
        _cross.GivenBack(win.Hwnd, Environment.TickCount64); // it shows again, but it isn't a new window
        win.Release(dropAt);
        if (!win.Released)
        {
            Store.Log($"give back 0x{win.Hwnd.ToInt64():X} [{win.Process}]: {(AdminHelper.Client == null ? "no admin helper" : "not sent")}, tab kept");
            if (AdminHelper.Client != null) Tell("Focus is busy with the admin helper. Try again."); // its queue is full
            else TellRestart(NoHelperToGiveBack);
            return false;
        }
        _attached.Remove(win.Hwnd);
        _closing.Remove(win.Hwnd);
        ForgetReshow(win.Hwnd);
        if (!given) return true;
        var what = $"give back 0x{win.Hwnd.ToInt64():X} [{win.Process}]";
        Store.Log($"{what}{(dropAt is null ? "" : " (dragged out)")}: {WindowGuard.OwnerNow(win.Hwnd)}; {win.Saved.TaskbarNote}");
        if (win.Saved.TaskbarPending) _ = RecheckTaskbarSoon(win.Saved, what);
        return true;
    }

    const string NoHelperToGiveBack = "The admin helper isn't running, so Focus can't give this window back.";

    /// A window given back hidden shows when its app gets to it (the placement is posted): then make sure
    /// it has its taskbar button. On the UI thread (the await resumes there).
    static async Task RecheckTaskbarSoon(AttachedWindow w, string what)
    {
        await Task.Delay(800);
        try { if (w.RecheckTaskbar() is { } note) Store.Log($"{what}: {WindowGuard.OwnerNow(new IntPtr(w.Hwnd))}; {note}"); }
        catch (Exception ex) { Store.Log($"{what}: taskbar recheck failed: {ex.Message}"); }
    }

    // Tracks Excel multi-workbook COM closes (keyed by HWND), per-PID follow-up probe generations,
    // and per-Office-process invalidation epochs.
    readonly OfficeCrashProbeTracker _officeProbes = new();
    readonly Dictionary<long, Native.ProcessExitWatch> _officeCrashWatches = new();

    void DisposeOfficeWatch(OfficeProbeToken? token)
    {
        if (token is { Gen: not 0 } t && _officeCrashWatches.Remove(t.Gen, out var watch))
            watch.Dispose();
    }

    void CancelOfficeCrashProbeForPid(uint pid) =>
        DisposeOfficeWatch(_officeProbes.CancelPid(pid));

    void ClearOfficeCrashSuppression(string officeProcess)
    {
        _officeCrash.Clear(officeProcess);
        foreach (var token in _officeProbes.CancelProcess(officeProcess))
            DisposeOfficeWatch(token);
        _crashSuppressLogged.Clear();
    }

    void DisposeAllOfficeCrashProbes()
    {
        foreach (var token in _officeProbes.CancelAll())
            DisposeOfficeWatch(token);
        foreach (var watch in _officeCrashWatches.Values)
            watch.Dispose();
        _officeCrashWatches.Clear();
    }

    void OnOfficeMultiWorkbookClose(uint pid, IntPtr hwnd)
    {
        if (pid == 0 || hwnd == IntPtr.Zero) return;
        var at = Environment.TickCount64;
        var epoch = _officeProbes.NoteMultiWorkbookClose(pid, hwnd, at);
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Quitting) return;
            if (!_officeProbes.HasMultiWorkbookClose(hwnd, pid, at, epoch, Environment.TickCount64)) return;
            CheckOfficeCrash("EXCEL", pid, SavedStartForPid(pid), expectedAlive: true);
        }, DispatcherPriority.Background);
    }

    long SavedStartForPid(uint pid)
    {
        foreach (var v in Views)
            foreach (var t in v.Tabs)
                if (t is WindowTab { Released: false } w && w.Saved.Pid == pid && w.Saved.ProcessStart != 0)
                    return w.Saved.ProcessStart;
        return 0;
    }

    bool HasOtherAttachedSamePid(uint pid, IntPtr excludeHwnd)
    {
        if (pid == 0) return false;
        foreach (var v in Views)
            foreach (var t in v.Tabs)
                if (t is WindowTab { Released: false, ParkClosing: false } w
                    && w.Hwnd != excludeHwnd
                    && w.Saved.Pid == pid
                    && _attached.Contains(w.Hwnd)
                    && !_closing.ContainsKey(w.Hwnd))
                    return true;
        return false;
    }

    static (ProcessExitKind Exit, Native.ProcessExitWatch? Watch) ProbeOfficeProcessExit(
        uint pid, long savedStart, Native.ProcessExitWatch? existingWatch = null)
    {
        if (pid == 0) return (ProcessExitKind.StillRunning, existingWatch);
        if (existingWatch != null)
            return (existingWatch.Probe(), existingWatch);
        var seen = HandsOff.LookPid(pid, pid, 0);
        if (seen == ZSeen.Fine)
        {
            var watch = Native.OpenProcessExitWatch(pid, savedStart);
            if (watch == null) return (ProcessExitKind.Gone, null);
            return (watch.Probe(), watch);
        }
        if (seen == ZSeen.Listed)
            return (ProcessExitKind.Gone, null);
        if (seen == ZSeen.HeldUnknown && HandsOff.ExeName((uint)Environment.ProcessId) != null)
            return (ProcessExitKind.Gone, null);
        return (ProcessExitKind.StillRunning, null);
    }

    void CheckOfficeCrash(string? process, uint pid, long savedStart, bool expectedAlive)
    {
        if (Quitting || pid == 0 || !NewWindowRule.IsOfficeProcess(process)) return;
        // Preserve expectedAlive when an uncancelled earlier probe for this PID already knew the process should
        // stay alive (e.g. a second tab of a crashing process destroyed unintentionally right after the first).
        // Consult any active retained watch handle first so an already-exited process reports CleanExit/AbnormalExit
        // instead of Gone from a fresh PID lookup.
        var active = _officeProbes.ActiveProbe(pid);
        Native.ProcessExitWatch? existingWatch = active != null && _officeCrashWatches.TryGetValue(active.Value.Gen, out var activeWatch)
            ? activeWatch : null;
        var effectiveExpectedAlive = expectedAlive || active?.ExpectedAlive == true;
        var (exit, watch) = ProbeOfficeProcessExit(pid, savedStart, existingWatch);
        var ownsWatch = watch != null && !ReferenceEquals(watch, existingWatch);
        if (HandleOfficeProcessExit(process, pid, exit, effectiveExpectedAlive))
        {
            if (ownsWatch) watch!.Dispose();
            CancelOfficeCrashProbeForPid(pid);
            return;
        }
        if (exit != ProcessExitKind.StillRunning)
        {
            if (ownsWatch) watch!.Dispose();
            if (exit == ProcessExitKind.CleanExit) CancelOfficeCrashProbeForPid(pid);
            return;
        }

        // Process is still running: open a fresh independent watch for the new generation if we only consulted
        // the superseded generation's watch, so the old generation can dispose its own handle cleanly.
        if (!ownsWatch)
            (_, watch) = ProbeOfficeProcessExit(pid, savedStart);
        var (token, superseded) = _officeProbes.StartProbe(process, pid, effectiveExpectedAlive);
        DisposeOfficeWatch(superseded);
        if (watch != null) _officeCrashWatches[token.Gen] = watch;
        _ = FollowUpOfficeCrashAsync(token, savedStart, watch);
    }

    async Task FollowUpOfficeCrashAsync(OfficeProbeToken token, long savedStart, Native.ProcessExitWatch? watch)
    {
        try
        {
            foreach (var delayMs in new[] { 500, 1000 }) // 500 ms and 1500 ms after the initial check
            {
                await Task.Delay(delayMs);
                if (Quitting || !_officeProbes.IsProbeCurrent(token)) return;
                var (exit, nextWatch) = ProbeOfficeProcessExit(token.Pid, savedStart, watch);
                if (nextWatch != null && !ReferenceEquals(nextWatch, watch))
                {
                    watch = nextWatch;
                    _officeCrashWatches[token.Gen] = watch;
                }
                if (HandleOfficeProcessExit(token.Process, token.Pid, exit, token.ExpectedAlive))
                {
                    CancelOfficeCrashProbeForPid(token.Pid);
                    return;
                }
                if (exit != ProcessExitKind.StillRunning) return;
            }
        }
        catch (Exception ex) { Store.Log($"office crash probe failed: {ex.Message}"); }
        finally
        {
            _officeCrashWatches.Remove(token.Gen);
            watch?.Dispose();
            _officeProbes.FinishProbe(token);
        }
    }

    bool HandleOfficeProcessExit(string? process, uint pid, ProcessExitKind exit, bool expectedAlive)
    {
        var now = Environment.TickCount64;
        if (!_officeCrash.NoteProcessExit(process, pid, exit, expectedAlive, now)) return false;
        var norm = OfficeCrashRule.NormalizeProcess(process);
        Store.Log($"office crash detected [{norm ?? process}] pid={pid} exit={exit} expectedAlive={expectedAlive}: suppressing auto-join for {OfficeCrashRule.SuppressionMs / 1000} s");
        _cross.ClearClaim();
        _crossOpener = null;
        foreach (var h in _born.Where(e => !e.Value.RuleOnly && e.Value.IsOffice && !_attached.Contains(e.Key)
            && (e.Value.OfficeProcess == null || _officeCrash.IsSuppressed(e.Value.OfficeProcess, now))).Select(e => e.Key).ToList())
            _born.Remove(h);
        return true;
    }

    void CheckOfficeCrashForTab(WindowTab tab, bool wasClosing, bool hadOtherAttachedSamePid, long now)
    {
        var pid = tab.Saved.Pid;
        var proc = tab.ExeFile ?? tab.Process;
        if (pid == 0 || !NewWindowRule.IsOfficeProcess(proc)) return;
        var isExcel = OfficeCrashRule.NormalizeProcess(proc) == "EXCEL";
        var excelHadMultipleWorkbooks = isExcel && _officeProbes.ConsumeMultiWorkbookClose(tab.Hwnd, pid, now);
        var expectedAlive = hadOtherAttachedSamePid || excelHadMultipleWorkbooks;
        if (wasClosing && !expectedAlive)
            CancelOfficeCrashProbeForPid(pid);
        CheckOfficeCrash(proc, pid, tab.Saved.ProcessStart, expectedAlive);
    }

    /// The window is gone (destroyed, or hidden after the red ✕): drop its tab.
    /// destroyed: from a destroy event, so its handle is checked before the guard record's clean-up can use it.
    void ForgetWindow(Workspace ws, WindowTab tab, bool destroyed = false)
    {
        var now = Environment.TickCount64;
        var wasClosing = _closing.ContainsKey(tab.Hwnd) || tab.ParkClosing;
        var hadOtherAttachedSamePid = HasOtherAttachedSamePid(tab.Saved.Pid, tab.Hwnd);
        _attached.Remove(tab.Hwnd);
        _closing.Remove(tab.Hwnd);
        _born.Remove(tab.Hwnd);
        ForgetReshow(tab.Hwnd);
        _cross.GivenBack(tab.Hwnd, now);
        if (destroyed)
            CheckOfficeCrashForTab(tab, wasClosing, hadOtherAttachedSamePid, now);
        if (ParkedWindowGone(ws, tab)) { ForgetRecord(); return; } // Park closed it: a greyed tab stays
        if (HostOf(ws) is { } host) host.TabGone(ws, tab);
        else ws.Tabs.Remove(tab);
        ForgetRecord();
        TabLeft(ws);

        // This tab's record only, never a newer attach of the same window.
        void ForgetRecord()
        {
            var go = destroyed ? EventRules.Record(tab.Saved.FrameOff, () => HandsOff.Look(tab.Hwnd, tab.Saved.Pid)) : RecordGo.Remove;
            if (go == RecordGo.Remove) WindowGuard.Remove(tab.Saved);
            else if (go == RecordGo.RemoveGone) WindowGuard.RemoveGone(tab.Saved);
            else Store.Log($"window 0x{tab.Hwnd.ToInt64():X} destroyed, its guard record kept: the handle may be a Hands off app's");
        }
    }

    /// Put a window into a focus view (moving it from another view if needed), and show that view
    /// (the main window switches to it) with the window as its active tab.
    /// refusalChecked: the caller already ran Refuse.
    /// tagEmail: false when the caller opened the email from this view's list (it already has the category).
    /// area: the tab area it joins (a reopened tab's place); null keeps a moved tab's, or new tabs' default.
    /// viaHelper: the admin helper adopted it for host already (OnHelperDropped).
    /// opener: the tab whose app opened it (a new window): it joins that tab's pane when that tab is in target, else
    /// target's focused pane (PaneChoice).
    /// quiet: it joins hidden, without becoming the active tab or bringing the view forward (Resume, Decision 17).
    /// cause: why it becomes the shown tab, for debug.log.
    /// manual: you asked for it, so you're told if its move from another view fails its check (MoveChecked).
    /// False only if it does: nothing was changed.
    public bool AddWindow(IntPtr hwnd, Workspace target, bool refusalChecked = false, bool tagEmail = true, TabArea? area = null,
        bool viaHelper = false, bool quiet = false, string cause = "window added", bool manual = false, TabBase? opener = null)
    {
        if (!Native.IsWindow(hwnd)) return true;
        if (!Views.Contains(target)) { Store.Log($"drop on a closed view ignored: {hwnd}"); return true; }
        if (!refusalChecked && Refuse(hwnd, "add")) return true; // Outlook's main window, an admin window (2i)
        return AddChecked(hwnd, target, manual, () => AddWindowNow(hwnd, target, tagEmail, area, viaHelper, quiet, cause, opener));
    }

    void AddWindowNow(IntPtr hwnd, Workspace target, bool tagEmail, TabArea? area, bool viaHelper, bool quiet, string cause,
        TabBase? opener)
    {
        _closing.Remove(hwnd); // a fresh attach is never a pending red-✕ close
        _born.Remove(hwnd); // nor a new window still waiting to join (given back later, it must stay out)
        var existing = FindWindowTab(hwnd);
        if (existing is { Tab.Released: false } same && same.Ws == target)
        {
            if (Open(target, cause) is IViewHost shown) shown.ShowTab(target, same.Tab, cause);
            return;
        }
        // The window that will own it must exist: its handle becomes the owner. The main window always
        // does; a popped-out view's is made (and shown) here the first time.
        var made = HostWindowOf(target) == null; // Open makes (and shows) it: undone if the attach fails
        var wasOpen = target.IsOpen;
        if (Quitting || (HostWindowOf(target) ?? Open(target, cause)) is not IViewHost host) return;
        void UndoOpen()
        {
            if (!made || HostWindowOf(target) is not { Shared: false } w) return;
            w.HideView("attach failed undo open");
            target.IsOpen = wasOpen;
            Save();
        }
        WindowTab tab;
        if (existing is { } found)
        {
            var oldHost = HostOf(found.Ws);
            if (found.Tab.Released)
            {
                // Never reuse a given-back tab: it isn't owned or guarded any more.
                if (Attach(hwnd, host.Handle, viaHelper) is not { } fresh) { UndoOpen(); return; }
                oldHost?.TabRemoving(found.Tab);
                found.Ws.Tabs.Remove(found.Tab);
                tab = fresh;
            }
            else
            {
                // Into another view window, an admin window needs the helper to change owner (as Move to view).
                if (oldHost != host && oldHost != null && AdminCantMove([found.Tab], "join another view")) { UndoOpen(); return; }
                // From another view: the new host becomes the owner first (so the old one doesn't see the
                // window as its own and take the foreground), then the tab leaves the old view. Within one
                // window (the main one) it just leaves: the switch below shows it, so no neighbour flashes.
                found.Tab.Rehost(host.Handle);
                if (oldHost == host || oldHost == null) { oldHost?.TabRemoving(found.Tab); found.Ws.Tabs.Remove(found.Tab); }
                else oldHost.TabGone(found.Ws, found.Tab);
                tab = found.Tab;
            }
            if (found.Ws != target) TabLeft(found.Ws); // a given-back tab of this same view just gets a new one
        }
        else if (Attach(hwnd, host.Handle, viaHelper) is { } fresh) tab = fresh;
        else { UndoOpen(); return; }
        // In the target view before the switch, as its active tab: the main window shows it straight
        // away, never the view's previous tab first.
        if (area is { } a) tab.Area = a;
        ShownRules.JoinedFrom(target, tab, opener); // never a pane of the view it came from; a greyed tab's place wins below
        if (!TakePlaceholder(target, tab, out var wasActive, out var onScreen)) target.Tabs.Add(tab);
        if (PopOutRule.ShouldFloatByDefault(tab.IsEmail, tab.Saved.ViaHelper)) tab.PoppedOut = true;
        if (quiet)
        {
            if (tab.PoppedOut)
            {
                if (host.CurrentView == target && host.IsShown) tab.PopHidden = true;
                HideWindow(tab);
                HideStrays("restore");
                return;
            }
            // It took the place of the greyed tab that was shown: it is the shown tab now, as after Adopt.
            if (wasActive && !ShownRules.ShowsInOtherPane(target, tab)) target.ActiveTab = tab;
            if (onScreen) ShowRestored(host, target, tab, cause);
            if (!onScreen || !host.IsShown) HideWindow(tab);
            HideStrays("restore");
            return;
        }
        if (!tab.PoppedOut) target.ActiveTab = tab;
        // positionActive false: ShowAdded selects the new tab next, so the previous one is never placed first.
        // For a floating popup on a hidden/minimized or switching host, let Open place the view's docked tab once.
        var opened = tab.PoppedOut && !(IsShowing(target) && HostWindowOf(target) is IViewHost { IsShown: true })
            ? Open(target, cause)
            : Open(target, cause, positionActive: false);
        if (opened is not IViewHost to) return;
        to.ShowAdded(target, tab, cause);
        if (tab.IsEmail && tagEmail) TagEmail(target, tab, existing is { } src && src.Ws != target ? src.Ws : null);
        Focused(target); // if the source view auto-closes, this is the view to stay in front
    }

    internal (Workspace Ws, WindowTab Tab)? FindWindowTab(IntPtr hwnd)
    {
        foreach (var ws in Views)
            foreach (var t in ws.Tabs.OfType<WindowTab>())
                if (t.Hwnd == hwnd) return (ws, t);
        return null;
    }

    // ───────────── Auto-close (Decision 9) ─────────────

    /// What Undo needs to bring an auto-closed view back.
    sealed record ClosedView(Guid Id, string Name, string? Colour, ViewPlacement? Placement, int Index,
        List<SavedTab> Tabs, TabGroup[] Collapsed, bool? EmailPanel, bool ShowTitleBars, bool PoppedOut, bool IsOpen,
        bool? SidebarExpanded, SplitNode Layout, Guid FocusedPane, List<string> LinkedTasks, bool NamedFromTask);

    /// A tab left ws in any way: closed, given back, its window gone, or moved to another view.
    /// web: the page (and its area) if it was a web tab, for Undo. The check runs once the current action is done
    /// (a move finishes adding the window to its new view first) and only in a running session.
    public void TabLeft(Workspace ws, SavedTab? web = null) => TabLeft(ws, web != null ? [web] : []);

    /// Several tabs left at once (Close on a multi-select): Undo brings back all of their pages.
    public void TabLeft(Workspace ws, List<SavedTab> web)
    {
        if (Quitting || ws.Tabs.Count > 0) return;
        Application.Current.Dispatcher.BeginInvoke(() => AutoClose(ws, web), DispatcherPriority.Background);
    }

    /// The view has no tabs left: close it with Undo. The last remaining view is never auto-closed;
    /// it shows its empty-state hint instead.
    void AutoClose(Workspace ws, List<SavedTab> web)
    {
        if (Quitting || !Views.Contains(ws) || !TaskLinks.CanAutoClose(ws.Tabs.Count, Views.Count, ws.LinkedTasks.Count)) return;
        if (HostOf(ws) == null) return; // tabs only leave a view through its window
        if (ComposeHolds(ws)) return; // a reply from its last email tab is on its way (Decision 4)
        Store.Log($"auto-close view \"{ws.Name}\": no tabs left");
        CloseWithUndo(ws, web, $"“{ws.Name}” closed — it had no tabs left.");
    }

    /// Close view (the ✕ in the view menu, Overview, or right-click → Close view), without asking (Decision 11):
    /// app windows go back to the desktop, web tabs close, and Undo brings it back with all its web tabs.
    /// Closing the last view leaves the main window visible in its "No views yet" empty state.
    public void CloseViewNow(Workspace ws)
    {
        if (Quitting || !Views.Contains(ws) || Views.Count < 1) return;
        // Before the tabs close: its pages and closed workbooks and emails, in tab order. App windows given
        // back stay on the desktop (Decision 11), so open ones aren't kept.
        var tabs = ws.Tabs.Where(t => t is WebTab or ClosedTab).Select(SavedTab.From).OfType<SavedTab>().ToList();
        CloseWithUndo(ws, tabs, $"“{ws.Name}” closed.");
    }

    /// Close view and windows: bring ws on screen, then politely ask each open app window in ws to close
    /// sequentially (through CloseWindow / RedX / CloseAsk so apps prompt to save unsaved work and Hands off /
    /// Excel single-workbook rules still apply), waiting up to PerWindowWaitMs per window. If a window stays
    /// open (e.g. Save prompt), stop immediately so the user can respond; close the view only once none remain.
    public async Task CloseViewAndWindowsAsync(Workspace ws)
    {
        if (ws.Parked || !CloseViewWindowsRule.CanRun(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked)) return;
        if (!_closingWithWindows.Add(ws)) return;
        try
        {
            var windows = ws.Tabs.OfType<WindowTab>().Where(t => t.CanCloseWindow && !t.Released).ToList();
            if (windows.Count == 0)
            {
                CloseViewNow(ws);
                return;
            }
            bool IsActiveVisibleOnHost() => IsShowing(ws) && HostWindowOf(ws) is IViewHost { IsShown: true };
            if (!IsActiveVisibleOnHost())
                Open(ws, "close view and windows");
            Store.Log($"close view and windows \"{ws.Name}\": asking {windows.Count} window(s) to close sequentially");
            var stalled = false;
            var stopped = false;
            foreach (var w in windows)
            {
                if (!CloseViewWindowsRule.ShouldContinue(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked, IsActiveVisibleOnHost()))
                {
                    stopped = true;
                    Store.Log($"close view and windows \"{ws.Name}\": stopped (view no longer active and visible on its host)");
                    break;
                }
                if (!ws.Tabs.Contains(w) || w.Released) continue;
                CloseWindow(w, () => HostWindowOf(ws)?.SelectWindowForClose(w));
                var waited = 0;
                while (waited < CloseViewWindowsRule.PerWindowWaitMs
                    && CloseViewWindowsRule.ShouldContinue(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked, IsActiveVisibleOnHost())
                    && ws.Tabs.Contains(w) && !w.Released)
                {
                    await Task.Delay(CloseViewWindowsRule.PollIntervalMs);
                    waited += CloseViewWindowsRule.PollIntervalMs;
                }
                if (!CloseViewWindowsRule.ShouldContinue(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked, IsActiveVisibleOnHost()))
                {
                    stopped = true;
                    Store.Log($"close view and windows \"{ws.Name}\": stopped (view no longer active and visible on its host)");
                    break;
                }
                if (ws.Tabs.Contains(w) && !w.Released)
                {
                    stalled = true;
                    Store.Log($"close view and windows \"{ws.Name}\": stopped on [{w.Process}] \"{w.Title}\" (still open after {waited} ms)");
                    break;
                }
            }
            var remaining = ws.Tabs.Count(t => t is WindowTab { CanCloseWindow: true, Released: false });
            if (!stalled && !stopped
                && CloseViewWindowsRule.ShouldFinishCloseView(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, remaining, ws.Parked)
                && IsActiveVisibleOnHost())
                CloseViewNow(ws);
            else if (Views.Contains(ws) && remaining > 0)
            {
                Store.Log($"close view and windows \"{ws.Name}\": kept view open ({remaining} window(s) still open)");
                if (!stopped && CloseViewWindowsRule.CanRun(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked))
                    HostWindowOf(ws)?.ShowToast(CloseViewWindowsRule.StayedOpenToast(ws.Name));
            }
        }
        catch (Exception ex) { Store.Log($"close view and windows \"{ws.Name}\": {ex}"); }
        finally { _closingWithWindows.Remove(ws); }
    }
    readonly HashSet<Workspace> _closingWithWindows = [];

    /// Delete ws (release its tabs, then forget it; a popped-out view's window is destroyed) and offer
    /// Undo: a toast in the previous view, brought forward if ws was on screen; otherwise in the most
    /// recent window already open, so Focus doesn't jump in front; with no window open, a tray balloon.
    /// The main window showing ws switches to the previously used view it hosts (Decision 11).
    async Task CloseAfterGiveBacks(Workspace ws, List<SavedTab> tabs, string text)
    {
        if (!_closingAwaited.Add(ws)) return;
        try
        {
            await GiveBackAdmins(ws.Tabs.OfType<WindowTab>().ToList());
            if (Views.Contains(ws) && !Quitting) CloseWithUndo(ws, tabs, text);
        }
        catch (Exception ex) { Store.Log($"close view \"{ws.Name}\": {ex}"); }
        finally { _closingAwaited.Remove(ws); }
    }
    readonly HashSet<Workspace> _closingAwaited = []; // views whose close awaits their give-backs

    void CloseWithUndo(Workspace ws, List<SavedTab> tabs, string text)
    {
        // Its admin windows can't be given back with no helper: the view stays, with them.
        if (AdminHelper.Client == null && ws.Tabs.Any(t => t is WindowTab { Released: false, Saved.ViaHelper: true }))
        {
            Store.Log($"close view \"{ws.Name}\": refused, it holds admin windows and the helper isn't running");
            TellRestart("The admin helper isn't running, so this view keeps its admin windows.");
            return;
        }
        // Admin windows first: the helper's give-backs are awaited, then the view closes (one still held stays).
        if (ws.Tabs.OfType<WindowTab>().Any(AwaitsGiveBack) && !_closingAwaited.Contains(ws))
        {
            _ = CloseAfterGiveBacks(ws, tabs, text);
            return;
        }
        var w = HostWindowOf(ws);
        var onScreen = w != null && w.View == ws;
        var shown = onScreen && w is IViewHost { IsShown: true };
        if (onScreen && w!.IsVisible) w.SavePlacement(); // the main window's own, or the view's
        bool? panel = Settings.Current.EmailPanel.TryGetValue(ws.Id, out var p) ? p : null;
        bool? side = Settings.Current.SidebarExpanded.TryGetValue(ws.Id, out var x) ? x : null;
        var closed = new ClosedView(ws.Id, ws.Name, ws.Colour, ws.Placement, Views.IndexOf(ws),
            tabs, ws.CollapsedGroups.ToArray(), panel, ws.ShowTitleBars, ws.PoppedOut, ws.IsOpen, side, ws.Layout, ws.FocusedPane,
            ws.LinkedTasks.ToList(), ws.NamedFromTask);
        w?.CloseAllTabs(ws); // gives the app windows back before anything is destroyed
        // An admin window that couldn't be given back keeps its tab, so the view stays too (never destroyed or
        // forgotten with a window still owned by it).
        if (ws.Tabs.Any(t => t is WindowTab { Released: false }))
        {
            Store.Log($"close view \"{ws.Name}\": stopped, a window couldn't be given back");
            Save();
            return;
        }
        bool Other(Workspace v) => v != ws && Views.Contains(v);
        var hasOther = Views.Any(Other);
        // The main window switches to another view it hosts; when other views exist and are all popped out
        // it unbinds and hides only after Open(next) has made another window visible (matching PopOutNow and Restore).
        // When closing the last view (no other views remain), keep the main window visible and unbound in its "No views yet" empty state.
        var nextShared = NextShared(ws);
        var next = _recent.FirstOrDefault(v => Other(v) && !v.Parked) ?? _recent.FirstOrDefault(Other) ?? Views.FirstOrDefault(Other);
        if (onScreen && w!.Shared)
        {
            if (nextShared != null) w.SwitchTo(nextShared);
            else if (hasOther) w.Unbind();
            else { w.Unbind(); w.EnterCompactEmpty(); }
        }
        ViewWindow? host;
        if (next != null)
        {
            host = shown ? Open(w!.Shared && nextShared != null ? nextShared : next)
                : TaskbarRules.PickUndoHost(
                    _recent.Where(Other).Select(HostWindowOf).OfType<ViewWindow>()
                        .Concat(AllWindows.Where(v => v.View != ws)),
                    v => ((IViewHost)v).IsShown);
        }
        else
        {
            host = shown
                ? (w is { Shared: true } ? w : OpenEmptyMain())
                : (_main is IViewHost { IsShown: true } ? _main : null);
        }
        if (onScreen && w!.Shared && w.View == null && hasOther)
            HideMainIfOtherVisible(w, "delete view left no docked view", keepToast: true);
        if (w != null && !w.Shared) DeletePopped(ws, w);
        else { ws.Tabs.Clear(); ForgetView(ws); Save(); } // its tabs are gone (or it never had a window this run)
        if (host != null) host.ShowToast(text, "Undo", () => Restore(closed));
        else _tray?.Notify(text, "to undo", () => Restore(closed), TimeSpan.FromSeconds(10));
    }

    /// Undo: the view comes back with its name, colour, window placement, title-bar setting, web tabs and
    /// closed workbooks and emails. App windows
    /// that were closed stay closed, and ones given back stay on the desktop.
    void Restore(ClosedView c)
    {
        if (Quitting || Views.Any(v => v.Id == c.Id)) return;
        // Its colour went to a view made meanwhile: take the next free one.
        var colour = Views.Any(v => v.Colour == c.Colour) ? ViewColours.NextFree(Views.Select(v => v.Colour)) : c.Colour;
        var ws = new Workspace(c.Name)
        {
            Id = c.Id, Colour = colour, Placement = c.Placement, ShowTitleBars = c.ShowTitleBars,
            // A popped-out view comes back in its own window, open or closed to the tray as it was.
            PoppedOut = c.PoppedOut, IsOpen = c.PoppedOut && c.IsOpen,
            Layout = c.Layout, FocusedPane = c.FocusedPane, // its split comes back too; each tab keeps its pane (ToTab)
            NamedFromTask = c.NamedFromTask, // before Views.Insert: CollectionChanged runs Outlook Ensure immediately
        };
        ws.LinkedTasks.AddRange(TaskLinks.FilterForRestore(Views, c.LinkedTasks));
        foreach (var g in c.Collapsed) ws.CollapsedGroups.Add(g);
        foreach (var t in c.Tabs)
            if (t.ToTab() is { } tab)
            {
                ShownRules.Back(ws, tab, tab.PaneId); // its saved pane, else the first
                ws.Tabs.Add(tab);
            }
        if (c.EmailPanel is { } e) Settings.Current.EmailPanel[c.Id] = e;
        if (c.SidebarExpanded is { } x) Settings.Current.SidebarExpanded[c.Id] = x;
        if (c.EmailPanel != null || c.SidebarExpanded != null) Settings.Current.Save();
        Views.Insert(Math.Min(c.Index, Views.Count), ws);
        EnforceGlobalPinCap(trimLast: ws);
        if (ws.PoppedOut && !ws.IsOpen) { Save(); return; } // back in the tray and menu only
        Open(ws); // in front: the main window switches to it, or its own window opens; saves
        if (ws.PoppedOut && _main is { IsVisible: true, View: null }) HideMainIfOtherVisible(_main, "restore popped-out view");
    }

    // ───────────── System window events (drag & drop, closed windows) ─────────────

    void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // An exception escaping a WinEvent callback would take Focus down; log it and carry on.
        try { HandleWinEvent(evt, hwnd, idObject, idChild); }
        catch (Exception ex) { Store.Log($"win event 0x{evt:X} failed: {ex}"); }
    }

    void HandleWinEvent(uint evt, IntPtr hwnd, int idObject, int idChild)
    {
        if (!EventRules.OfWindow(hwnd, idObject, idChild)) return;
        _ages.Arrived(evt, hwnd); // first, so nothing below can skip it
        // High-frequency system-wide event: skip non-attached windows before any Win32 lookup.
        if (evt == TabNative.EVENT_OBJECT_NAMECHANGE && !_attached.Contains(hwnd)) return;
        // On every event, before Decide can skip it: a stale record could block SaveGivenBack, and the first event
        // of a window that reuses a handle is rarely a destroy. At most the handle's pid is looked up.
        ForgetLeftJoin(hwnd, evt == Native.EVENT_OBJECT_DESTROY ? LeftLook.Destroyed : LeftLook.Look);
        // Hands off (Decision 18): nothing but the handle's pid is asked for until EventRules says it may be, whether
        // Focus holds the window or not (_attached can be stale). Its coming to the front is still noted, as Focus's
        // own views lost the front: whatever gets the handle then only compares it, or checks it first. No lambdas
        // here: each would be allocated on every event.
        var go = EventRules.Decide(evt, hwnd, _closing.ContainsKey(hwnd), _seen ??= Seen, Native.IsChildWindow, _attached.Contains(hwnd));
        _ages.Decided(evt, hwnd, go);
        switch (go)
        {
            case EventGo.Skip: return;
            case EventGo.Destroyed: ForgetDestroyed(hwnd); return;
            case EventGo.Front: NoteForeground(hwnd); ForegroundChanged?.Invoke(hwnd); return;
            case EventGo.DragOver: if (hwnd == _dragHwnd) CancelDrag(); return;
        }
        if (evt == TabNative.EVENT_OBJECT_SHOW) { Efficiency.WindowShown(hwnd); NoteShownForRestore(hwnd); }
        switch (evt)
        {
            // A window made during a browser tab's move may be that tab's: nothing joins it by itself. Restore
            // only notes when it was made, for its scan after the move.
            case Native.EVENT_OBJECT_CREATE when KeptForMove(hwnd):
                NoteCreatedForRestore(hwnd);
                break;
            case TabNative.EVENT_OBJECT_SHOW when !_attached.Contains(hwnd) && !_born.ContainsKey(hwnd) && KeptForMove(hwnd):
                break;
            case Native.EVENT_OBJECT_CREATE:
                NoteCreatedForRestore(hwnd);
                NoteCreated(hwnd);
                NoteCreatedByOther(hwnd);
                NoteCreatedForRule(hwnd);
                OutlookMainWindow.NoteCreated(hwnd);
                break;

            // An app showed its own window while it isn't its view's tab on screen (e.g. a hidden view's):
            // hide it again, once the current action is done (our own showing sets the active tab first).
            case TabNative.EVENT_OBJECT_SHOW when _attached.Contains(hwnd) && _reshown.Add(hwnd):
                Application.Current.Dispatcher.BeginInvoke(() => HideIfNotShown(hwnd), DispatcherPriority.Background);
                break;
            case TabNative.EVENT_OBJECT_SHOW when _born.ContainsKey(hwnd):
                NoteShown(hwnd);
                break;
            case TabNative.EVENT_OBJECT_SHOW when !_attached.Contains(hwnd):
                NoteShownForLaunchpad(hwnd);
                if (_attached.Contains(hwnd)) break;
                NoteShownByOther(hwnd);
                NoteShownForRule(hwnd); // after: a window Decision 7 noted is decided there, rule first (JoinLater)
                break;
            case Native.EVENT_SYSTEM_FOREGROUND:
                RememberPopped(); // a snap (Win+Arrow) or move made without a move loop: before a minimise hides it
                NoteForeground(hwnd);
                ArmManualDrag(hwnd); // a click that brought it to the front may start dragging it
                ForegroundChanged?.Invoke(hwnd);
                // Backup activation path for Windows 11 taskbar tab proxies: act ONLY if the proxy is STILL
                // the foreground window when the dispatched callback runs (rejecting stale out-of-context
                // foreground events that could otherwise switch back to an earlier card).
                if (_main?.TaskbarProxyView(hwnd) is { } proxyWs)
                {
                    Store.Log($"taskbar tab EVENT_SYSTEM_FOREGROUND: \"{proxyWs.Name}\" hwnd=0x{hwnd.ToInt64():X}");
                    Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                    {
                        if (Quitting || _main == null || !Views.Contains(proxyWs) || _main.TaskbarProxyView(hwnd) != proxyWs)
                            return;
                        if (Native.GetForegroundWindow() != hwnd) return;
                        if (_main.View == proxyWs && ((IViewHost)_main).IsShown)
                            _main.ReclaimForegroundFromProxy();
                        else
                            _main.ActivateTaskbarProxy(hwnd, "taskbar tab foreground");
                    });
                }
                // Some single-instance apps call SetForegroundWindow without a fresh EVENT_OBJECT_SHOW (or right after):
                // route a hidden attached window through the same wake/re-hide check.
                if (_attached.Contains(hwnd) && !ShowingAll && FindWindowTab(hwnd) is { Tab.GivenBack: false } fgTab)
                {
                    var onScreen = OnScreen(fgTab.Ws, fgTab.Tab);
                    if (onScreen && Native.GetForegroundWindow() == hwnd) RecordTabVisit(fgTab.Ws, fgTab.Tab);
                    if (!onScreen && _reshown.Add(hwnd))
                        Application.Current.Dispatcher.BeginInvoke(() => HideIfNotShown(hwnd), DispatcherPriority.Background);
                }
                break;
            // A hidden browser tab's title changed (e.g. a silent link open into an existing SW_HIDE browser window
            // without EVENT_OBJECT_SHOW / EVENT_SYSTEM_FOREGROUND): coalesce a check on the UI dispatcher.
            case TabNative.EVENT_OBJECT_NAMECHANGE when _attached.Contains(hwnd) && !ShowingAll
                && FindWindowTab(hwnd) is { Tab.GivenBack: false } namedTab
                && !OnScreen(namedTab.Ws, namedTab.Tab)
                && HiddenBrowserRule.IsBrowserProcess(namedTab.Tab.ExeFile ?? namedTab.Tab.Process)
                && _nameChanged.Add(hwnd):
                Application.Current.Dispatcher.BeginInvoke(() => CheckHiddenTitleChange(hwnd), DispatcherPriority.Background);
                break;
            case ManualDrag.EVENT_SYSTEM_CAPTURESTART:
                ArmManualDrag(hwnd);
                break;

            // Closed to the tray: give the window back where it was, still hidden, and drop the tab.
            case TabNative.EVENT_OBJECT_HIDE when IsClosePending(hwnd):
                if (FindWindowTab(hwnd) is { } hidden)
                {
                    // Hidden by the app, so give it back hidden. An admin window with no helper stays a tab:
                    // only the helper can give it back.
                    if (hidden.Tab.Saved.ReleaseHidden())
                    {
                        var hadOther = HasOtherAttachedSamePid(hidden.Tab.Saved.Pid, hidden.Tab.Hwnd);
                        ForgetWindow(hidden.Ws, hidden.Tab);
                        CheckOfficeCrashForTab(hidden.Tab, wasClosing: true, hadOther, Environment.TickCount64);
                    }
                    else { _closing.Remove(hwnd); Store.Log($"closed to the tray 0x{hwnd.ToInt64():X} [{hidden.Tab.Process}]: no admin helper, tab kept"); }
                }
                else _closing.Remove(hwnd);
                break;

            case Native.EVENT_SYSTEM_MOVESIZESTART:
            {
                var app = Native.IsAppWindow(hwnd);
                Native.GetCursorPos(out var c);
                var moving = app && Native.IsMoveGrab(hwnd, c);
                Store.Log($"drag start [{Native.GetProcessName(hwnd)}] \"{Native.GetTitle(hwnd)}\" app={app} move={moving}");
                _manual.Disarm();
                if (_manualDrag)
                {
                    // The app handed its own drag to Windows' move loop: carry on with the same strip.
                    if (hwnd == _dragHwnd && moving) { _manualDrag = false; return; }
                    CancelDrag();
                }
                if (!moving || IgnoredDrag(hwnd) || PoppedOut(hwnd)) return;
                _dragHwnd = hwnd;
                _dragStartCursor = c;
                _stripShown = false;
                NoteHelperDrag(hwnd);
                _dragTimer.Start();
                break;
            }

            case Native.EVENT_SYSTEM_MOVESIZEEND:
                Store.Log($"drag end [{Native.GetProcessName(hwnd)}] tracked={hwnd == _dragHwnd} strip={_stripShown}");
                if (hwnd != _dragHwnd || _manualDrag)
                {
                    // An attached window resized from its own edge (not a drag Focus tracks): put it back
                    // in its layout, so it never stays a different size from the content area.
                    if (_dragHwnd == IntPtr.Zero && FindWindowTab(hwnd) is { } sized) HostOf(sized.Ws)?.WindowMoved(hwnd);
                    return;
                }
                EndDrag(hwnd);
                break;
        }
    }

    Func<IntPtr, long, ZSeen?>? _seen; // Seen, kept so no event allocates it

    /// What the Hands off list says of any window, by its pid and exe name alone. Being held only counts for an
    /// unknown name, and only with the pid it was held with: only a handle in _attached has its tab looked up.
    ZSeen? Seen(IntPtr hwnd, long maxAgeMs) => HandsOff.Look(hwnd,
        _attached.Contains(hwnd) && FindWindowTab(hwnd) is { Tab: { Released: false } t } ? t.Saved.Pid : 0, maxAgeMs);

    /// For a handle an event left for later: the first use of it after each wait (EventRules.StillThere).
    bool StillThere(IntPtr hwnd, long maxAgeMs = ExeNameCache.MaxAgeMs) =>
        EventRules.StillThere(hwnd, maxAgeMs, _seen ??= Seen, Native.IsWindow);

    /// A destroy event of a window or child window, which may be gone, still open or already another app's. So Focus
    /// only looks its handle up in its own lists. Gone and ForgetWindow check it before they use it.
    void ForgetDestroyed(IntPtr hwnd)
    {
        _ages.Forget(hwnd);
        _tabMoves.Gone(hwnd, Native.GetPid, pid => HandsOff.LookPid(pid, 0), Native.IsWindow);
        CheckOutlookTabsSoon();
        if (_attached.Contains(hwnd) && FindWindowTab(hwnd) is { } f) ForgetWindow(f.Ws, f.Tab, destroyed: true);
        _born.Remove(hwnd);
        _ruleCreated.Remove(hwnd);
        _crashSuppressLogged.Remove(hwnd);
        _cross.Destroyed(hwnd);
    }

    /// A popped-out tab's window (Decision 19): dragging it moves it, as any app window; no drop strip. Its
    /// tab moves it to another view.
    bool PoppedOut(IntPtr hwnd) => FindWindowTab(hwnd) is { Tab.PoppedOut: true };

    /// Every popped-out window Focus shows: remember where it is now (WindowTab.RememberPop).
    internal void RememberPopped()
    {
        foreach (var t in Views.SelectMany(v => v.Tabs).OfType<WindowTab>())
            if (t.PoppedOut) t.RememberPop();
    }

    void ArmManualDrag(IntPtr hwnd)
    {
        if (_dragHwnd != IntPtr.Zero || hwnd == IntPtr.Zero) return;
        _manual.Arm(hwnd);
        if (_manual.Armed) _dragTimer.Start(); // DragTick unhooks it once the button is up
    }

    /// An app started moving its own window: track it like a system drag until the button is released.
    void BeginManualDrag(IntPtr hwnd, Native.POINT buttonDownAt)
    {
        if (_dragHwnd != IntPtr.Zero || IgnoredDrag(hwnd) || PoppedOut(hwnd)) return;
        _dragHwnd = hwnd;
        _manualDrag = true;
        _buttonUpAt = 0;
        _dragStartCursor = buttonDownAt;
        _stripShown = false;
        _dragTimer.Start();
    }

    /// The drag of hwnd ended (move-end, or the button released on a manual drag): drop it on the
    /// target under the cursor, if any.
    void EndDrag(IntPtr hwnd, Native.POINT? dropAt = null)
    {
        _dragTimer.Stop();
        _dragHwnd = IntPtr.Zero;
        _dragAdmin = default;
        if (_helperStrip == hwnd) _helperStrip = IntPtr.Zero;
        var manual = _manualDrag;
        _manualDrag = false;
        var dropped = false;
        var refused = false; // its move was: it may be another app's window by now, so it isn't placed again
        if (_stripShown)
        {
            _stripShown = false;
            Native.GetCursorPos(out var p);
            var refusal = _strip.Refusal;
            var (hit, onStrip, target) = _strip.Finish(dropAt ?? p);
            // A window Focus won't take (an admin app's, say) gets a strip whose targets are dimmed and never
            // highlight, so a drop on its header or between its targets is still a drop: say why (and, for an
            // admin window, offer the helper) rather than nothing at all.
            if (!hit && onStrip && refusal != null)
            {
                dropped = true;
                Store.Log($"drop on the strip off its targets [{Native.GetProcessName(hwnd)}]: taken as a drop (refused window)");
                Refuse(hwnd, "strip");
            }
            else if (!hit) Store.Log($"drag end [{Native.GetProcessName(hwnd)}]: released {(onStrip ? "on the strip between its targets" : "off the strip")}, nothing dropped");
            if (hit)
            {
                dropped = true;
                // Refused before New view makes a view it would leave empty; one made for a window that
                // then didn't attach goes again.
                if (!Refuse(hwnd, "strip"))
                {
                    void Add(Workspace ws) { if (!AddWindow(hwnd, ws, refusalChecked: true, manual: true)) refused = true; }
                    if (target != null) Add(target);
                    else if (!AddChecked(hwnd, null, manual: true, () =>
                    {
                        var made = AddWorkspace(ShortName(Native.GetTitle(hwnd)));
                        Add(made);
                        DropUnusedView(made);
                    })) refused = true;
                }
            }
        }
        // An attached window dragged somewhere else snaps back into place.
        if (!dropped && FindWindowTab(hwnd) is { } moved) HostOf(moved.Ws)?.WindowMoved(hwnd);
        // An app moving its own window may still act on mouse moves it queued before the release: place it again.
        if (manual && !refused) PlaceAgainSoon(hwnd);
    }

    async void PlaceAgainSoon(IntPtr hwnd)
    {
        try
        {
            await Task.Delay(300); // resumes on the UI thread (called from a dispatcher callback)
            if (!Quitting && FindWindowTab(hwnd) is { } t && StillThere(hwnd)) HostOf(t.Ws)?.WindowMoved(hwnd);
        }
        catch (Exception ex) { Store.Log($"place after manual drag failed: {ex}"); }
    }

    /// Stop tracking a drag without dropping anything.
    void CancelDrag()
    {
        _dragTimer.Stop();
        _dragHwnd = IntPtr.Zero;
        _dragAdmin = default;
        _manualDrag = false;
        if (_stripShown) { _stripShown = false; _strip.Hide(); }
    }

    // Windows with a re-hide or title-change check queued, coalescing bursts into one UI-thread check.
    readonly HashSet<IntPtr> _reshown = new();
    readonly HashSet<IntPtr> _nameChanged = new();
    readonly Dictionary<IntPtr, long> _lastHiddenAt = new();
    readonly Dictionary<IntPtr, long> _lastReshowToastAt = new();
    readonly Dictionary<IntPtr, string> _lastNotifiedTitle = new();
    readonly Dictionary<IntPtr, long> _lastTrayNotifyUntil = new();
    long _lastShellFocusAt;

    void ForgetReshow(IntPtr hwnd)
    {
        _nameChanged.Remove(hwnd);
        _lastHiddenAt.Remove(hwnd);
        _lastReshowToastAt.Remove(hwnd);
        _lastNotifiedTitle.Remove(hwnd);
        _lastTrayNotifyUntil.Remove(hwnd);
    }

    ViewWindow? ShownHost() =>
        FrontWindow is { IsVisible: true } front && ((IViewHost)front).IsShown ? front
        : AllWindows.FirstOrDefault(v => v.IsVisible && ((IViewHost)v).IsShown);

    void HideIfNotShown(IntPtr hwnd)
    {
        _reshown.Remove(hwnd);
        if (Quitting || !_attached.Contains(hwnd) || FindWindowTab(hwnd) is not { } f || f.Tab.GivenBack) return;
        if (f.Tab.Saved.ViaHelper) return; // admin windows are never hidden (WindowOps.Hide)
        if (!StillThere(hwnd)) return;
        if (ShowingAll || OnScreen(f.Ws, f.Tab)) return; // Show all windows: every window may be up
        var lastInputAt = Native.LastInputAt();
        var now = Environment.TickCount64;
        var lastHiddenAt = _lastHiddenAt.GetValueOrDefault(f.Tab.Hwnd, HiddenBrowserRule.Never);
        var lastInputAge = now - lastInputAt;
        var fg = Native.GetForegroundWindow();
        var shellRecent = _lastShellFocusAt != 0 && now - _lastShellFocusAt <= HiddenWakeRule.InputWindowMs;
        var userTriggered = fg == hwnd || shellRecent;
        var proc = f.Tab.ExeFile ?? f.Tab.Process;
        var isBrowser = HiddenBrowserRule.IsBrowserProcess(proc);
        var officeLaunchInFlight = NewWindowRule.IsOfficeProcess(proc)
            && HasActiveOfficeLaunchForOtherView(f.Ws);
        var focusHostVisible = ShownHost() != null;
        if (HiddenWakeRule.ShouldSwitchToView(
                _hotkeys?.IsQuietInFront() == true,
                userTriggered,
                now,
                lastHiddenAt,
                lastInputAge,
                officeLaunchInFlight,
                isBrowser,
                shellRecent,
                focusHostVisible))
        {
            Store.Log($"wake hidden window 0x{hwnd.ToInt64():X} [{f.Tab.Process}] -> switch to view \"{f.Ws.Name}\"");
            Open(f.Ws);
            HostWindowOf(f.Ws)?.Select(f.Tab, cause: "app activated");
            return;
        }
        Store.Log($"re-hide {hwnd}: shown by its app while not on screen");
        HideWindow(f.Tab, recordHidden: false);
        NotifyHiddenBrowser(f);
    }

    void NotifyHiddenBrowser((Workspace Ws, WindowTab Tab) f)
    {
        var proc = f.Tab.ExeFile ?? f.Tab.Process;
        var host = ShownHost();
        var now = Environment.TickCount64;
        var lastHiddenAt = _lastHiddenAt.GetValueOrDefault(f.Tab.Hwnd, HiddenBrowserRule.Never);
        var lastNotifiedAt = _lastReshowToastAt.GetValueOrDefault(f.Tab.Hwnd, HiddenBrowserRule.Never);
        if (!HiddenBrowserRule.ShouldNotify(
                HiddenBrowserRule.IsBrowserProcess(proc),
                _hotkeys?.IsQuietInFront() == true,
                host != null || _tray != null,
                now,
                lastHiddenAt,
                lastNotifiedAt))
            return;
        if (StillThere(f.Tab.Hwnd)) f.Tab.RefreshTitle();
        _lastReshowToastAt[f.Tab.Hwnd] = now;
        if (!string.IsNullOrWhiteSpace(f.Tab.Title)) _lastNotifiedTitle[f.Tab.Hwnd] = f.Tab.Title.Trim();
        ShowHiddenBrowserNotification(f, host, now);
    }

    void CheckHiddenTitleChange(IntPtr hwnd)
    {
        _nameChanged.Remove(hwnd);
        if (Quitting || !_attached.Contains(hwnd) || FindWindowTab(hwnd) is not { } f || f.Tab.GivenBack) return;
        if (f.Tab.Saved.ViaHelper) return; // admin windows are never hidden (WindowOps.Hide)
        if (!StillThere(hwnd)) return;
        if (ShowingAll || OnScreen(f.Ws, f.Tab)) return;
        var proc = f.Tab.ExeFile ?? f.Tab.Process;
        if (!HiddenBrowserRule.IsBrowserProcess(proc)) return;
        var previousTitle = f.Tab.Title;
        var newTitle = Native.GetTitle(hwnd);
        if (!string.IsNullOrWhiteSpace(newTitle)) f.Tab.Title = newTitle;
        var lastInputAt = Native.LastInputAt();
        var now = Environment.TickCount64;
        var lastInputAge = now - lastInputAt;
        var host = ShownHost();
        var lastNotifiedAt = _lastReshowToastAt.GetValueOrDefault(f.Tab.Hwnd, HiddenBrowserRule.Never);
        var lastNotifiedTitle = _lastNotifiedTitle.GetValueOrDefault(f.Tab.Hwnd);
        if (!HiddenBrowserRule.ShouldNotifyTitleChange(
                isBrowser: true,
                quietInFront: _hotkeys?.IsQuietInFront() == true,
                hostOrTrayAvailable: host != null || _tray != null,
                previousTitle: previousTitle,
                currentTitle: newTitle,
                lastInputAgeMs: lastInputAge,
                nowMs: now,
                lastNotifiedAtMs: lastNotifiedAt,
                lastNotifiedTitle: lastNotifiedTitle))
            return;
        _lastReshowToastAt[f.Tab.Hwnd] = now;
        _lastNotifiedTitle[f.Tab.Hwnd] = newTitle.Trim();
        ShowHiddenBrowserNotification(f, host, now);
    }

    void ShowHiddenBrowserNotification((Workspace Ws, WindowTab Tab) f, ViewWindow? host, long now)
    {
        var sameView = host != null && host.View == f.Ws;
        var proc = f.Tab.ExeFile ?? f.Tab.Process;
        var name = HiddenBrowserRule.FriendlyName(proc);
        var msg = HiddenBrowserRule.ToastMessage(name, f.Ws.Name, sameView);
        var action = HiddenBrowserRule.ActionLabel(sameView);
        var targetWs = f.Ws;
        var targetTab = f.Tab;
        var dotColor = ParseViewColour(targetWs.Colour);
        Action switchAction = null!;
        switchAction = () =>
        {
            _lastTrayNotifyUntil.Remove(targetTab.Hwnd);
            host?.HideToast(switchAction);
            if (Quitting || !Views.Contains(targetWs) || !targetWs.Tabs.Contains(targetTab) || targetTab.GivenBack) return;
            if (Open(targetWs, "hidden browser toast") is IViewHost h) h.ShowTab(targetWs, targetTab, "hidden browser toast");
        };
        if (host != null)
            host.ShowToast(msg, action, switchAction, HiddenBrowserRule.ToastDuration, prominent: true, dotColor: dotColor);
        if ((host == null || HostInFront(Native.GetForegroundWindow()) == null)
            && _tray != null
            && (!_lastTrayNotifyUntil.TryGetValue(f.Tab.Hwnd, out var until) || now > until))
        {
            if (_tray.Notify(msg, HiddenBrowserRule.TrayClickTo(sameView), switchAction, HiddenBrowserRule.ToastDuration))
                _lastTrayNotifyUntil[f.Tab.Hwnd] = now + (long)HiddenBrowserRule.ToastDuration.TotalMilliseconds;
        }
    }

    static Color? ParseViewColour(string? hex)
    {
        try { return hex != null && ColorConverter.ConvertFromString(hex) is Color c ? c : null; }
        catch { return null; }
    }

    /// Every 33 ms during a drag. An exception escaping a timer tick would take Focus down (dropping a
    /// window runs AddWindow): log it and stop tracking the drag, so it doesn't fail again every tick.
    void DragTick()
    {
        var dragged = _dragHwnd; // the only window DragStep drops (EndDrag clears _dragHwnd before AddWindow)
        try { DragStep(); }
        catch (Exception ex)
        {
            Store.Log($"drag tick failed: {ex}");
            GiveBackUntabbed(dragged, "drag tick failed");
            try { _manual.Disarm(); CancelDrag(); }
            catch (Exception again) { Store.Log($"drag cancel failed: {again.Message}"); _dragTimer.Stop(); }
        }
    }

    void DragStep()
    {
        if (_dragHwnd == IntPtr.Zero)
        {
            _manual.Tick(); // waiting to see if a window moves; unhooks once the button is up
            if (!_manual.Armed) _dragTimer.Stop();
            return;
        }
        // The dragged window closed mid-drag, so no MOVESIZEEND will come, or it may not be asked now: drop the
        // strip ourselves.
        if (!StillThere(_dragHwnd)) { CancelDrag(); return; }
        if (_manualDrag && !Native.PrimaryButtonDown)
        {
            // Drop once the app has let go of the mouse too, so it's done moving the window (busy apps lag).
            if (_buttonUpAt == 0)
            {
                _buttonUpAt = Environment.TickCount64;
                Native.GetCursorPos(out _buttonUpCursor);
            }
            if (ManualDrag.HoldsCapture(_dragHwnd) && Environment.TickCount64 - _buttonUpAt < CaptureWaitMs) return;
            EndDrag(_dragHwnd, _buttonUpCursor);
            return;
        }
        _buttonUpAt = 0;
        Native.GetCursorPos(out var p);
        if (!_stripShown)
        {
            // Wait until the cursor has really travelled, so a click on a title bar doesn't flash the strip.
            if (Math.Abs(p.X - _dragStartCursor.X) + Math.Abs(p.Y - _dragStartCursor.Y) < 12) return;
            if (_helperStrip == _dragHwnd || HelperStripLikely(_dragHwnd)) return; // the admin helper's own strip shows for it
            _strip.Refusal = StripRefusal(_dragHwnd);
            _strip.ShowAt(Views, p);
            _stripShown = true;
            Store.Log("strip shown");
        }
        _strip.UpdateHover(p);
    }

    static string ShortName(string title)
    {
        // "Budget.xlsx - Excel" -> "Budget.xlsx"
        var cut = title.LastIndexOf(" - ", StringComparison.Ordinal);
        var name = cut > 0 ? title[..cut] : title;
        return name.Length > 30 ? name[..30] : name;
    }

    // ───────────── Shutdown ─────────────

    /// Give every app window back (Quit or logoff), logging each one to debug.log.
    public void ReleaseAll(string why)
    {
        // Unhook first so EVENT_OBJECT_DESTROY can't change the tab lists while we walk them.
        foreach (var h in _hooks) Native.UnhookWinEvent(h);
        _hooks.Clear();
        DisposeAllOfficeCrashProbes();
        _manual.Disarm();
        _dragTimer.Stop();
        // Title-bar crops come off on threads of their own, so a busy app can't hold up Quit or logoff.
        WindowGuard.BackgroundClears = true;
        WindowGuard.StartLettingGo();
        try
        {
            var (guarded, owned, _) = WindowGuard.Counts();
            Store.Log($"{why}: giving windows back; {guarded} recorded, {owned} owned this run");
            // Its own try: a failure here mustn't skip the give-back below.
            try { Efficiency.RestoreAll("Focus lets go of every window"); } // before the windows show again
            catch (Exception ex) { Store.Log($"{why}: efficiency restore failed: {ex.Message}"); }
            foreach (var (ws, t) in Views.SelectMany(v => v.Tabs.OfType<WindowTab>().Select(t => (v, t))).ToList())
            {
                var what = $"0x{t.Hwnd.ToInt64():X} [{t.Process}] \"{t.Title}\" in \"{ws.Name}\"";
                try
                {
                    var before = t.Released ? "given back already" : "given back";
                    t.Release();
                    Store.Log($"{why}: {what}: {before}; {WindowGuard.OwnerNow(t.Hwnd)}; {t.Saved.TaskbarNote}");
                }
                catch (Exception ex) { Store.Log($"{why}: {what}: release failed: {ex.Message}"); }
            }
            _attached.Clear();
            // Admin windows: the helper gives each back (Release above, then ReleaseAll), before any host closes.
            try { AdminHelper.LetGo(line => Store.Log($"{why}: {line}"), HelperWindowStillOwned); }
            catch (Exception ex) { Store.Log($"{why}: admin helper release failed: {ex.Message}"); }
            try { LeaveAdminWindowsShown(why); } // no helper: they stay where they are, never hidden
            catch (Exception ex) { Store.Log($"{why}: admin windows: {ex.Message}"); }
            // Anything still recorded (e.g. a release that threw before Remove) gets one more Win32-only
            // try, then every window Focus owned this run is checked (GW_OWNER) and given back if it's still ours.
            WindowGuard.ReleaseRemaining(line => Store.Log($"{why}: {line}"));
            // A second at most; a crop still on after that keeps its record, and the next start removes it.
            WindowGuard.WaitForClears(1000);
            WindowGuard.SaveGivenBack(); // the kept records: the next start doesn't show their windows again
            // Windows given back hidden have had time to show: each one's taskbar button, once more.
            // 300 ms each at most (showing, then Explorer), well inside logoff's budget.
            WindowGuard.EnsureTaskbarButtons(line => Store.Log($"{why}: {line}"), 300);
            var (left, _, still) = WindowGuard.Counts();
            Store.Log($"{why}: windows given back; {still} still owned by Focus, {left} records left (crops pending)");
        }
        finally { WindowGuard.BackgroundClears = false; }
    }
}
