using System.Collections.ObjectModel;
using FocusApp.Outlook;
using FocusApp.Tasks;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FocusApp;

/// A window showing one view at a time (Decision 6): the shared main window, which switches between
/// every view not popped out, or a popped-out view's own window. Its ✕ only hides it; ViewManager
/// destroys it on Quit (a popped-out one also on Delete), after the windows it owns are given back.
public partial class ViewWindow : Window, IViewHost
{
    readonly ViewManager _views;
    ObservableCollection<Workspace> _workspaces => _views.Views;
    // App, email and web tabs of this view, in its three tab areas (Decision 1): top strip, left sidebar, bottom strip.
    readonly TabBar _top = new(TabArea.Top), _left = new(TabArea.Left), _bottom = new(TabArea.Bottom);
    TabBar[] Bars => [_top, _left, _bottom];
    bool _leftShown;
    // The view on screen. Null while a popped-out window is being deleted or docked back, and while
    // the main window is hidden with no view left to show (every view popped out).
    Workspace? _ws;
    IntPtr _hwnd;
    bool _destroying;
    bool _closeFromButton;
    bool _closeFromSysCommand;
    bool _inShowView;
    WindowTab? _placedBySwitch;
    bool _compactEmpty;
    bool _pendingCompactCenter;
    ViewWheel? _pillWheel;
    bool _pillWheelClosed;
    TaskbarTabs? _taskbarTabs;
    bool _taskbarButtonReady;

    /// The shared main window (switches views, placement in ViewManager.MainPlacement), not a popped-out one.
    public bool Shared { get; }
    public Workspace? View => _ws;
    internal bool IsTaskbarButtonReady => _taskbarButtonReady;
    internal bool HasTaskbarTabs => _taskbarTabs?.HasTabs == true;
    internal bool OwnsTaskbarProxy(IntPtr hwnd) => _taskbarTabs?.OwnsProxy(hwnd) == true;
    internal Workspace? TaskbarProxyView(IntPtr hwnd) => _taskbarTabs?.WorkspaceForProxy(hwnd);
    internal long TaskbarActivateGeneration => _taskbarTabs?.ActivateGeneration ?? 0;
    internal void ActivateTaskbarProxy(IntPtr hwnd, string cause) => _taskbarTabs?.RequestActivateProxy(hwnd, cause);
    internal void InvalidateTaskbarView(Workspace ws) => _taskbarTabs?.InvalidateView(ws);

    public ViewWindow(ViewManager views, Workspace? ws, bool shared)
    {
        _views = views;
        Shared = shared;
        InitializeComponent();
        Theme.Track(this);
        foreach (var list in Bars) WireList(list);
        // A closed tab's pane (build plan 5): Open, or Remove from view.
        ClosedPane.OpenRequested += c => { if (_ws != null) _views.Reopen(_ws, c, start: true); };
        ClosedPane.RemoveRequested += c => { if (_ws?.Tabs.Contains(c) == true) CloseTab(_ws, c); };
        // The content area shrinks when a tab strip or the rail shows, or the window resizes.
        Host.SizeChanged += (_, _) => { if (!_suppressHostResize) PositionActiveWindow(); };
        TopSlot.Content = _top;
        BottomSlot.Content = _bottom;
        InitSidebar(); // the left area lives in an overlay window (ViewWindow.Sidebar.cs)
        InitEdges(); // the shown app's resize edges are covered (ViewWindow.Edges.cs)
        InitPanes(); // one window per pane (ViewWindow.Panes.cs)
        InitPaneStrips(); // and a strip per pane (ViewWindow.PaneStrips.cs)
        InitToast(); // and the toast, which floats over the content area (ViewWindow.ToastOverlay.cs)
        InitTaskBar(); // active task timer badge + actions in TopRow (ViewWindow.TaskBar.cs)
        InitEmailStrip(); // compact icon-only email tabs on the right side of TopRow (ViewWindow.EmailStrip.cs)
        InitViewStrip(); // compact always-visible view strip above TopRow (ViewWindow.ViewStrip.cs)
        InitGlobalPins(); // compact icon-only global quick-jump pins beside SearchButton (ViewWindow.GlobalPins.cs)
        InitLaunchpad(); // empty-view launchpad ("Mini Desktop") in Host below ClosedPane & PaneLayer
        foreach (var bar in Bars) bar.ItemsChanged += UpdateAreas;
        foreach (var bar in Bars)
        {
            bar.DragHost = this; // drag tabs (or the selection) onto another area: ViewWindow.TabDrag.cs
            bar.GroupFolded += UnpickGroup;
            // Open only: the rest of a touchpad's wheel burst mustn't close it again.
            bar.OverviewAsked += () => { if (OverviewWindow.Current == null) _views.ToggleOverview("Ctrl+wheel"); };
            bar.BackAsked += () => _views.GoBack();
            bar.ForwardAsked += () => _views.GoForward();
        }
        TopRow.PreviewMouseDown += Chrome_PreviewMouseDown;
        ViewStripRow.PreviewMouseDown += Chrome_PreviewMouseDown;
        PreviewMouseUp += (_, _) => _mouseActivatePending = false;
        UpdateAreas();
        PopButton.Content = shared ? "" : ""; // open in new window / back to window
        PopButton.ToolTip = shared ? "Pop out this view: give it its own window" : "Pop back in this view: show it in the main window";
        AutomationProperties.SetName(PopButton, shared ? "Pop out this view" : "Pop back in this view");
        AutomationProperties.SetHelpText(PopButton, shared ? "Give this view its own window" : "Show this view in the main window");
        CloseButton.ToolTip = TaskbarRules.CloseTooltip(shared);
        AutomationProperties.SetHelpText(CloseButton, TaskbarRules.CloseHelpText(shared));
        if (ws != null) SwitchTo(ws);
        else
        {
            Title = "Focus";
            UpdateEmpty();
        }
        // Shown again (opened, or the first show): show the active tab (suppressed while ShowView runs its own pass).
        IsVisibleChanged += (_, _) => { if (IsVisible && !_inShowView) Resume(); };
        Loaded += (_, _) => { if (!_inShowView) Resume(); };
        PreviewMouseDown += (_, _) => ClearPillFocusRing();
        _views.ShowingAllChanged += ShowStepOut;
        Closed += (_, _) => _views.ShowingAllChanged -= ShowStepOut;
        _views.HistoryChanged += SyncBackButton;
        Closed += (_, _) => _views.HistoryChanged -= SyncBackButton;
        SyncBackButton();
        _views.Updates.Changed += SyncUpdatePill;
        SyncUpdatePill();
        // The wheel over the view pill steps through views like the view overlay's views half (ViewWheel). Only
        // in the shared window: a popped-out view's pill switching the main window's view would be confusing. It
        // steps from the view this window shows; a popped-out view it lands on comes to the front in its own window.
        if (shared)
        {
            var closed = false;
            var wheel = _pillWheel = new ViewWheel(_views, Dispatcher, () => closed, "view pill", () => _ws);
            Pill.PreviewMouseWheel += (_, e) =>
            {
                e.Handled = true;
                // Pressed: a click is under way. Renaming: the name box sits over the pill.
                if (!Pill.IsPressed) TurnPillWheel(e.Delta);
            };
            Pill.MouseLeave += (_, _) => wheel.Leave();
            if (Pill.ContextMenu is { } ctx)
                ctx.PreviewMouseWheel += (_, we) => DismissMenuOnWheel(ctx, we);
            Closed += (_, _) => { closed = _pillWheelClosed = true; wheel.Stop(); };
            void OnViewsChangedForEmpty(object? _, NotifyCollectionChangedEventArgs __) { if (_ws == null) UpdateEmpty(); }
            _views.Views.CollectionChanged += OnViewsChangedForEmpty;
            Closed += (_, _) => _views.Views.CollectionChanged -= OnViewsChangedForEmpty;
        }
        ShowStepOut();
    }

    /// Show all windows: the pill and title say "Not focused" instead of the view until a view is picked.
    void ShowStepOut()
    {
        var all = _views.ShowingAll;
        PillDot.Visibility = all || _ws == null ? Visibility.Collapsed : Visibility.Visible;
        PillName.Visibility = all ? Visibility.Collapsed : Visibility.Visible;
        PillStepOut.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        if (all) AutomationProperties.SetName(Pill, "Not focused: all windows are showing. Pick a view");
        else Pill.SetBinding(AutomationProperties.NameProperty, new System.Windows.Data.Binding(nameof(Workspace.Name)) { StringFormat = "View: {0}", FallbackValue = "No views" });
        if (all) Title = "Not focused - Focus";
        else Title = _ws != null ? $"{_ws.Name} - Focus" : "Focus";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        if (Shared && _ws == null) EnterCompactEmpty();
        else ApplyPlacement(Placement);

        LocationChanged += (_, _) => { if (_sizing.LayoutOnMove()) PositionActiveWindow(); }; // SizingGuard, sweep-perf 2
        SizeChanged += (_, _) => { PositionActiveWindow(); InvalidatePreviews(); };
        StateChanged += (_, _) =>
        {
            if (!IsLoaded) return; // ApplyPlacement's Maximized, before the first show
            if (WindowState == WindowState.Minimized)
            {
                // Minimizing makes Windows hide the windows we own; that is not an app closing to the tray.
                CancelSettledPreview();
                _views.ClearPendingCloses(this);
                _views.EndShowAll(); // Windows hides the owned windows anyway: leave "Not focused" too
                if (_ws != null) _ = Suspend(_ws);
            }
            else
            {
                if (_compactEmpty && _pendingCompactCenter) EnterCompactEmpty();
                if (!_inShowView) Resume();
                _taskbarTabs?.ReapplyActive();
                ScheduleSettledPreview();
            }
            SyncGlobalPinVisuals();
            SavePlacement();
            _views.Save();
        };
        Activated += (_, _) =>
        {
            ClearPillFocusRing();
            (_active as WindowTab)?.RefreshTitle();
            // Focus is in front: its active tab goes above any admin window shown behind it.
            if (HoldsAdminWindows()) RaiseShown(); // every pane's shown window
            if (_ws != null) { _views.Focused(_ws, recordVisit: !SuppressVisitOnActivate()); _views.RefreshMail(_ws); } // read/unread may have changed
            SyncGlobalPinVisuals();
        };
        Deactivated += (_, _) => ClearPillFocusRing();
        Deactivated += (_, _) => { _suppressVisitOnActivate = false; _mouseActivatePending = false; _pinClickWasForeground = null; };
        HwndSource.FromHwnd(_hwnd).AddHook(WndProc);
        RemoveCaption(); // after the hook: it answers the frame change
        InitThumbnails(); // taskbar thumbnail and Peek show the view (ViewWindow.Thumbnail.cs)
        if (Shared) _taskbarTabs = new TaskbarTabs(this, _views, _hwnd);
    }

    const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020, SC_CLOSE = 0xF060, WM_EXITSIZEMOVE = 0x0232, WM_SIZING = 0x0214;
    static readonly int WM_TASKBARCREATED = Native.RegisterWindowMessage("TaskbarCreated");
    static readonly int WM_TASKBARBUTTONCREATED = Native.RegisterWindowMessage("TaskbarButtonCreated");
    readonly SizingGuard _sizing = new();

    /// Raised after Explorer restarts (TaskbarCreated) while this window is visible.
    internal event Action? TaskbarCreated;

    /// Raised when Explorer creates this window's taskbar button (MSDN contract before ITaskbarList3 tab calls).
    internal event Action? TaskbarButtonCreated;

    /// Explorer restarted (TaskbarCreated): mark taskbar button not ready and notify listeners to drop
    /// stale COM interfaces and proxies until Explorer sends TaskbarButtonCreated for this window.
    protected virtual void OnTaskbarCreated()
    {
        _taskbarButtonReady = false;
        Store.Log($"view window ({(Shared ? "main" : "popped out")}) TaskbarCreated: waiting for TaskbarButtonCreated");
        TaskbarCreated?.Invoke();
    }

    /// Explorer created this window's taskbar button (TaskbarButtonCreated): re-enable DWM iconic bitmaps,
    /// invalidate previews, and notify listeners (e.g. tabbed taskbar thumbnails) to register tabs in order.
    protected virtual void OnTaskbarButtonCreated()
    {
        _taskbarButtonReady = true;
        IconicBitmaps.Enable(_hwnd);
        InvalidatePreviews();
        Store.Log($"view window ({(Shared ? "main" : "popped out")}) TaskbarButtonCreated");
        TaskbarButtonCreated?.Invoke();
    }

    /// An exception here would end Focus (during teardown or a display change, say): it is logged, once
    /// per message kind (WndProcFailures), and the message goes on to WPF and Windows as if not handled.
    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            if (TaskbarRules.ShouldHandleTaskbarCreated(WM_TASKBARCREATED, msg, IsVisible, _hwnd))
                OnTaskbarCreated();
            if (TaskbarRules.ShouldHandleTaskbarButtonCreated(WM_TASKBARBUTTONCREATED, msg, IsVisible, _hwnd))
                OnTaskbarButtonCreated();
            if (CaptionMessage(msg, wParam, lParam, out var result)) { handled = true; return result; }
            if (ThumbnailMessage(msg, lParam)) { handled = true; return IntPtr.Zero; }
            // Track SC_CLOSE (Alt+F4, system menu, taskbar close) so OnClosing logs the close source accurately.
            if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_CLOSE) _closeFromSysCommand = true;
            // Clear pending closes before the minimize hides our owned windows (StateChanged comes after), and
            // capture the shown app for the minimised window's taskbar preview while it is still on screen.
            if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_MINIMIZE)
            {
                _views.ClearPendingCloses(this);
                CaptureBeforeMinimize();
                _views.RememberPopped(); // Windows hides the owned popped-out windows before StateChanged (Decision 19)
            }
            if (msg == WM_SIZING) _sizing.Sizing();
            if (msg == WM_EXITSIZEMOVE)
            {
                if (_sizing.Exit()) PositionActiveWindow();
                SavePlacement();
                _views.Save();
            }
        }
        catch (Exception ex)
        {
            WndProcFailures.Log("view window", msg, ex);
            handled = false;
        }
        return IntPtr.Zero;
    }

    // ───────────── Switching views ─────────────

    /// Ensure this host owns the foreground before SwitchTo selects and foregrounds the next view's tab,
    /// without stealing focus when this host or one of its attached windows is already foreground.
    /// Always activates when foreground is one of our hidden taskbar proxies so _main comes to front.
    internal void PrepareForSwitch()
    {
        if (OwnsForeground() != true || OwnsTaskbarProxy(Native.GetForegroundWindow())) Activate();
    }

    /// Hands keyboard focus off a hidden taskbar proxy onto this view window and its active app tab.
    internal void ReclaimForegroundFromProxy()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        Activate();
        if (_active is WindowTab { Released: false } win && !win.PoppedOut
            && !win.Saved.ViaHelper && !HandsOff.Pid(win.Saved.Pid) && Native.IsWindow(win.Hwnd))
            Native.SetForegroundWindow(win.Hwnd);
    }

    /// Show another view here (the main window only, or the first bind): the new view's last active tab
    /// comes up first, then the old view's app windows hide (still owned by this window, so WindowGuard
    /// keeps them with the right host) and its pages collapse and suspend. Showing first avoids a flash
    /// of the empty content area.
    /// cause: why, for debug.log, when it isn't just to see the view.
    public void SwitchTo(Workspace next, string? cause = null)
    {
        if (next == _ws) return;
        _launchpadOpen = false;
        CancelSettledPreview();
        _placedBySwitch = null;
        var old = _ws;
        if (_renaming) EndRename(true);
        if (old != null)
        {
            old.ActiveTab = _active;
            _views.CaptureLeaving(old);
            CacheViewPreview(old);
            old.PropertyChanged -= ViewPropertyChanged;
            old.Tabs.CollectionChanged -= TabsChanged;
        }
        ClearPicks();
        NoteLeaving(_active);
        _ws = next;
        _active = null;
        if (_compactEmpty) ExitCompactEmpty();
        next.PropertyChanged += ViewPropertyChanged; // a rename from anywhere retitles the window
        next.Tabs.CollectionChanged += TabsChanged;
        Title = $"{next.Name} - Focus";
        Pill.DataContext = next;
        PillDot.Visibility = _views.ShowingAll ? Visibility.Collapsed : Visibility.Visible;
        foreach (var bar in Bars) bar.Workspace = next;
        BuildPanes(place: false);
        _views.RefreshMail(next); // at most every 10 s per view, so flicking through views doesn't queue lists
        AddressBar.Visibility = Visibility.Collapsed; // Activate shows it again for a web tab
        RefreshTaskBar();
        WatchEmailTabs(next);
        HideViewStripPeek();
        RefreshViewStrip();
        SyncGlobalPinVisuals();
        FlushChromeLayout();
        // Never a popped-out tab (Decision 19): those show as their own windows, below.
        var show = next.ActiveTab is { } a && next.Tabs.Contains(a) && !IsPopped(a) ? a : null;
        // No active tab (after a restart): the focused pane's first, so the saved focus and every pane's tab stay.
        Select(show ?? ShownRules.FocusedFirst(ShownLayout(), next.FocusedPane, Ordered().Where(t => !IsPopped(t)), t => t.PaneId)
            ?? next.Tabs.FirstOrDefault(t => !IsPopped(t)), remember: false, cause == null ? "view switch" : $"{cause}, view switch");
        if (_active is not WindowTab && ShownLayout() is Split)
        {
            if (_active is WebTab) FlushChromeLayout();
            PositionActiveWindow();
        }
        if (((IViewHost)this).IsShown && _active is WindowTab placedWin) _placedBySwitch = placedWin;
        UpdateEmpty();
        ApplySidePinned();
        if (old != null) _ = Suspend(old);
        ShowPoppedWindows();
        CheckTopmost(); // the old view's always-on-top app is hidden now
        InvalidatePreviews();
        _taskbarTabs?.SetActive(_ws);
        ScheduleSettledPreview();
    }

    /// What a tab list's clicks do: the three areas and each pane's strip (ViewWindow.PaneStrips.cs).
    void WireList(TabListBase list)
    {
        // A tab picked while every window is showing picks this view: Show all windows ends. Not while the pane
        // strips' selection follows the panes (SyncPaneStrips): that is no pick.
        list.Activated += t =>
        {
            if (_syncingStrips) return;
            Activate(t);
            _views.EndShowAll();
        };
        list.PressStarted = () => _pressCheck = _tabChecks;
        list.PressEnded = CheckClick;
        list.RemoveRequested += t => { if (_ws != null) CloseTab(_ws, t); };
        list.CloseRequested += CloseWindow;
        list.Reordered += () => _views.Save(); // web tab order is saved with the view
        list.MenuRequested += TabMenu;
        list.DraggedOut += DragOut;
        list.Clicked += t =>
        {
            ClearPicks(); // a plain click picks just that tab, as it shows it
            _anchor = t;
            if (t is WindowTab { PoppedOut: true, IsEmail: true } popped)
            {
                TogglePoppedVisible(popped);
                _views.EndShowAll();
                return;
            }
            // Shown in an unfocused pane: still selected in its strip, so no selection change shows it (review-256 Low 3).
            if (_ws != null && ShownRules.OtherPaneOf(_ws, t) is { } pane) FocusPane(pane);
            if (t is ClosedTab c && _ws != null) _views.Reopen(_ws, c);
        };
        list.PickRequested += Pick;
        list.EmptyClicked += () => ClearPicks();
    }

    internal void ClearPlacedBySwitch() => _placedBySwitch = null;

    /// Stop showing the current view here: it moved to another window (pop out / pop back in), or the
    /// main window lost its last view. Its windows are not touched: the caller re-owns or released them.
    /// A main window left without a view is hidden; the next Open switches it to one.
    public void Unbind()
    {
        CancelSettledPreview();
        _placedBySwitch = null;
        if (_ws is not { } old) return;
        if (_renaming) EndRename(true);
        old.PropertyChanged -= ViewPropertyChanged;
        old.Tabs.CollectionChanged -= TabsChanged;
        old.ActiveTab = _active;
        ClearPicks();
        _launchpadOpen = false;
        _ws = null;
        _active = null;
        foreach (var bar in Bars) bar.Workspace = null;
        BuildPanes();
        Pill.DataContext = null;
        PillDot.Visibility = Visibility.Collapsed;
        Title = _views.ShowingAll ? "Not focused - Focus" : "Focus";
        AddressBar.Visibility = Visibility.Collapsed;
        RefreshTaskBar();
        WatchEmailTabs(null);
        HideViewStripPeek();
        RefreshViewStrip();
        SyncGlobalPinVisuals();
        Launchpad.Unbind();
        UpdateEmpty();
        ApplySidePinned();
        _taskbarTabs?.SetActive(null);
    }

    /// The window's handle, made now if it isn't yet (before the first show), so windows can be re-owned
    /// by it first. Applies its placement (OnSourceInitialized).
    public IntPtr EnsureHandle() => _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).EnsureHandle();

    void Pop_Click(object sender, RoutedEventArgs e)
    {
        if (_ws is not { } ws) return;
        // After the click: popping back in destroys this window.
        Dispatcher.BeginInvoke(() => { if (Shared) _views.PopOut(ws); else _views.PopIn(ws); });
    }

    void ViewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Workspace.Name) && _ws != null) { Title = $"{_ws.Name} - Focus"; InvalidatePreviews(); }
    }

    // ───────────── Opening, hiding, placement ─────────────

    /// Open or raise this window. Hidden (✕, to the tray) while its monitor went away: placed again as at start, on
    /// the primary monitor (PlacementRules.ReplaceOnShow). Done once shown, so its maximised state changes as a shown
    /// window's does; it is off every screen until then.
    public void ShowView(bool place = true)
    {
        var wasHidden = !IsVisible && _hwnd != IntPtr.Zero;
        var wasShown = ((IViewHost)this).IsShown;
        _inShowView = true;
        try
        {
            Show();
            if (PlacementRules.ReplaceOnShow(wasHidden, Native.IsIconic(_hwnd),
                    Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONULL) != IntPtr.Zero))
            {
                if (_compactEmpty)
                {
                    Store.Log("view window (main) was on a monitor that is gone: placed again on the primary monitor");
                    EnterCompactEmpty();
                }
                else if (CurrentPlacement() is { } p)
                {
                    Store.Log($"view window ({(Shared ? "main" : "popped out")}) was on a monitor that is gone: placed again on the primary monitor");
                    if (p.Maximized) WindowState = WindowState.Normal; // its restored place is off screen too
                    ApplyPlacement(p); // maximised again there if it was
                }
            }
            if (!wasShown) FlushChromeLayout();
            BringToFront(place);
            if (!wasShown && IsLoaded && IsVisible && WindowState != WindowState.Minimized && _ws != null)
            {
                if (!_views.ShowingAll)
                    foreach (var v in _views.Views.Where(v => _views.HostWindowOf(v) == this).ToList())
                        foreach (var t in v.Tabs.OfType<WindowTab>())
                        {
                            if (t != _active && !(v == _ws && (t.PoppedOut || ShownHere(t)))) HideWindow(t);
                            else if (v == _ws && t.PoppedOut && t.PopHidden) HidePopped(t);
                        }
                if (place && _active is WebTab web) _ = ShowWeb(web);
                ShowPoppedWindows();
            }
        }
        finally { _inShowView = false; }
        ScheduleSettledPreview();
    }

    /// ✕ (popped-out view) or unbound main window while another Focus window is visible:
    /// hide its app windows, freeze its pages, hide the window. It stays alive
    /// so the windows it owns are never orphaned.
    public void HideView(string reason = "")
    {
        Store.Log($"view window ({(Shared ? "main" : "popped out")}) hide: {reason}");
        CancelSettledPreview();
        _taskbarButtonReady = false;
        _placedBySwitch = null;
        _views.EndShowAll(); // Suspend hides this view's windows: leave "Not focused" for every view
        if (_ws != null)
        {
            _views.CaptureLeaving(_ws);
            if (!Shared) _ws.IsOpen = false;
            _ = Suspend(_ws); // hides the app windows before its first await
        }
        Hide();
    }

    /// Show this window minimized on the taskbar without stealing focus (used before hiding the last visible
    /// popped-out window while main is hidden so Focus never has zero taskbar windows).
    internal void ShowMinimizedOnTaskbar(string reason)
    {
        if (IsVisible) return;
        Store.Log($"view window ({(Shared ? "main" : "popped out")}) show minimized on taskbar: {reason}");
        EnsureHandle();
        if (Shared && _ws == null) UpdateEmpty();
        var prevActivated = ShowActivated;
        ShowActivated = false;
        try
        {
            WindowState = WindowState.Minimized;
            Show();
        }
        finally { ShowActivated = prevActivated; }
    }

    /// Main window ✕ / WM_CLOSE: minimize to the taskbar instead of hiding to the tray,
    /// matching the — button (capture preview, remember popped-out windows, suspend on minimize).
    internal void MinimizeFromClose()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        CaptureBeforeMinimize();
        _views.RememberPopped();
        WindowState = WindowState.Minimized;
    }

    /// Suspend ws's app windows and web pages (e.g. when parking the last docked view while keeping main on the taskbar).
    internal void SuspendView(Workspace ws) => _ = Suspend(ws);

    /// Delete a popped-out view: its tabs are already released. Never the main window, which hosts other views.
    public void Destroy()
    {
        _destroying = true;
        _ws = null;
        Close();
    }

    /// Shown or restored: only the active tab's window comes back. Windows re-shows only the owned
    /// windows the minimize hid, and Suspend hid them all, so hide the rest again to be sure: every
    /// view's this window hosts (a view switched away from while minimized must not come back).
    void Resume()
    {
        if (_inShowView || !IsLoaded || !IsVisible || WindowState == WindowState.Minimized || _ws == null) return;
        // Not while every window is showing (Show all windows): picking a view hides them again.
        // The shown view's popped-out windows come back with it (Decision 19).
        if (!_views.ShowingAll)
            foreach (var v in _views.Views.Where(v => _views.HostWindowOf(v) == this).ToList())
                foreach (var t in v.Tabs.OfType<WindowTab>())
                {
                    if (t != _active && !(v == _ws && (t.PoppedOut || ShownHere(t)))) HideWindow(t);
                    else if (v == _ws && t.PoppedOut && t.PopHidden) HidePopped(t);
                }
        if (!_launchpadOpen)
        {
            if (_active is WebTab w) _ = ShowWeb(w);
            else PositionActiveWindow();
        }
        ShowPoppedWindows();
    }

    /// Remember where the window is (physical pixels). Minimized or compact empty: keep the last placement.
    public void SavePlacement()
    {
        if (_compactEmpty || (!Shared && _ws == null) || _hwnd == IntPtr.Zero || Native.IsIconic(_hwnd)) return;
        Placement = CurrentPlacement();
    }

    /// Where the window is now, as SavePlacement remembers it; null when minimized, compact empty, or not made yet.
    public ViewPlacement? CurrentPlacement()
    {
        if (_compactEmpty || (!Shared && _ws == null) || _hwnd == IntPtr.Zero || Native.IsIconic(_hwnd)) return null;
        var bounds = Placement?.Bounds;
        var mon = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST));
        var m = mon.rcMonitor;
        // Maximized: the restored bounds. rcNormalPosition is in workspace coordinates (relative to the
        // monitor's work area), so shift it to screen coordinates. Otherwise where it is now: a snapped
        // window's rcNormalPosition is its size before the snap, and it should reopen snapped.
        var wp = new Native.WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.IsZoomed(_hwnd) && Native.GetWindowRect(_hwnd, out var r))
            bounds = new PixelRect(r.Left, r.Top, r.Width, r.Height);
        else if (Native.GetWindowPlacement(_hwnd, ref wp))
        {
            var n = wp.rcNormalPosition;
            bounds = new PixelRect(n.Left + mon.rcWork.Left - m.Left, n.Top + mon.rcWork.Top - m.Top, n.Width, n.Height);
        }
        return new ViewPlacement
        {
            Bounds = bounds, Maximized = Native.IsZoomed(_hwnd), MonitorDevice = mon.szDevice,
            MonitorBounds = new PixelRect(m.Left, m.Top, m.Width, m.Height),
        }.Validated();
    }

    /// Before the first show (and in ShowView, once shown, when it lies on no monitor): put the window back where
    /// it was, inside a monitor that still exists, or on the primary monitor if that screen is gone (Decision 10).
    void ApplyPlacement(ViewPlacement? placement)
    {
        if (placement is not { } p) return;
        if (p.Bounds is { } b)
        {
            var r = new Native.RECT { Left = b.X, Top = b.Y, Right = b.X + b.Width, Bottom = b.Y + b.Height };
            var mon = Native.MonitorFromRect(ref r, Native.MONITOR_DEFAULTTONULL);
            var gone = mon == IntPtr.Zero;
            if (gone) mon = Native.MonitorFromPoint(default, Native.MONITOR_DEFAULTTOPRIMARY);
            var work = Native.MonitorInfo(mon).rcWork;
            const uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE;
            // First move: lands on the target monitor (WPF may rescale for its DPI) so the invisible
            // borders can be measured there. Then clamp the visible frame, not the outer rect, so a
            // window snapped to an edge doesn't creep inwards on every start. Its screen is gone: the
            // first move goes inside the primary's work area, or the clamped move would cross monitors
            // last and WPF would rescale it after.
            Native.SetWindowPos(_hwnd, IntPtr.Zero, gone ? work.Left : b.X, gone ? work.Top : b.Y, b.Width, b.Height, flags);
            var e = Native.InvisibleBorders(_hwnd);
            static PlacementRules.Edges Of(Native.RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
            var c = PlacementRules.Clamp(new(b.X, b.Y, b.X + b.Width, b.Y + b.Height), Of(work), Of(e));
            Native.SetWindowPos(_hwnd, IntPtr.Zero, c.Left, c.Top, c.Width, c.Height, flags);
        }
        // Only now, with the restored bounds placed: the window is still hidden (or, from ShowView, maximised in place), so WPF shows it
        // maximized (on this monitor) and the restored size stays the one set above.
        if (p.Maximized) WindowState = WindowState.Maximized;
    }

    /// Shrink and center the shared main window for the "No views yet" empty state without overwriting MainPlacement.
    public void EnterCompactEmpty()
    {
        if (!Shared) return;
        if (!_compactEmpty && _ws != null && IsVisible) SavePlacement();
        _compactEmpty = true;
        MinWidth = PlacementRules.EmptyMinWidthDip;
        MinHeight = PlacementRules.EmptyMinHeightDip;
        if (_hwnd != IntPtr.Zero && Native.IsIconic(_hwnd)) { _pendingCompactCenter = true; return; }
        _pendingCompactCenter = false;
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        CenterOnMonitor(PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip);
    }

    /// Restore normal workspace minimums and previous MainPlacement (or centered 1280x820) when leaving the 0-view state.
    void ExitCompactEmpty()
    {
        _pendingCompactCenter = false;
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        _compactEmpty = false;
        MinWidth = PlacementRules.DefaultMinWidthDip;
        MinHeight = PlacementRules.DefaultMinHeightDip;
        if (Placement is { } saved)
        {
            if (_hwnd != IntPtr.Zero) ApplyPlacement(saved);
        }
        else
        {
            CenterOnMonitor(PlacementRules.DefaultWidthDip, PlacementRules.DefaultHeightDip);
        }
    }

    IntPtr TargetMonitor()
    {
        if (Placement is { Bounds: { } b })
        {
            var r = new Native.RECT { Left = b.X, Top = b.Y, Right = b.X + b.Width, Bottom = b.Y + b.Height };
            var saved = Native.MonitorFromRect(ref r, Native.MONITOR_DEFAULTTONULL);
            if (saved != IntPtr.Zero) return saved;
        }
        if (_hwnd != IntPtr.Zero)
        {
            var current = Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST);
            if (current != IntPtr.Zero) return current;
        }
        return Native.MonitorFromPoint(default, Native.MONITOR_DEFAULTTOPRIMARY);
    }

    void CenterOnMonitor(int widthDip, int heightDip)
    {
        if (_hwnd == IntPtr.Zero)
        {
            Width = widthDip;
            Height = heightDip;
            return;
        }
        const uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE;
        var mon = TargetMonitor();
        var work = Native.MonitorInfo(mon).rcWork;
        if (Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST) != mon)
            Native.SetWindowPos(_hwnd, IntPtr.Zero, work.Left, work.Top,
                Math.Min(Math.Max(1, work.Width), widthDip), Math.Min(Math.Max(1, work.Height), heightDip), flags);
        var dpi = Native.GetDpiForWindow(_hwnd);
        var box = PlacementRules.CenteredBox(
            new Box(work.Left, work.Top, work.Right, work.Bottom),
            widthDip, heightDip, dpi > 0 ? dpi / 96.0 : 1.0);
        Native.SetWindowPos(_hwnd, IntPtr.Zero, box.Left, box.Top, box.Width, box.Height, flags);
    }

    /// The main window's placement is shared by all its views; a popped-out window's is its view's.
    ViewPlacement? Placement
    {
        get => Shared ? _views.MainPlacement : _ws?.Placement;
        set { if (Shared) _views.MainPlacement = value; else if (_ws != null) _ws.Placement = value; }
    }

    // ───────────── IViewHost: what the ViewManager asks of the window showing a view ─────────────

    IntPtr IViewHost.Handle => _hwnd;
    bool IViewHost.IsMinimized => WindowState == WindowState.Minimized || Native.IsIconic(_hwnd);
    bool IViewHost.IsShown => IsVisible && WindowState != WindowState.Minimized && !Native.IsIconic(_hwnd);
    Workspace? IViewHost.CurrentView => _ws;
    TabBase? IViewHost.ActiveTab => _active;

    void IViewHost.TabRemoving(TabBase tab) { if (_active == tab) _active = null; ForgetFrame(tab); }

    void IViewHost.ShowTab(Workspace ws, TabBase tab, string cause)
    {
        if (tab is WindowTab { PoppedOut: true } popped)
        {
            ExposePoppedPopup(popped);
            return;
        }
        // A quiet restore while this window is behind another Focus window: laid out, never given the keyboard.
        var outer = _noKeyboard;
        _noKeyboard = cause == StrayRule.BehindCause;
        try { Select(tab, cause: cause); }
        finally { _noKeyboard = outer; }
    }

    // Set while ShowTab shows a tab with StrayRule.BehindCause: PositionActiveWindow takes no keyboard then.
    bool _noKeyboard;

    // Floating emails open as popups without replacing _active. The host window comes up first (no placing
    // of the previous tab), then the new tab is placed and foregrounded in one pass: no second
    // PositionActiveWindow, no foreground bounce.
    void IViewHost.ShowAdded(Workspace target, WindowTab tab, string cause)
    {
        var alreadyPlaced = !tab.PoppedOut && ReferenceEquals(_placedBySwitch, tab) && ReferenceEquals(_active, tab) && ((IViewHost)this).IsShown;
        _placedBySwitch = null;
        if (target != _ws) SwitchTo(target, cause);
        if (alreadyPlaced)
        {
            if (OwnsForeground() != true) Activate();
            if (OwnsForeground() == true && Native.GetForegroundWindow() != tab.Hwnd)
                Native.SetForegroundWindow(tab.Hwnd);
            return;
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        if (!OwnsActiveForeground()) Activate();
        if (tab.PoppedOut)
        {
            tab.PopHidden = false;
            PlacePopped(tab, ContentRect());
            ShowPopped(tab, front: true);
            UpdateEmpty();
            return;
        }
        Select(tab, cause: cause);
    }

    void IViewHost.TabGone(Workspace ws, TabBase tab)
    {
        _placedBySwitch = null;
        if (_active == tab) _active = null;
        ForgetFrame(tab);
        var idx = ws.Tabs.IndexOf(tab);
        var pane = ShownRules.OtherPaneOf(ws, tab); // before the removal forgets its entry
        ws.Tabs.Remove(tab);
        if (ws == _ws && _active == null && !_leavingMany)
        {
            Select(Neighbor(ws, idx, tab), remember: false, "the shown tab went");
            SyncPaneStrips(); // no neighbour: Select does nothing, and the emptied pane's strip and hint still follow
        }
        else if (!_leavingMany) FillPane(ws, pane, idx, tab); // an unfocused pane's shown tab went
        UpdateEmpty();
    }

    void IViewHost.WindowMoved(IntPtr hwnd)
    {
        if (ShownWindowsHere().Any(w => w.Hwnd == hwnd)) PositionActiveWindow();
        // A popped-out window the user moved or resized stays there: remembered and saved, for a restart.
        else if (_views.FindWindowTab(hwnd) is { Tab: { PoppedOut: true } p } && p.RememberPop() != null) _views.Save();
    }

    void IViewHost.Reattached(Workspace ws, TabBase? wasActive, WindowTab? newActive)
    {
        if (ws != _ws) return; // a view not on screen here: its windows stay hidden until it's switched to
        _active = null;
        var select = newActive ?? (wasActive is WindowTab ? null : wasActive)
            ?? (_ws.ActiveTab is { } a && !IsPopped(a) ? a : null) ?? _ws.Tabs.FirstOrDefault(t => !IsPopped(t));
        foreach (var bar in Bars) bar.Select(null);
        SyncEmailSelection();
        SyncGlobalPinVisuals();
        Select(select, cause: "re-attached after a cancelled logoff");
        ShowPoppedWindows(place: true);
        UpdateEmpty();
    }

    // ───────────── Focus views (workspaces) ─────────────

    // When and where (screen pixels) the pill was last pressed. The first click opens the view
    // menu, which then swallows the second press, so the menu checks it against these the way
    // Windows does: press to press, within the double-click time and rectangle.
    long _pillPressAt;
    Point _pillPressPos;
    bool _renaming;
    bool _renameByKeyboard;
    bool _pillKeyboardNav;

    Style? PillFocusRing() => TryFindResource("FocusRingPill") as Style;

    void ClearPillFocusRing()
    {
        _pillKeyboardNav = false;
        Pill.FocusVisualStyle = null;
    }

    void Pill_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var show = PillFocusRule.ShowRingOnFocus(_pillKeyboardNav);
        _pillKeyboardNav = false;
        Pill.FocusVisualStyle = show ? PillFocusRing() : null;
    }

    void Pill_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ClearPillFocusRing();

    void PillContextMenu_Closed(object sender, RoutedEventArgs e) => ClearPillFocusRing();

    void Pill_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pillPressAt = Environment.TickCount64;
        _pillPressPos = Pill.PointToScreen(e.GetPosition(Pill));
    }

    bool IsSecondPress(Point screen) =>
        Environment.TickCount64 - _pillPressAt <= Native.GetDoubleClickTime()
        && Math.Abs(screen.X - _pillPressPos.X) * 2 <= Native.GetSystemMetrics(Native.SM_CXDOUBLECLK)
        && Math.Abs(screen.Y - _pillPressPos.Y) * 2 <= Native.GetSystemMetrics(Native.SM_CYDOUBLECLK);

    void TurnPillWheel(int delta)
    {
        if (!_pillWheelClosed && !_views.Quitting && !_renaming) _pillWheel?.Turn(delta);
    }

    /// Scrolling while a pill menu is open dismisses it and immediately steps views in the same direction.
    void DismissMenuOnWheel(ContextMenu menu, MouseWheelEventArgs we)
    {
        if (_pillWheel == null || _pillWheelClosed || _views.Quitting || _renaming || we.Delta == 0) return;
        we.Handled = true;
        menu.IsOpen = false;
        Dispatcher.BeginInvoke(() => TurnPillWheel(we.Delta));
    }

    /// The view menu: every view (dot, name, ✕ on hover, tab count; this one checked), then + New view.
    /// Built on each open so names, colours and counts are always current.
    void Pill_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = Pill, Placement = PlacementMode.Bottom };
        foreach (var v in _workspaces)
        {
            var item = new MenuItem
            {
                Header = ViewRow(v, menu), IsChecked = v == _ws, Tag = v, Opacity = v.Parked ? 0.6 : 1,
                ToolTip = v.Parked ? "Parked. Click to resume it." : null,
                InputGestureText = (v.Parked ? "Parked · " : "") + (v.TabCount == 1 ? "1 tab" : $"{v.TabCount} tabs")
                    + (_views.NewMailCount(v) is > 0 and var n ? $" · {n} new" : ""),
            };
            // The header is a panel, so the row needs its own name; the ✕ isn't focusable, so Delete stands in.
            AutomationProperties.SetName(item, v.Name);
            AutomationProperties.SetHelpText(item, item.InputGestureText + ". Delete closes this view.");
            // Decision 6: switching shows that view in the main window (or raises its popped-out window).
            if (v.Tabs.Count > 0) AddViewTabSubmenu(item, v);
            item.Click += (_, ce) => { if (ReferenceEquals(ce.OriginalSource, item) && !item.HasItems) _views.Open(v); };
            item.PreviewMouseLeftButtonUp += (_, me) => OpenViewFromParentRow(item, v, menu, me);
            menu.Items.Add(item);
        }
        if (_workspaces.Count > 0) menu.Items.Add(new Separator());
        var add = NewViewItem.Make();
        add.Click += (_, _) => NewView();
        menu.Items.Add(add);
        if (_workspaces.Count > 0)
        {
            // Also in the tray and the quick switcher; the key is named only where it's registered (AltGr digits aren't).
            var all = new MenuItem { Header = "Show all windows", IsChecked = _views.ShowingAll, InputGestureText = ViewMenuRules.ShowAllHint(_views.HotkeyRegistered(Hotkeys.DigitBase)) };
            all.Click += (_, _) => Dispatcher.BeginInvoke(_views.ShowAll); // after the menu has closed
            menu.Items.Add(all);
        }
        var settings = new MenuItem { Header = "Settings…" };
        settings.Click += (_, _) => Dispatcher.BeginInvoke(() => SettingsWindow.Open(this, _views)); // after the menu has closed
        menu.Items.Add(settings);
        // Enter switches views even when a tab submenu is attached; Delete closes the highlighted view (Decision 11).
        menu.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None
                && Keyboard.FocusedElement is MenuItem { Tag: Workspace enterView, HasItems: true })
            {
                ke.Handled = true;
                menu.IsOpen = false;
                Dispatcher.BeginInvoke(() => _views.Open(enterView));
                return;
            }
            if (ke.Key == Key.Delete && ke.IsRepeat) { ke.Handled = true; return; } // one view per press
            if (ke.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None || _workspaces.Count < 1
                || Keyboard.FocusedElement is not MenuItem { Tag: Workspace v }) return;
            ke.Handled = true;
            menu.IsOpen = false;
            Dispatcher.BeginInvoke(() => _views.CloseViewNow(v)); // after the menu has closed
        };
        menu.PreviewMouseLeftButtonDown += (_, me) =>
        {
            var p = me.GetPosition(Pill);
            var onPill = p.X >= 0 && p.Y >= 0 && p.X < Pill.ActualWidth && p.Y < Pill.ActualHeight;
            if (!onPill || !IsSecondPress(Pill.PointToScreen(p))) return;
            me.Handled = true;
            menu.IsOpen = false;
            BeginRename();
        };
        menu.PreviewMouseWheel += (_, we) => { if (!IsInSubmenu(we.OriginalSource as DependencyObject, menu)) DismissMenuOnWheel(menu, we); };
        menu.Closed += (_, _) => ClearPillFocusRing();
        menu.IsOpen = true;
    }

    /// Right-click: Rename, Colour ▸ palette, Split right/down, [Park view,] Close view[, Close view and windows].
    void Pill_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_ws is not { } ws) { e.Handled = true; return; }
        var menu = Pill.ContextMenu;
        menu.Items.Clear();
        AddViewOptions(menu, ws, withPark: true);
    }

    /// This view's options, in the pill's right-click menu: Rename, Colour ▸ palette,
    /// Split right/down, [Park view,] Close view[, Close view and windows].
    void AddViewOptions(ItemsControl menu, Workspace ws, bool withPark)
    {
        var rename = new MenuItem { Header = "Rename", InputGestureText = "F2" };
        rename.Click += (_, _) => BeginRename();
        menu.Items.Add(rename);
        if (Settings.Current.AllowTaskOpenViews && ws.Tabs.Count > 0)
        {
            var suggest = new MenuItem
            {
                Header = "Suggest name",
                ToolTip = "Suggest a short name from this view's tabs using Task's local AI",
            };
            suggest.Click += (_, _) => _ = _views.SuggestViewNameAsync(ws, auto: false);
            menu.Items.Add(suggest);
        }
        var colour = new MenuItem { Header = "Colour" };
        foreach (var (name, hex) in ViewColours.Palette)
        {
            var c = new MenuItem { Header = Dot(hex, name), IsChecked = ViewColours.Normalize(ws.Colour) == hex };
            AutomationProperties.SetName(c, name);
            c.Click += (_, _) => { ws.Colour = hex; _views.Save(); };
            colour.Items.Add(c);
        }
        menu.Items.Add(colour);
        // Split panes (fractal PR 4a): a one-pane view splits here; a split view's panes each have a ⋯ menu.
        AddViewSplitRows(menu, ws);
        menu.Items.Add(new Separator());
        if (withPark)
        {
            // Decision 17: sleep the view; opening it again resumes it.
            var park = new MenuItem { Header = "Park view", IsEnabled = _views.CanPark(ws),
                ToolTip = _views.CanPark(ws) ? "Close its saved files, emails and pages and put the rest to sleep; open it again to resume"
                    : "Park needs another view that isn't parked" };
            ToolTipService.SetShowOnDisabled(park, true);
            park.Click += (_, _) => Dispatcher.BeginInvoke(() => _views.Park(ws)); // after the menu has closed
            menu.Items.Add(park);
        }
        if (ws.LinkedTasks.Count > 0)
        {
            var forget = new MenuItem
            {
                Header = "Forget linked tasks",
                ToolTip = "Unlink tasks from this view (does not delete them in Task)",
            };
            forget.Click += (_, _) => _views.ForgetLinkedTasks(ws);
            menu.Items.Add(forget);
        }
        var close = new MenuItem { Header = "Close view", IsEnabled = _workspaces.Count >= 1 };
        // After the menu has closed: closing destroys a popped-out window, the menu's owner.
        close.Click += (_, _) => Dispatcher.BeginInvoke(CloseThisView);
        menu.Items.Add(close);
        if (!ws.Parked && CloseViewWindowsRule.ShowMenuItem(ws.Tabs.Any(t => t is WindowTab { CanCloseWindow: true, Released: false }), ws.Parked))
        {
            var closeAll = new MenuItem
            {
                Header = CloseNames.CloseViewAndWindows,
                IsEnabled = _workspaces.Count >= 1,
                ToolTip = "Close this view and politely close its app windows (apps prompt for unsaved work)",
            };
            closeAll.Click += (_, _) => Dispatcher.BeginInvoke(() => _ = _views.CloseViewAndWindowsAsync(ws));
            menu.Items.Add(closeAll);
        }
    }

    /// A view menu row: dot and name, tiny inline cached app-icon badges (up to 4 + +N), then a ✕ that closes
    /// that view (Decision 11). The ✕ shows on hover and on the current view's row.
    Grid ViewRow(Workspace v, ContextMenu menu)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "ViewName" });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "ViewBadges" });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Dot(v.Colour, v.Name));
        if (ViewIconBadges(v) is { } badges)
        {
            Grid.SetColumn(badges, 1);
            grid.Children.Add(badges);
        }
        var x = new Button
        {
            Margin = new Thickness(10, 0, 0, 0), IsEnabled = _workspaces.Count >= 1,
            ToolTip = $"Close view “{v.Name}”",
            Visibility = v == _ws ? Visibility.Visible : Visibility.Hidden,
        };
        x.SetResourceReference(StyleProperty, "TabCloseBtn");
        Grid.SetColumn(x, 2);
        grid.Children.Add(x);
        x.Click += (_, ce) =>
        {
            ce.Handled = true; // not a click on the row (which would open the view)
            menu.IsOpen = false;
            Dispatcher.BeginInvoke(() => _views.CloseViewNow(v)); // after the menu has closed
        };
        grid.Loaded += (_, _) =>
        {
            if (grid.Parent is not MenuItem item) return;
            item.MouseEnter += (_, _) => x.Visibility = Visibility.Visible;
            item.MouseLeave += (_, _) => { if (v != _ws) x.Visibility = Visibility.Hidden; };
        };
        return grid;
    }

    /// Up to 4 cached 14×14 tab icons/fallback glyphs plus "+N" overflow (never calls Win32).
    StackPanel? ViewIconBadges(Workspace v)
    {
        var tabs = _views.OrderedViewTabs(v);
        if (tabs.Count == 0) return null;
        var slice = AllAppsRules.SliceBadges(tabs);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var glyphs = (FontFamily)FindResource("Glyphs");
        foreach (var tab in slice.Visible)
        {
            if (tab.Icon != null)
            {
                var img = new Image { Source = tab.Icon, Width = 14, Height = 14, Margin = new Thickness(0, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                panel.Children.Add(img);
            }
            else
            {
                var glyph = new TextBlock { Text = tab.FallbackGlyph, FontFamily = glyphs, FontSize = 11, Width = 14, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
                glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                panel.Children.Add(glyph);
            }
        }
        if (slice.Overflow > 0)
        {
            var more = new TextBlock { Text = AllAppsRules.OverflowText(slice.Overflow), FontSize = 11, Margin = new Thickness(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            more.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(more);
        }
        return panel;
    }

    /// Hover submenu listing a view's tabs so 1 click jumps straight to a specific tab.
    void AddViewTabSubmenu(MenuItem parent, Workspace v)
    {
        var glyphs = (FontFamily)FindResource("Glyphs");
        foreach (var tab in _views.OrderedViewTabs(v))
        {
            var title = string.IsNullOrWhiteSpace(tab.Title) ? "(untitled)" : tab.Title;
            var header = new TextBlock
            {
                Text = title, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = v == _ws && tab == _active ? FontWeights.SemiBold : FontWeights.Normal,
                Opacity = (tab.IsClosed || tab.HelperStopped) ? 0.5 : 1,
            };
            var sub = new MenuItem { Header = header };
            if (tab.Icon != null)
            {
                var img = new Image { Source = tab.Icon, Width = 16, Height = 16 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                sub.Icon = img;
            }
            else
            {
                var glyph = new TextBlock { Text = tab.FallbackGlyph, FontFamily = glyphs, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                sub.Icon = glyph;
            }
            AutomationProperties.SetName(sub, title);
            sub.Click += (_, ce) => { ce.Handled = true; _views.PickTab(v, tab, "view menu"); };
            parent.Items.Add(sub);
        }
    }

    /// True when the event target lives inside an open view-tab submenu (so wheel-scrolling a long submenu doesn't dismiss the menu).
    static bool IsInSubmenu(DependencyObject? source, ContextMenu root)
    {
        for (var cur = source; cur != null && !ReferenceEquals(cur, root);
            cur = (cur is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(cur) : null)
                ?? LogicalTreeHelper.GetParent(cur))
        {
            if (cur is MenuItem m && LogicalTreeHelper.GetParent(m) is MenuItem { Tag: Workspace }) return true;
            if (cur is Popup p && (p.TemplatedParent is MenuItem { Tag: Workspace } || LogicalTreeHelper.GetParent(p) is MenuItem { Tag: Workspace })) return true;
        }
        return false;
    }

    /// In WPF, a MenuItem with child submenu items does not fire Click on its header row; handle mouse-up
    /// directly on the parent row while ignoring clicks on the ✕ close button, submenu popup, or child tab rows.
    void OpenViewFromParentRow(MenuItem parent, Workspace v, ContextMenu menu, MouseButtonEventArgs e)
    {
        if (!parent.HasItems) return;
        for (var cur = e.OriginalSource as DependencyObject; cur != null && !ReferenceEquals(cur, parent);
            cur = (cur is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(cur) : null)
                ?? LogicalTreeHelper.GetParent(cur))
        {
            if (cur is Button or MenuItem or Popup) return;
        }
        e.Handled = true;
        menu.IsOpen = false;
        _views.Open(v);
    }

    /// A menu row's header: the view's colour dot and its name (also the tray menu's). A TextBlock,
    /// so an underscore in a name shows instead of becoming an access key.
    internal static StackPanel Dot(string? hex, string text)
    {
        var dot = new Ellipse { Width = 10, Height = 10, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        try { if (hex != null) dot.Fill = (Brush)new BrushConverter().ConvertFromString(hex)!; }
        catch (FormatException) { } // a bad colour in a hand-edited save: no dot, as the old tray menu did
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(dot);
        panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    /// Inline rename in place of the pill: Enter (or clicking away) commits, Esc cancels,
    /// an empty name keeps the old one.
    public void BeginRename() => BeginRename(false);

    /// byKeyboard: started with F2, so the pill's focus ring may come back at the end (PillFocusRule).
    void BeginRename(bool byKeyboard)
    {
        if (_ws == null || _renaming) return;
        _renaming = true;
        _renameByKeyboard = byKeyboard;
        RenameBox.Text = _ws.Name;
        Pill.Visibility = Visibility.Hidden;
        RenameBox.Visibility = Visibility.Visible;
        Dispatcher.InvokeAsync(() => { RenameBox.Focus(); RenameBox.SelectAll(); }, DispatcherPriority.Input);
    }

    void EndRename(bool commit)
    {
        if (!_renaming) return;
        _renaming = false; // first: moving focus below fires LostKeyboardFocus again
        var name = RenameBox.Text.Trim();
        if (commit && _ws != null && name.Length > 0 && name != _ws.Name)
        {
            _ws.Name = name; // the pill, title, menus and drop strip all read it from here
            // TODO(item 4): rename the Outlook category
            _views.Save();
        }
        Pill.Visibility = Visibility.Visible;
        RenameBox.Visibility = Visibility.Collapsed;
        if (PillFocusRule.HandBackToPill(RenameBox.IsKeyboardFocusWithin)) FocusPillQuietly(PillFocusRule.ShowRing(_renameByKeyboard));
    }

    /// Focus goes back to the pill (not lost to the window), showing the ring only for a keyboard start.
    void FocusPillQuietly(bool showRing)
    {
        _pillKeyboardNav = showRing;
        Pill.FocusVisualStyle = showRing ? PillFocusRing() : null;
        Pill.Focus();
    }

    void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { EndRename(true); e.Handled = true; }
        else if (e.Key == Key.Escape) { EndRename(false); e.Handled = true; }
    }

    void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => EndRename(true);

    /// Hidden, minimized or switched away from: hide the view's app windows and freeze its web pages
    /// (no CPU while away).
    async Task Suspend(Workspace ws)
    {
        if (ws == _ws) ws.ActiveTab = _active;
        foreach (var t in ws.Tabs.OfType<WindowTab>()) HideWindow(t);
        // Hide all pages first (synchronously), then suspend one by one. Each await lets the user act,
        // so a page shown again meanwhile (its generation changed) must not be suspended or stay suspended.
        var webs = ws.Tabs.OfType<WebTab>().Where(t => t.View?.CoreWebView2 != null)
            .Select(t => (Tab: t, Gen: t.ShowGeneration)).ToList();
        foreach (var (t, _) in webs) t.View!.Visibility = Visibility.Collapsed;
        foreach (var (t, gen) in webs) await FreezeWeb(t, gen);
    }

    /// Suspend a page that isn't on screen, unless it was shown again since gen (the current
    /// ShowGeneration when null), which keeps it running.
    internal static async Task FreezeWeb(WebTab t, int? gen = null)
    {
        var g = gen ?? t.ShowGeneration;
        if (t.ShowGeneration != g || t.View?.CoreWebView2 is not { } core) return;
        try
        {
            await core.TrySuspendAsync();
            if (t.ShowGeneration != g && core.IsSuspended) core.Resume();
        }
        catch { /* page may be busy (e.g. playing audio) or its tab was closed */ }
    }

    /// + New view: the main window switches to it with its name selected, ready to type over.
    void NewView() => _views.NewView();

    /// Close view: no question; Undo in the toast brings it back (Decision 11).
    void CloseThisView()
    {
        if (_ws != null) _views.CloseViewNow(_ws);
    }

    /// Close view: give ws's app windows back and close its web tabs, before the view is forgotten (and
    /// a popped-out window destroyed). ws may be a view not on screen here. Never the auto-close: the
    /// caller offers its own Undo.
    public void CloseAllTabs(Workspace ws)
    {
        _leavingMany = true; // no neighbour is shown after each tab: that would flash every app window
        try { foreach (var t in ws.Tabs.ToList()) CloseTab(ws, t, autoClose: false); }
        finally { _leavingMany = false; }
        // A tab kept (an admin window with no helper to give it back): the view stays and shows it.
        if (ws == _ws && _active == null && ws.Tabs.FirstOrDefault() is { } kept) Select(kept, remember: false, "a tab was kept");
    }

    /// Await the helper's give-back of each admin window among tabs (the user is told about any that failed),
    /// then run then, in which an admin tab still not given back stays (no second try). One batch at a time:
    /// an admin tab's ✕ meanwhile does nothing.
    async Task AfterGiveBacks(IEnumerable<WindowTab> tabs, Action then)
    {
        _givingBack = true;
        try
        {
            await _views.GiveBackAdmins(tabs);
            then();
        }
        catch (Exception ex) { Store.Log($"give back admin windows failed: {ex}"); }
        finally { _givingBack = false; }
    }
    bool _givingBack;

    // Several tabs are leaving at once (Close view, Close or Move to view on a multi-select): no
    // neighbour is shown after each one, which would show and place each app window in turn.
    bool _leavingMany;

    // ───────────── Tabs ─────────────

    /// Show a tab, selecting it in whichever bar holds it. cause: for debug.log (NoteShown).
    internal void Select(TabBase? t, bool remember = true, string cause = "Focus")
    {
        if (t == null) return;
        if (t is WindowTab { PoppedOut: true } popped)
        {
            ExposePoppedPopup(popped);
            return;
        }
        var outer = _selectCause;
        _selectCause = cause;
        try
        {
            if (t.IsEmail) Activate(t);
            else ListFor(t).Select(t);
        }
        finally { _selectCause = outer; }
    }

    TabBar BarFor(TabArea area) => area switch { TabArea.Left => _left, TabArea.Bottom => _bottom, _ => _top };
    TabBar ListFor(TabBase t) => BarFor(t.Area);

    /// The app, web, and docked email tabs as the areas show them: top, left (by group), bottom, then docked emails.
    /// In a split view, as the pane strips show them, pane by pane, then docked emails, so Ctrl+Tab and Shift+click
    /// reach every non-popped tab.
    IEnumerable<TabBase> Ordered() =>
        (_strips.Count > 0 && ShownLayout() is Split split
            ? SplitTree.Panes(split).Where(p => _strips.ContainsKey(p.Id)).SelectMany(p => _strips[p.Id].Bar.Shown)
            : Bars.SelectMany(b => b.Shown))
        .Concat(_emailTabs.Where(t => !IsPopped(t)));

    /// ws's app and web tabs as its tab areas show them, if this window shows ws (the view overlay's apps half).
    public List<TabBase>? TabOrder(Workspace ws) => _ws == ws ? Ordered().ToList() : null;

    /// Ctrl+Tab / Ctrl+Shift+Tab: the next tab across the areas, top → left → bottom, wrapping round.
    void SelectNext(int dir)
    {
        var tabs = Ordered().Where(t => !IsPopped(t)).ToList(); // a popped-out window is its own window, not a stop
        if (tabs.Count == 0) return;
        Glitch.UserCycled(); // Ctrl+Tab held down is the user's doing, not a flicker (review-265 N1)
        var at = _active is { } a ? tabs.IndexOf(a) : -1;
        if (at < 0) { Select(tabs[dir > 0 ? 0 : ^1], cause: "key"); return; }
        if (tabs.Count > 1) Select(tabs[((at + dir) % tabs.Count + tabs.Count) % tabs.Count], cause: "key");
    }

    // ───────────── Multi-select (Decision 1) ─────────────

    // Ctrl/Shift+click picks app and web tabs across the three areas, like a browser's tab strip; the
    // tab menu then acts on them all. Picking never shows a tab: only _active is ever shown.
    readonly HashSet<TabBase> _picked = [];
    // Where a Shift+click range starts: the last plain or Ctrl+clicked tab, else the shown one.
    TabBase? _anchor;

    /// The picked tabs in keyboard order (top → left → bottom); empty when none are. A later drag of
    /// the selection onto an area can take them from here.
    public IReadOnlyList<TabBase> SelectedTabs => Ordered().Where(_picked.Contains).ToList();

    void SetPicked(TabBase t, bool on)
    {
        t.IsPicked = on;
        if (on) _picked.Add(t);
        else _picked.Remove(t);
    }

    void ClearPicks()
    {
        foreach (var t in _picked) t.IsPicked = false;
        _picked.Clear();
        _anchor = null;
    }

    /// Ctrl+click toggles the tab; Shift+click picks from the anchor to it (Ctrl+Shift adds that range).
    void Pick(TabBase tab, ModifierKeys mods)
    {
        if (_ws is not { } ws || !ws.Tabs.Contains(tab)) return;
        if (!mods.HasFlag(ModifierKeys.Shift))
        {
            SetPicked(tab, !tab.IsPicked);
            _anchor = tab;
            return;
        }
        // Only tabs on screen: not those in a folded sidebar group.
        var order = Ordered().Where(t => _strips.Count > 0 || t.Area != TabArea.Left || !ws.CollapsedGroups.Contains(t.Group)).ToList();
        var anchor = _anchor is { } a && ws.Tabs.Contains(a) ? a : _active;
        int to = order.IndexOf(tab), from = anchor == null ? -1 : order.IndexOf(anchor);
        if (to < 0) return;
        if (from < 0) from = to;
        if (!mods.HasFlag(ModifierKeys.Control))
        {
            foreach (var t in _picked) t.IsPicked = false;
            _picked.Clear();
        }
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++) SetPicked(order[i], true);
        _anchor = anchor; // the next Shift+click ranges from the same place, as in a browser
    }

    /// A tab left the view (closed, moved to another view): it leaves the selection too.
    void TabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move || _ws is not { } ws) return;
        // A tab swapped for a new one in its place (a greyed tab reopened): the new one keeps its pick.
        if (e.Action == NotifyCollectionChangedAction.Replace && e.OldItems != null && e.NewItems != null)
            for (var i = 0; i < Math.Min(e.OldItems.Count, e.NewItems.Count); i++)
                if (e.OldItems[i] is TabBase old && e.NewItems[i] is TabBase now)
                {
                    if (_picked.Contains(old)) { SetPicked(old, false); SetPicked(now, true); }
                    if (_anchor == old) _anchor = now;
                }
        foreach (var t in _picked.Where(t => !ws.Tabs.Contains(t)).ToList()) SetPicked(t, false);
        if (_anchor != null && !ws.Tabs.Contains(_anchor)) _anchor = null;
        // The crop watch forgets a window that left, the active one too (review-287 N5).
        if (e.OldItems != null)
            foreach (var old in e.OldItems.OfType<WindowTab>().Where(t => !ws.Tabs.Contains(t))) ForgetWatched(old.Hwnd);
        ForgetViewPreview(ws.Id);
        _taskbarTabs?.InvalidateView(ws);
    }

    /// What the tab menu acts on: the selection when the right-clicked tab is in it, else that tab alone.
    List<TabBase> MenuTabs(TabBase tab) => tab.IsPicked && _picked.Count > 1 ? [.. SelectedTabs] : [tab];

    /// Move to view ▸: the tabs go through ViewManager.MoveTabs (so MoveChecked), and the panes here they leave empty
    /// close only once the move was allowed, as a cross-view drop's do (ViewWindow.PaneDrag.cs).
    void MoveToView(Workspace ws, IReadOnlyList<TabBase> tabs, Workspace to)
    {
        var from = tabs.Select(t => ShownRules.PaneOf(ws.Layout, t.PaneId)).ToHashSet();
        var allowed = false;
        LeaveMany(ws, tabs, () => _views.MoveTabs(tabs, ws, to, () => allowed = true));
        if (allowed) CloseEmptiedPanes(ws, from);
    }

    /// Move to ▸ Top/Left/Bottom on several tabs: each goes to the end of the area in turn, so they
    /// arrive together and in the order they had.
    void MoveTabs(IReadOnlyList<TabBase> tabs, TabArea area)
    {
        foreach (var t in tabs) MoveTab(t, area);
    }

    /// Several tabs leave ws at once: leave runs with no neighbour shown after each one, then, if the
    /// shown tab was among them and ws is still here, one neighbour is shown from where it was.
    void LeaveMany(Workspace ws, IReadOnlyList<TabBase> tabs, Action leave)
    {
        var shown = _active is { } a && tabs.Contains(a) ? a : null;
        // Where the shown tab was, among the tabs that stay: the next tab is picked from there.
        int At(TabBase gone) => ws.Tabs.Take(ws.Tabs.IndexOf(gone)).Count(t => !tabs.Contains(t));
        var at = shown == null ? 0 : At(shown);
        // Their panes, before leave(): a tab moved to another view has that view's pane id by then (sweep2 2).
        var shownPane = shown?.PaneId;
        var others = ShownRules.Leaving(ws.PaneShown, tabs, At);
        _leavingMany = true;
        try { leave(); }
        finally { _leavingMany = false; }
        if (shown != null && ws == _ws && _active == null) Select(Neighbor(ws, at, shown, shownPane), remember: false, "the shown tab went");
        // Each other pane whose shown tab left shows a neighbour from that pane, as one tab's leaving does (FillPane).
        if (ws == _ws && ShownRules.Refill(ws.PaneShown, others, (p, gone, i) => Neighbor(ws, i, gone, p)))
        {
            SyncPaneStrips();
            PositionActiveWindow();
        }
        UpdateEmpty();
    }

    /// Close on several tabs: each goes the way its ✕ would (CloseTab). If that empties the view, it
    /// auto-closes once, and its Undo brings back the pages and greyed tabs, as Close view's does.
    void CloseTabs(Workspace ws, IReadOnlyList<TabBase> tabs)
    {
        if (tabs.Count == 1) { CloseTab(ws, tabs[0]); return; }
        // Admin windows first: their give-backs are awaited (an admin tab still not given back then stays).
        if (tabs.OfType<WindowTab>().Any(ViewManager.AwaitsGiveBack) && !_givingBack)
        {
            _ = AfterGiveBacks(tabs.OfType<WindowTab>(), () => CloseTabs(ws, tabs.Where(ws.Tabs.Contains).ToList()));
            return;
        }
        var undo = tabs.Where(t => t is WebTab or ClosedTab && ws.Tabs.Contains(t)).Select(SavedTab.From).OfType<SavedTab>().ToList();
        LeaveMany(ws, tabs, () => { foreach (var t in tabs) if (ws.Tabs.Contains(t)) CloseTab(ws, t, autoClose: false); });
        _views.TabLeft(ws, undo);
    }

    /// Move a tab to an area, at index among that area's tabs (past the end: last), as the tab menu's
    /// Move to does; a drag onto an area can call it too. A shown tab stays shown, now in its new area.
    public void MoveTab(TabBase tab, TabArea area, int index = int.MaxValue)
    {
        if (_ws is not { } ws || !ws.Tabs.Contains(tab)) return;
        var others = ws.Tabs.Where(t => t.Area == area && t != tab).ToList();
        var from = ws.Tabs.IndexOf(tab);
        // In the view's list: before the tab it lands in front of, or just after the area's last tab.
        var to = index < others.Count ? ws.Tabs.IndexOf(others[Math.Max(index, 0)])
            : others.Count > 0 ? ws.Tabs.IndexOf(others[^1]) + 1 : from;
        if (to > from) to--; // the tab itself leaves its place first
        var shown = _active == tab;
        var was = tab.Area;
        if (to != from) ws.Tabs.Move(from, to);
        tab.Area = area; // the bars rebuild their lists here (TabBar.TabPropertyChanged)
        if (was != area) Store.Log($"tab area {was} -> {area}: {TabLabel(tab)} in \"{ws.Name}\"");
        // Selected once the list has its new items laid out.
        if (shown) Dispatcher.BeginInvoke(() =>
        {
            if (_ws == ws && _active == tab && ws.Tabs.Contains(tab)) BarFor(tab.Area).Select(tab);
        }, DispatcherPriority.Background);
        _views.Save();
    }

    static string TabLabel(TabBase t) => t is WindowTab w ? $"0x{w.Hwnd.ToInt64():X} [{w.Process}]" : t.GetType().Name;

    /// The tab to show after gone (at source index idx) went away: the next one in its own area,
    /// else any in the same pane. Only tabs of gone's own pane: a neighbour never comes from another
    /// pane (ShownRules.SamePane; one pane holds every tab). pane: the pane gone was in, when its own
    /// pane id changed as it left (moved to another view).
    static TabBase? Neighbor(Workspace ws, int idx, TabBase gone, Guid? pane = null)
    {
        bool Here(TabBase t) => !IsPopped(t) && ShownRules.SamePane(ShownRules.LayoutOf(ws), t.PaneId, pane ?? gone.PaneId); // a popped-out tab never takes the content area
        bool Same(TabBase t) => Here(t) && t.Area == gone.Area;
        return ws.Tabs.Skip(idx).FirstOrDefault(Same) ?? ws.Tabs.LastOrDefault(Same)
            ?? ws.Tabs.Skip(idx).FirstOrDefault(Here) ?? ws.Tabs.LastOrDefault(Here);
    }

    /// t is the shown tab of a pane of the view this window shows (the focused pane's is _active). One pane: t == _active.
    bool ShownHere(TabBase t) =>
        _ws != null ? ShownRules.Shows(ShownLayout(), _ws.FocusedPane, _active, _ws.PaneShown, t) : t == _active;

    // Set while FlushChromeLayout runs layout: Host.SizeChanged must not re-place the window mid-flush; the caller
    // places once right after, with the measured Host.
    bool _suppressHostResize;

    /// The address bar or task bar just showed or hid: run layout now so Host's size is current for the placement that
    /// follows, not 16 ms later by a second resize of the attached window.
    void FlushChromeLayout()
    {
        if (!IsLoaded || !IsVisible) return;
        _suppressHostResize = true;
        try { UpdateLayout(); }
        finally { _suppressHostResize = false; }
    }

    void Activate(TabBase tab)
    {
        if (_reselecting) return;
        _placedBySwitch = null;
        // A popped-out tab (Decision 19) brings its own window to the front; the content area keeps its tab.
        if (tab is WindowTab { PoppedOut: true } popped)
        {
            ExposePoppedPopup(popped);
            Dispatcher.BeginInvoke(Reselect);
            return;
        }
        // A tab of another pane (picked anywhere: its strip, a key, the switcher, a neighbour) focuses its pane first.
        if (_ws is { } here && ShownLayout() is Split split
            && ShownRules.PaneOf(split, tab.PaneId) != ShownRules.PaneOf(split, here.FocusedPane))
        {
            FocusPane(tab.PaneId, tab);
            return;
        }
        if (!_launchpadOpen && _active == tab && tab is not WindowTab) return;
        if (_launchpadOpen)
        {
            _launchpadOpen = false;
            if (_strips.Count > 0) PaneLayer.Visibility = Visibility.Visible;
        }
        // The old app window is hidden only after the new tab is shown, so the desktop never shows through.
        var was = _active;
        var oldWin = was as WindowTab;
        if (_active is WebTab oldWeb && oldWeb.View != null) oldWeb.View.Visibility = Visibility.Collapsed;
        _active = tab;
        if (_ws != null) _ws.ActiveTab = tab;
        if (_ws != null && !_noKeyboard && TabHistory.ShouldRecordCause(_selectCause))
            _views.RecordTabVisit(_ws, tab);
        NoteShown(was, tab);
        // Only one item is selected across the tab bars and email strip.
        foreach (var list in Bars)
            if (tab.IsEmail || list != ListFor(tab)) list.Select(null);
        SyncEmailSelection();
        SyncGlobalPinVisuals();

        var deferHideOld = false;
        switch (tab)
        {
            case WebTab w:
                AddressBar.Visibility = Visibility.Visible;
                AddressBar.Text = w.View?.Source?.ToString() ?? w.Url;
                deferHideOld = oldWin != null && w.View?.CoreWebView2 != null && w.View.Parent == Host
                    && IsVisible && WindowState != WindowState.Minimized;
                _ = ShowWeb(w);
                break;
            case WindowTab win:
                if (AddressBar.Visibility != Visibility.Collapsed)
                {
                    AddressBar.Visibility = Visibility.Collapsed;
                    FlushChromeLayout();
                }
                win.RefreshTitle();
                PositionActiveWindow(activate: true, focusedOnly: true);
                break;
            case ClosedTab:
                AddressBar.Visibility = Visibility.Collapsed;
                break;
        }
        if (oldWin != null && oldWin != tab && !ShownHere(oldWin))
        {
            if (deferHideOld)
            {
                var toHide = oldWin;
                Dispatcher.BeginInvoke(() =>
                {
                    if (toHide.Released || toHide.PoppedOut || _views.ShowingAll || ShownHere(toHide)) return;
                    if (_views.FindWindowTab(toHide.Hwnd) is { Ws: var ownerWs } && _views.HostWindowOf(ownerWs) != this) return;
                    HideWindow(toHide);
                }, DispatcherPriority.Render);
            }
            else HideWindow(oldWin); // still shown in another pane
        }
        SyncPaneStrips();
        UpdateEmpty();
        if (was != tab && _ws != null)
        {
            ForgetViewPreview(_ws.Id);
            ScheduleSettledPreview();
        }
        InvalidatePreviews();
    }

    async Task ShowWeb(WebTab tab)
    {
        if (tab.View == null)
        {
            // Born in the keeper window, so it survives this window closing once it moves on (WebKeeper).
            var view = new WebView2();
            tab.View = view;
            tab.HostWindow = this;
            CoreWebView2Environment? env = null;
            var started = false;
            try
            {
                env = await _views.WebEnvironment;
                started = await _views.Keeper.Init(view, env, () => tab.View == view);
            }
            catch (Exception ex) // no runtime, or a broken one: the environment never started
            {
                Store.Log($"web page can't start: {ex.GetType().Name}: {ex.Message}");
                _views.RetryWebEnvironment();
            }
            if (!started || env == null)
            {
                // Failed while still wanted: drop it, so the next show starts a fresh page, not a blank tab.
                if (tab.View != view) return; // closed or replaced meanwhile
                var shownIn = tab.HostWindow ?? this;
                DisposeWeb(tab);
                shownIn.ShowToast(_views.WebRuntimeAvailable
                    ? "This page couldn't start. Switch to its tab again to retry."
                    : "Web tabs need the Microsoft Edge WebView2 Runtime, which isn't installed.");
                return;
            }
            var core = view.CoreWebView2;
            // Through the tab's current window, not this one: the page may have moved since.
            core.DocumentTitleChanged += (_, _) => tab.Title = core.DocumentTitle;
            core.FaviconChanged += (_, _) => _ = TabNative.UpdateFavicon(core, tab);
            core.SourceChanged += (_, _) =>
            {
                tab.Url = core.Source;
                tab.HostWindow?.WebSourceChanged(tab);
            };
            // Links that open a new window become a new tab in the same view: http(s) only, except safe
            // Microsoft Office protocol URIs (ms-excel:, ms-word:, ms-powerpoint:) which launch their desktop
            // app and arm NewWindowTracker so the document joins this view. Anything else is dropped.
            core.NewWindowRequested += (_, a) =>
            {
                a.Handled = true;
                if (SafeLinks.IsWebUrl(a.Uri))
                {
                    if (a.IsUserInitiated) tab.HostWindow?.NoteWebLaunch(tab, SafeLinks.IsSharePointUrl(a.Uri));
                    tab.HostWindow?.OpenWebTab(a.Uri, tab);
                }
                else if (SafeLinks.IsOfficeProtocolScheme(a.Uri))
                {
                    if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))
                        Store.Log($"web page: invalid Office protocol new window refused ({a.Uri.TrimStart().Split(':')[0]})");
                    else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))
                        tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);
                    else
                        Store.Log($"web page: Office protocol new window ignored (not user-initiated: {a.Uri.TrimStart().Split(':')[0]})");
                }
                else Store.Log($"web page: new window refused (not http/https or Office protocol: {a.Uri.Split(':')[0]})");
            };
            core.NavigationStarting += (_, a) =>
            {
                if (SafeLinks.IsOfficeProtocolScheme(a.Uri))
                {
                    a.Cancel = true;
                    if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))
                        Store.Log($"web page: invalid Office protocol navigation blocked ({a.Uri.TrimStart().Split(':')[0]})");
                    else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))
                        tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);
                    else
                        Store.Log($"web page: Office protocol navigation cancelled (not user-initiated: {a.Uri.TrimStart().Split(':')[0]})");
                }
                else if (a.IsUserInitiated && !a.IsRedirected && SafeLinks.IsWebUrl(a.Uri))
                {
                    tab.HostWindow?.NoteWebLaunch(tab, SafeLinks.IsSharePointUrl(a.Uri));
                }
            };
            core.FrameNavigationStarting += (_, a) =>
            {
                if (SafeLinks.IsOfficeProtocolScheme(a.Uri))
                {
                    a.Cancel = true;
                    if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))
                        Store.Log($"web page: invalid Office protocol iframe navigation blocked ({a.Uri.TrimStart().Split(':')[0]})");
                    else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))
                        tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);
                    else
                        Store.Log($"web page: Office protocol iframe navigation cancelled (not user-initiated: {a.Uri.TrimStart().Split(':')[0]})");
                }
            };
            core.LaunchingExternalUriScheme += (_, a) =>
            {
                if (SafeLinks.IsOfficeProtocolScheme(a.Uri))
                {
                    a.Cancel = true;
                    if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))
                        Store.Log($"web page: invalid Office protocol external scheme launch blocked ({a.Uri.TrimStart().Split(':')[0]})");
                    else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))
                        tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);
                    else
                        Store.Log($"web page: Office protocol external scheme launch cancelled (not user-initiated: {a.Uri.TrimStart().Split(':')[0]})");
                }
            };
            core.ProcessFailed += (_, a) =>
            {
                Store.Log($"web page process failed: {a.ProcessFailedKind} ({a.Reason}, exit {a.ExitCode})");
                tab.HostWindow?.WebProcessFailed(tab, view, env, a.ProcessFailedKind);
            };
            var host = tab.HostWindow ?? this;
            tab.HostWindow = host;
            view.Visibility = Visibility.Collapsed; // RevealWeb shows it if it's still the active tab
            view.Margin = host._contentMargin; // the focused pane's body in a split
            host.Host.Children.Add(view);
            if (!string.IsNullOrEmpty(tab.Url) && tab.Url != "about:blank") core.Navigate(tab.Url);
            host.RevealWeb(tab);
            return;
        }
        RevealWeb(tab);
    }

    /// A page's process crashed. Its renderer: load the page again, at most once a minute, so a page that
    /// keeps crashing shows WebView2's error page instead of looping. The whole browser process: the page
    /// is dead for good, so it is recreated through ShowWeb in a fresh environment (now if it's on screen,
    /// else when it's next shown). Anything else (a frame, an unresponsive page, a helper) is only logged.
    void WebProcessFailed(WebTab tab, WebView2 view, CoreWebView2Environment env, CoreWebView2ProcessFailedKind kind)
    {
        if (tab.View != view) return; // already closed or replaced
        switch (kind)
        {
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
                var now = Environment.TickCount64;
                if (tab.LastCrashAt != 0 && now - tab.LastCrashAt < 60_000) return;
                tab.LastCrashAt = now;
                try { view.CoreWebView2?.Reload(); }
                catch (Exception ex) { Store.Log($"web page reload failed: {ex.Message}"); }
                break;
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                // Same once-a-minute limit: a browser process that dies on start would otherwise loop
                // dispose -> new environment -> crash. Past the limit the tab waits until it's next shown.
                var at = Environment.TickCount64;
                if (tab.LastCrashAt != 0 && at - tab.LastCrashAt < 60_000)
                {
                    Store.Log("web browser process exited again within a minute; not recreating it until the tab is shown again");
                    Dispatcher.BeginInvoke(() => { if (tab.View == view) DisposeWeb(tab); });
                    (tab.HostWindow ?? this).ShowToast("This web page keeps crashing. Switch away and back to try again.");
                    return;
                }
                tab.LastCrashAt = at;
                _views.RenewWebEnvironment(env);
                // Not inside the page's own event: dispose it once the event has returned.
                Dispatcher.BeginInvoke(() =>
                {
                    if (tab.View != view) return;
                    var host = tab.HostWindow ?? this;
                    DisposeWeb(tab);
                    if (host._active == tab) _ = host.ShowWeb(tab);
                });
                break;
        }
    }

    /// Show the page if it's the active tab and this window is on screen (else Resume shows it later).
    void RevealWeb(WebTab tab)
    {
        if (_active != tab || !IsVisible || WindowState == WindowState.Minimized) return;
        if (tab.View is not { } view || view.Parent != Host) return; // still initialising
        tab.ShowGeneration++;
        view.Visibility = Visibility.Visible;
        if (view.CoreWebView2 is { IsSuspended: true } c) c.Resume();
        view.Focus();
    }

    void WebSourceChanged(WebTab tab)
    {
        if (_active == tab && tab.View?.CoreWebView2 is { } core) AddressBar.Text = core.Source;
    }

    /// Close a page for good: the keeper outlives this window, so nothing else would free it and its
    /// renderer process.
    internal static void DisposeWeb(WebTab tab)
    {
        if (tab.View is not { } view) return;
        tab.View = null;
        tab.HostWindow = null;
        (view.Parent as Panel)?.Children.Remove(view);
        view.Dispose();
    }

    /// This window is really closing: free every page in it (every view's, for the main window),
    /// including any still initialising.
    void DisposeWebViews()
    {
        foreach (var t in _views.Views.SelectMany(v => v.Tabs).OfType<WebTab>().Where(t => t.HostWindow == this).ToList()) DisposeWeb(t);
        foreach (var v in Host.Children.OfType<WebView2>().ToList())
        {
            Host.Children.Remove(v);
            v.Dispose();
        }
    }

    // ───────────── Moving a live page between windows (for 2g and pop out / pop back in) ─────────────
    // The caller moves the tab between the views' tab lists first; these only move the page itself,
    // which keeps its state (no reload). Order: remove from this Host, add to the other, Select, focus.

    /// Take a web tab's live page out of this window.
    internal void DetachWeb(WebTab tab)
    {
        if (_active == tab) _active = null;
        if (tab.View is { } view && view.Parent == Host) Host.Children.Remove(view);
        if (tab.HostWindow == this) tab.HostWindow = null;
    }

    /// Put a live page detached from another window into this one and show it (select: false when a
    /// whole view moves; the window then shows the view's active tab itself).
    internal void AttachWeb(WebTab tab, bool select = true)
    {
        tab.HostWindow = this;
        // A started page DetachWeb just took out has no parent: add it here. One still initialising has
        // the keeper as parent and is skipped: ShowWeb adds it to its HostWindow (this one) when ready.
        if (tab.View is { Parent: null } view)
        {
            view.Visibility = Visibility.Collapsed;
            view.Margin = _contentMargin;
            Host.Children.Add(view);
        }
        if (select) Select(tab, cause: "moved here"); // RevealWeb makes it visible, resumes it and focuses it
    }

    /// A new web tab in the view that opener is in (it may not be the one on screen here), else this one's.
    void OpenWebTab(string url, WebTab? opener = null)
    {
        var ws = (opener != null ? _views.Views.FirstOrDefault(v => v.Tabs.Contains(opener)) : null) ?? _ws;
        if (ws == null) return;
        var t = new WebTab(url);
        ShownRules.JoinedFrom(ws, t, opener); // the opener page's pane, else the focused pane
        ws.Tabs.Add(t);
        if (ws == _ws) Select(t, cause: opener != null ? "a page opened a web tab" : "new web tab");
        _views.Save();
    }

    /// Record a pending external-app launch claim on the active view when a built-in WebView2 tab navigates
    /// or clicks a link, so NewWindowTracker knows this view launched any desktop window that appears.
    void NoteWebLaunch(WebTab tab, bool officeLaunch)
    {
        var ws = _views.Views.FirstOrDefault(v => v.Tabs.Contains(tab)) ?? _ws;
        if (ws == null || ws != _ws || !IsVisible || WindowState == WindowState.Minimized) return;
        _views.NoteWebLaunch(ws, tab, officeLaunch);
    }

    const long OfficeProtocolCooldownMs = 2000;
    sealed class OfficeLaunchStamp { public long At; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WebTab, OfficeLaunchStamp> _officeLaunchAt = new();

    /// True while this host window is visible and foreground and real user input occurred within maxAgeMs,
    /// allowing SharePoint's script-driven location.href = 'ms-excel:...' triggered by a real click.
    internal bool IsRecentUserInput(int maxAgeMs = 1500)
    {
        if (!((IViewHost)this).IsShown || _hwnd == IntPtr.Zero || Native.GetForegroundWindow() != _hwnd) return false;
        var age = Environment.TickCount64 - Native.LastInputAt();
        return age >= 0 && age <= maxAgeMs;
    }

    /// Launch a validated Office protocol URI (ms-excel:, ms-word:, ms-powerpoint:) from a built-in WebView2
    /// tab and immediately arm NewWindowTracker so the opened document joins the active view.
    void LaunchOfficeProtocol(string uri, WebTab tab)
    {
        if (!SafeLinks.IsOfficeProtocolUrl(uri)) return;
        var ws = _views.Views.FirstOrDefault(v => v.Tabs.Contains(tab)) ?? _ws;
        if (ws == null || ws != _ws || !((IViewHost)this).IsShown) return;
        if (_active != tab && !ShownRules.ShownTabs(ws).Contains(tab)) return;
        var now = Environment.TickCount64;
        var stamp = _officeLaunchAt.GetOrCreateValue(tab);
        if (stamp.At != 0 && now >= stamp.At && now - stamp.At < OfficeProtocolCooldownMs)
        {
            Store.Log($"web page: Office protocol launch rate-limited ({uri.Split(':')[0]})");
            return;
        }
        stamp.At = now;
        _views.NoteWebLaunch(ws, tab, officeLaunch: true, officeProcess: OfficeCrashRule.ProcessForProtocolUri(uri));
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Store.Log($"web page: Office protocol launch failed ({uri.Split(':')[0]}): {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// Right-click on a tab: Move to view ▸, Split ▸ (or Tab bar ▸ when split panes are off), Float as popup / Dock
    /// in view, Make this a task, Give window back / Close window, and More ▸ (sort rules and Hands off).
    /// On a tab in the multi-select, each acts on every picked tab, in order.
    /// From the keyboard (Shift+F10 on a tab) the target is the tab itself, and the menu opens under it.
    void TabMenu(TabBase tab, FrameworkElement target)
    {
        if (_ws is not { } ws || !ws.Tabs.Contains(tab)) return;
        var tabs = MenuTabs(tab);
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = target is ListBoxItem ? PlacementMode.Bottom : PlacementMode.MousePoint,
        };
        var move = new MenuItem { Header = "Move to view" };
        // After the menu has closed: a move can auto-close this view and destroy this window.
        foreach (var v in _workspaces.Where(v => v != ws))
        {
            var item = new MenuItem { Header = Dot(v.Colour, v.Name) };
            AutomationProperties.SetName(item, v.Name);
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => MoveToView(ws, tabs, v));
            move.Items.Add(item);
        }
        if (move.Items.Count > 0) move.Items.Add(new Separator());
        var add = NewViewItem.Make();
        add.Click += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            ViewWindow? w = null;
            LeaveMany(ws, tabs, () => w = _views.MoveTabsToNewView(tabs, ws));
            w?.Dispatcher.InvokeAsync(w.BeginRename, DispatcherPriority.Input);
        });
        move.Items.Add(add);
        menu.Items.Add(move);
        // Split ▸ holds Split right/down (plus Pane 1/2… in a split view).
        // In single-pane views, Tab bar ▸ sits at the top level as a sibling to Split ▸ (omitted for email tabs).
        {
            var split = new MenuItem { Header = "Split" };
            AddSplitWithItems(split, ws, tab, tabs);
            MenuItem? bar = null;
            if (!PaneMoveItems(split, ws, tabs))
            {
                if (!tabs.Any(t => t.IsEmail))
                {
                    bar = new MenuItem { Header = "Tab bar" };
                    foreach (var (a, name) in new[] { (TabArea.Top, "Top"), (TabArea.Left, "Left"), (TabArea.Bottom, "Bottom") })
                    {
                        // Several tabs: enabled unless they're all there already (then they'd only regroup at its end).
                        var all = tabs.All(t => t.Area == a);
                        var item = new MenuItem { Header = name, IsChecked = all, IsEnabled = !all };
                        item.Click += (_, _) => Dispatcher.BeginInvoke(() => MoveTabs(tabs, a));
                        bar.Items.Add(item);
                    }
                }
            }
            if (split.Items.Count > 0) menu.Items.Add(split);
            if (bar != null) menu.Items.Add(bar);
        }
        // Decision 19 + floating emails: Hide/Show popup and Float as popup / Dock in view for any held app or email window.
        if (tabs.Count == 1 && tab is WindowTab app)
        {
            if (app.PoppedOut)
            {
                var vis = new MenuItem { Header = IsPopupVisible(app) ? "Hide popup" : "Show popup" };
                vis.Click += (_, _) => Dispatcher.BeginInvoke(() =>
                {
                    if (_ws != ws || !ws.Tabs.Contains(app)) return;
                    TogglePoppedVisible(app);
                });
                menu.Items.Add(vis);
            }
            var why = app.PoppedOut ? null : PopOutRule.Refusal(appWindow: true, app.IsEmail, app.GivenBack, app.Saved.ViaHelper);
            var pop = new MenuItem { Header = app.PoppedOut ? "Dock in view" : "Float as popup", IsEnabled = why == null, ToolTip = why };
            ToolTipService.SetShowOnDisabled(pop, true);
            pop.Click += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (_ws != ws || !ws.Tabs.Contains(app)) return;
                if (app.PoppedOut) PopIn(app);
                else PopOut(app);
            });
            menu.Items.Add(pop);
        }
        if (tabs.Count == 1 && Settings.Current.AllowTaskOpenViews)
        {
            var makeTask = new MenuItem { Header = "Make this a task" };
            makeTask.Click += (_, _) => _ = _views.CreateTaskFromViewAsync(ws, TaskCreateRules.FromTab(tab));
            menu.Items.Add(makeTask);
        }
        if (tabs.Count == 1)
        {
            var canPin = GlobalPinRules.CanPin(_views.GlobalPinCount, tab.GlobalPin);
            var pinItem = new MenuItem
            {
                Header = GlobalPinRules.PinMenuText(tab.GlobalPin),
                IsEnabled = canPin,
                ToolTip = canPin ? null : GlobalPinRules.CapTooltip,
            };
            ToolTipService.SetShowOnDisabled(pinItem, true);
            pinItem.Click += (_, _) => Dispatcher.BeginInvoke(() => _views.SetGlobalPin(ws, tab, !tab.GlobalPin));
            menu.Items.Add(pinItem);
        }
        menu.Items.Add(new Separator());
        // As the tab's grey button (Delete): a web tab closes, an app window goes back to the desktop. An app tab
        // also gets Close window, as its ✕ does (the app may ask to save): "close" only ever means that.
        var close = new MenuItem { Header = CloseNames.DeleteItem(tabs.Count, tabs.Count(t => t.CanCloseWindow), tabs.Count(t => t.IsClosed)) };
        if (tabs.Count == 1) close.InputGestureText = "Delete";
        close.Click += (_, _) => Dispatcher.BeginInvoke(() => { if (_ws == ws) CloseTabs(ws, tabs); });
        menu.Items.Add(close);
        if (tabs.Count == 1 && tab is WindowTab { CanCloseWindow: true } closable)
        {
            var kill = new MenuItem { Header = CloseNames.CloseWindow, ToolTip = "Closes the app's window (the app may ask to save)" };
            kill.Click += (_, _) => Dispatcher.BeginInvoke(() => { if (_ws == ws && ws.Tabs.Contains(closable)) CloseWindow(closable); });
            menu.Items.Add(kill);
        }
        // More ▸: sort rules (Decision 20) and Hands off (Decision 18), only shown when at least one child exists.
        var more = new MenuItem { Header = "More" };
        // Not for an admin window (it joins only by a drop on the helper's strip) or an app a rule can't name.
        if (tabs.Count == 1 && tab is WindowTab { Released: false, IsEmail: false, Saved.ViaHelper: false } sorted && SortRules.CanRule(sorted.Process))
            SortRuleItems(more, ws, sorted);
        if (tabs.Count == 1 && tab is WindowTab { Released: false } held && HandsOff.ExeName(held.Saved.Pid) is { } exe)
        {
            if (more.Items.Count > 0) more.Items.Add(new Separator());
            var off = new MenuItem { Header = new TextBlock { Text = $"Hands off {exe}" }, ToolTip = "Give its windows back and never touch this app again (Settings, Hands off)" };
            AutomationProperties.SetName(off, $"Hands off {exe}");
            off.Click += (_, _) => HandsOffApp(exe);
            more.Items.Add(off);
        }
        if (more.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(more);
        }
        menu.Closed += (_, _) => ClearPillFocusRing();
        menu.IsOpen = true;
    }

    Action? _detachHandsOffToast;

    void DetachHandsOffToast()
    {
        var detach = _detachHandsOffToast;
        _detachHandsOffToast = null;
        detach?.Invoke();
    }

    /// Hands off {exe} (tab menu): listed at once. Undo takes the entry off again; windows already given back stay so.
    void HandsOffApp(string exe)
    {
        var list = Settings.Current.HandsOffApps;
        if (!list.Add(exe)) return;
        var version = list.Version; // Undo only while nothing has touched the list since (Settings may have)
        Settings.Current.Save();
        DetachHandsOffToast();
        var detached = 0;
        Action? undo = null, stale = null, onToastChanged = null;
        void Detach()
        {
            if (System.Threading.Interlocked.Exchange(ref detached, 1) != 0) return;
            list.Changed -= stale;
            ToastBar.Changed -= onToastChanged;
            if (_detachHandsOffToast == Detach) _detachHandsOffToast = null;
        }
        undo = () =>
        {
            Detach();
            if (list.RemoveIfUnchanged(exe, version)) Settings.Current.Save();
        };
        // Any later change (Settings typed or removed the app, a late read) makes Undo stale: it goes.
        stale = () =>
        {
            if (list.Version == version) return;
            Detach();
            Dispatcher.BeginInvoke(() => HideToast(undo));
        };
        onToastChanged = Detach;
        _detachHandsOffToast = Detach;
        list.Changed += stale;
        ShowToast(CloseNames.HandsOffToast(exe), "Undo", undo);
        if (_detachHandsOffToast == Detach && ToastBar.Visibility == Visibility.Visible) ToastBar.Changed += onToastChanged;
        else Detach();
    }

    /// Decision 20: Always put … here ▸ what fits the tab (its app; its app's files from its folder), and Stop
    /// putting … here for each rule of this view that matches it.
    void SortRuleItems(ItemsControl menu, Workspace ws, WindowTab t)
    {
        var app = AppLabel(t);
        var rules = Settings.Current.SortRules;
        var always = new MenuItem { Header = "Always put … here" };
        AutomationProperties.SetName(always, "Always put here");
        var offers = new List<SortRule> { new() { ViewId = ws.Id, Process = t.Process } };
        if (SortRules.FolderOf(t.FilePath) is { } folder) offers.Add(new() { ViewId = ws.Id, Process = t.Process, Folder = folder });
        foreach (var rule in offers)
        {
            var text = SortRules.Describe(rule, app);
            var have = rules.Any(r => r.ViewId == ws.Id && SortRules.SameConditions(r, rule));
            var item = new MenuItem { Header = new TextBlock { Text = text }, IsChecked = have, IsEnabled = !have };
            AutomationProperties.SetName(item, text);
            item.Click += (_, _) => _views.PutSortRule(rule, text);
            always.Items.Add(item);
        }
        menu.Items.Add(always);
        foreach (var rule in SortRules.ForView(rules, ws.Id, new SortSubject(t.Process, t.FilePath, t.Title)))
        {
            var text = SortRules.Describe(rule, app);
            var stop = new MenuItem { Header = new TextBlock { Text = $"Stop putting {text} here" } };
            AutomationProperties.SetName(stop, $"Stop putting {text} here");
            stop.Click += (_, _) => _views.RemoveSortRule(rule, text);
            menu.Items.Add(stop);
        }
    }

    /// A mail rule's text, with "Paused: …" under it while category changes are off (CategoryWriteRule.RulePaused):
    /// the rules page's rows.
    internal static FrameworkElement WithPausedNote(string text, TextTrimming trimming = TextTrimming.None)
    {
        var line = new TextBlock { Text = text, TextTrimming = trimming };
        if (ViewManager.CategoryWritesOn) return line;
        var note = new TextBlock { Text = CategoryWriteRule.RulePaused, FontSize = 11, TextTrimming = trimming };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); // follows a theme or high-contrast change
        return new StackPanel { Children = { line, note } };
    }

    /// The app's name as Windows shows it ("Microsoft Excel"), else its exe name ("EXCEL").
    internal static string AppLabel(WindowTab t)
    {
        try
        {
            if (t.ExePath is { } exe && System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileDescription is { Length: > 0 } d)
                return d.Trim();
        }
        catch (Exception) { }
        return t.Process;
    }

    void NewWebTab_Click(object sender, RoutedEventArgs e) => NewWebTab();

    /// Decision 15: a new window of the default browser as an app tab, unless built-in web tabs are picked
    /// in settings or no supported default browser is found.
    void NewWebTab()
    {
        // No WebView2 runtime: a built-in tab couldn't show anything, so the default browser it is.
        if ((!Settings.Current.BuiltInWebTabs || !_views.WebRuntimeAvailable) && _ws is { } ws && DefaultBrowser.Find() is { } browser)
        {
            _views.OpenBrowserTab(ws, browser, () => { if (_ws == ws) NewBuiltInWebTab(); });
            return;
        }
        NewBuiltInWebTab();
    }

    void NewBuiltInWebTab()
    {
        OpenWebTab("about:blank");
        AddressBar.Text = "";
        AddressBar.Focus();
    }

    /// Lock for a secure page, globe for anything else (or a half-typed address).
    void AddressBar_TextChanged(object sender, TextChangedEventArgs e) =>
        AddressGlyph.Text = AddressBar.Text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "\uE72E" : "\uE774"; // Lock / Globe

    void Refresh_Click(object sender, RoutedEventArgs e) => (_active as WebTab)?.View?.CoreWebView2?.Reload();

    void AddressBar_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _active is not WebTab w) return;
        var text = AddressBar.Text.Trim();
        if (text.Length == 0) return;
        var url = Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme.StartsWith("http") ? text
            : !text.Contains(' ') && text.Contains('.') ? "https://" + text
            : "https://www.bing.com/search?q=" + Uri.EscapeDataString(text);
        w.Url = url;
        if (w.View?.CoreWebView2 is { } core) core.Navigate(url);
        else _ = ShowWeb(w);
    }

    /// Red ✕. Its tab is shown only if a first check passes (RedX).
    void CloseWindow(WindowTab w) => _views.CloseWindow(w, () => Select(w, cause: "its window is closing"));

    /// Show a window tab when Close view and windows asks its app to close (so any "save?" prompt is visible).
    internal void SelectWindowForClose(WindowTab w)
    {
        if (_ws != null && _ws.Tabs.Contains(w)) Select(w, cause: "its window is closing");
    }

    void HideWindow(WindowTab t)
    {
        t.RememberPop(); // popped out (Decision 19): where it was, for a restart
        _edgeFlags.Remove(t.Hwnd);
        _edges.RemoveFor(t.Hwnd);
        RemovePaneEdges(t.Hwnd); // shown in another pane
        _frameOnLogged.Remove(t.Hwnd); // review-270 N2: a reused handle logs afresh
        t.OnePaneLogged = null; // shown again: its one-pane layout line is written again
        _views.HideWindow(t);
    }

    /// Focus gives a window tab back to the desktop by itself, as the grey ✕ does (an Outlook tab that
    /// became Outlook's main window, 2i). A view left empty stays: no auto-close, no second toast.
    public void GiveBack(Workspace ws, WindowTab t) => CloseTab(ws, t, autoClose: false);

    /// Tabs dragged out of every Focus window and let go at p (screen pixels): an app or email window
    /// goes back to the desktop there, as the grey ✕ gives it back; a web tab's page opens in the
    /// default browser and the tab closes. A dragged selection goes together, each at p.
    void DragOut(IReadOnlyList<TabBase> tabs, Native.POINT p)
    {
        if (_ws is { } ws) DragOut(ws, tabs, p);
    }

    void DragOut(Workspace ws, IReadOnlyList<TabBase> tabs, Native.POINT p)
    {
        if (tabs.Count == 0) return;
        if (tabs.Count == 1) { DragOutOne(ws, tabs[0], p); return; }
        // Admin windows first, as CloseTabs does: their give-backs are awaited (one still not given back then
        // keeps its tab). Inside LeaveMany, CloseTab would skip them and leave them held.
        if (tabs.OfType<WindowTab>().Any(ViewManager.AwaitsGiveBack) && !_givingBack)
        {
            _ = AfterGiveBacks(tabs.OfType<WindowTab>(), () => DragOut(ws, tabs.Where(ws.Tabs.Contains).ToList(), p));
            return;
        }
        // If the view empties, its one auto-close Undo brings back every web tab that closed, as Close does.
        var undo = new List<SavedTab>();
        LeaveMany(ws, tabs, () =>
        {
            foreach (var t in tabs)
            {
                var saved = t is WebTab ? SavedTab.From(t) : null;
                DragOutOne(ws, t, p, autoClose: false);
                if (saved != null && !ws.Tabs.Contains(t)) undo.Add(saved);
            }
        });
        _views.TabLeft(ws, undo);
    }

    void DragOutOne(Workspace ws, TabBase t, Native.POINT p, bool autoClose = true)
    {
        if (!ws.Tabs.Contains(t)) return;
        switch (t)
        {
            case WindowTab w:
                CloseTab(ws, w, autoClose, dropAt: p);
                // A DPI-aware app resizes itself on a monitor with other scaling: put it back under the cursor.
                foreach (var ms in new[] { 300, 1000 })
                {
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
                    timer.Tick += (_, _) => { timer.Stop(); w.Saved.KeepAtDrop(p); };
                    timer.Start();
                }
                break;
            case WebTab web:
                // The tab only closes once its page is open somewhere else.
                var url = web.View?.Source?.ToString() ?? web.Url;
                if (!DefaultBrowser.CanOpen(url)) ShowToast("This page can't open in a browser, so the tab stays.");
                else if (!DefaultBrowser.Open(url)) ShowToast("Couldn't open the page in your browser, so the tab stays.");
                else CloseTab(ws, web, autoClose);
                break;
        }
    }

    /// Web tab ✕, grey ✕, Ctrl+W. autoClose: if this was the view's last tab, the view may close
    /// (Decision 9); false while Close view empties it. dropAt: dragged out of Focus (DragOut).
    void CloseTab(Workspace ws, TabBase t, bool autoClose = true, Native.POINT? dropAt = null)
    {
        // An admin window goes once the helper said its give-back is Ok (awaited first; the tab closes after).
        // With several leaving, the caller awaited them already: one still not given back keeps its tab.
        if (t is WindowTab adm && ViewManager.AwaitsGiveBack(adm))
        {
            if (!_leavingMany && !_givingBack) _ = AfterGiveBacks([adm], () => { if (ws.Tabs.Contains(adm)) CloseTab(ws, adm, autoClose); });
            return;
        }
        // First: an admin window with no helper to give it back keeps its tab, as it was (ViewManager.Release
        // told the user).
        if (t is WindowTab win && !_views.Release(win, dropAt)) return;
        var idx = ws.Tabs.IndexOf(t);
        if (_active == t) _active = null;
        var undo = t is WebTab ? SavedTab.From(t) : null; // the page and its area, for Undo
        if (t is WebTab w) DisposeWeb(w);
        ws.Tabs.Remove(t);
        if (ws == _ws && _active == null && !_leavingMany) Select(Neighbor(ws, idx, t), remember: false, "the shown tab went");
        UpdateEmpty();
        if (ws == _ws) SyncPaneStrips(); // a pane's strip and hint follow (review-256 Low 4)
        _views.Save();
        if (autoClose) _views.TabLeft(ws, undo);
    }

    /// A message bar floating over the bottom of this window's content area (e.g. the auto-close Undo); it
    /// resizes nothing. Default duration 10 s.
    public void ShowToast(string text, string? action = null, Action? onAction = null, TimeSpan? duration = null,
        (string Label, Action Run)? second = null, bool prominent = false, System.Windows.Media.Color? dotColor = null) =>
        ToastBar.Show(text, action, onAction, duration, second, prominent, dotColor);

    /// An "Outlook categories are off" toast, with a link to the switch.
    public void ShowCategoryOffToast(string text) =>
        ShowToast(text, "Settings", () => SettingsWindow.Open(this, _views, SettingsIndex.EmailPage));

    /// Hides the toast if it still offers onAction (it was answered elsewhere, its tray balloon).
    public void HideToast(Action onAction) => ToastBar.HideIf(onAction);

    /// A pending toast (e.g. Close view's Undo) moves to other: this window is about to go away.
    public void HandToastTo(ViewWindow other) => ToastBar.MoveTo(other.ToastBar);

    void InitLaunchpad()
    {
        Launchpad.Init(_views);
        Launchpad.NewWebTabRequested += NewWebTab;
        Launchpad.AddWindowRequested += () => AddWindow_Click(this, new RoutedEventArgs());
        Launchpad.OpenBookmarkInFocusRequested += url =>
        {
            if (!SafeLinks.IsWebUrl(url)) return;
            if (_views.WebRuntimeAvailable)
            {
                OpenWebTab(url);
            }
            else if (DefaultBrowser.OpenBookmark(url))
            {
                ShowToast("WebView2 isn't available, so the bookmark opened in your default browser.");
            }
            else
            {
                ShowToast("Couldn't open that bookmark.");
            }
        };
        Launchpad.OpenBookmarkInBrowserRequested += url =>
        {
            if (!SafeLinks.IsWebUrl(url)) return;
            if (!DefaultBrowser.OpenBookmark(url))
                ShowToast("Couldn't open that bookmark in your browser.");
        };
        Launchpad.ToastRequested += msg => ShowToast(msg);
        Launchpad.BackRequested += CloseLaunchpadOverlay;
        Launchpad.ContentChanged += () =>
        {
            if (_ws != null) ForgetViewPreview(_ws.Id);
            InvalidatePreviews();
        };
        Closed += (_, _) => Launchpad.Dispose();
    }

    bool _launchpadOpen;
    internal bool IsLaunchpadOpen => _launchpadOpen || Launchpad.Visibility == Visibility.Visible;

    static bool HasDockedContent(Workspace? ws) =>
        ws?.Tabs.Any(t => t is not WindowTab { PoppedOut: true }) == true;

    void Launchpad_Click(object sender, RoutedEventArgs e)
    {
        if (_ws is not { } ws) return;
        if (!HasDockedContent(ws))
        {
            Launchpad.Bind(ws, showBack: false);
            return;
        }
        if (_launchpadOpen) CloseLaunchpadOverlay();
        else OpenLaunchpadOverlay();
    }

    void OpenLaunchpadOverlay()
    {
        if (_ws is not { } ws || _launchpadOpen) return;
        _launchpadOpen = true;
        foreach (var tab in ShownRules.ShownTabs(ws).OfType<WindowTab>())
            if (!tab.PoppedOut) HideWindow(tab);
        if (_active is WindowTab activeWin && !activeWin.PoppedOut) HideWindow(activeWin);
        foreach (var web in ws.Tabs.OfType<WebTab>())
            if (web.View != null) web.View.Visibility = Visibility.Collapsed;
        AddressBar.Visibility = Visibility.Collapsed;
        ClosedPane.Show(null);
        PaneLayer.Visibility = Visibility.Collapsed;
        UpdateEmpty();
        InvalidatePreviews();
    }

    void CloseLaunchpadOverlay()
    {
        if (!_launchpadOpen) return;
        _launchpadOpen = false;
        PaneLayer.Visibility = _strips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateEmpty();
        if (_ws != null)
        {
            if (_active is WebTab w)
            {
                AddressBar.Visibility = Visibility.Visible;
                _ = ShowWeb(w);
            }
            if (_active is WindowTab || _strips.Count > 0)
                PositionActiveWindow(activate: true);
        }
        InvalidatePreviews();
    }

    void UpdateEmpty()
    {
        // Distinguish truly 0 views from an unbound main window while other views are popped out or parked.
        var unbound = _ws == null;
        // Popped-out floating windows (like a task's floating Outlook email) don't occupy the main content
        // area, so show the Launchpad whenever the view has no docked tabs, or when explicitly toggled open.
        var hasDockedContent = HasDockedContent(_ws);
        if (!hasDockedContent) _launchpadOpen = false;
        var state = TaskbarRules.DescribeEmptyState(!unbound, _views.Views.Count);
        var showLaunchpad = LaunchpadRules.ShouldShowLaunchpad(state.Kind == EmptyStateKind.HasView && _ws != null, hasDockedContent, _launchpadOpen);
        ClosedPane.Show(!showLaunchpad && _active is ClosedTab c && _ws?.Tabs.Contains(c) == true ? c : null);
        if (showLaunchpad)
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            Launchpad.Visibility = Visibility.Visible;
            Launchpad.Bind(_ws!, showBack: _launchpadOpen && hasDockedContent);
        }
        else
        {
            Launchpad.Visibility = Visibility.Collapsed;
            Launchpad.Unbind();
            EmptyHint.Visibility = hasDockedContent ? Visibility.Collapsed : Visibility.Visible;
        }
        EmptyTitle.Text = state.Title;
        EmptyLine.Text = state.Line;
        NoViewsButtons.Visibility = state.Kind == EmptyStateKind.NoViews ? Visibility.Visible : Visibility.Collapsed;
        UnboundViewsButtons.Visibility = state.Kind == EmptyStateKind.AllPoppedOrParked ? Visibility.Visible : Visibility.Collapsed;
        EmptyButtons.Visibility = state.Kind == EmptyStateKind.HasView ? Visibility.Visible : Visibility.Collapsed;
        AddButton.IsEnabled = !unbound;
        LaunchpadButton.IsEnabled = !unbound;
        var launchpadToggled = _launchpadOpen && hasDockedContent;
        LaunchpadButton.ToolTip = launchpadToggled ? "Back to open tab" : "Launchpad (apps & bookmarks)";
        if (launchpadToggled) LaunchpadButton.SetResourceReference(BackgroundProperty, "SubtleDeep");
        else LaunchpadButton.ClearValue(BackgroundProperty);
        PopButton.IsEnabled = !unbound;
        OverviewButton.IsEnabled = state.OverviewEnabled;
        if (!hasDockedContent || showLaunchpad) AddressBar.Visibility = Visibility.Collapsed;
        SyncGlobalPinVisuals();
    }

    void NewViewEmpty_Click(object sender, RoutedEventArgs e) => _views.NewView();

    // ───────────── Tab layout, email panel ─────────────

    /// An area shows only while it has tabs; the content area (and the attached window) takes the rest.
    void UpdateAreas()
    {
        // A split view shows a strip per pane instead (ViewWindow.PaneStrips.cs): the areas stay bound, hidden.
        var split = _strips.Count > 0;
        _top.Visibility = _top.IsEmpty || split ? Visibility.Collapsed : Visibility.Visible;
        BottomRow.Visibility = _bottom.IsEmpty || split ? Visibility.Collapsed : Visibility.Visible;
        var left = !_left.IsEmpty && !split;
        if (left == _leftShown) return;
        _leftShown = left;
        // Only the rail's width: the open sidebar lies over the content area (ViewWindow.Sidebar.cs).
        SideCol.Width = new GridLength(left ? RailWidth : 0);
        PlaceSide();
    }

    void Overview_Click(object sender, RoutedEventArgs e) => _views.ToggleOverview("chrome button");

    bool IsOverviewOpen => OverviewWindow.Current != null;

    /// Alt+Q in the tooltip only while Settings → Overview shortcut is on (the floating pill does the same).
    void OverviewButton_ToolTipOpening(object sender, ToolTipEventArgs e) =>
        OverviewButton.ToolTip = OverviewKeys.Tip(Settings.Current.OverviewShortcut);

    bool _suppressSearchClick;

    bool SuppressVisitOnActivate()
    {
        var flag = _suppressVisitOnActivate;
        _suppressVisitOnActivate = false;
        return flag || Mouse.XButton1 == MouseButtonState.Pressed || Mouse.XButton2 == MouseButtonState.Pressed
            || OverviewWindow.Current is { Leaving: true };
    }

    void BackButton_Click(object sender, RoutedEventArgs e) => _views.GoBack();

    void SearchButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _suppressSearchClick = _views.SwitcherOpen || _views.SwitcherJustClosed();

    void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSearchClick) { _suppressSearchClick = false; return; }
        if (_views.SwitcherJustClosed()) return;
        _views.ToggleSwitcher();
    }

    void Chrome_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1) { _views.GoBack(); e.Handled = true; }
        else if (e.ChangedButton == MouseButton.XButton2) { _views.GoForward(); e.Handled = true; }
    }

    void SyncBackButton()
    {
        var target = _views.BackTarget;
        BackButton.IsEnabled = target != null;
        var tip = target is { } t ? TabHistory.BackTooltip(t.Tab.Title, t.View.Name) : TabHistory.BackTooltip(null, null);
        BackButton.ToolTip = tip;
        AutomationProperties.SetName(BackButton, target != null ? tip : "Back");
    }

    void BackButton_ToolTipOpening(object sender, ToolTipEventArgs e) => SyncBackButton();

    void BackMenu_Closed(object sender, RoutedEventArgs e) => ClearPillFocusRing();

    void BackButton_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = BackButton.ContextMenu;
        menu.Items.Clear();
        var recent = _views.RecentTabsExcludingCurrent(8, _active);
        if (recent.Count == 0) { menu.Items.Add(new MenuItem { Header = "No recent tabs", IsEnabled = false }); return; }
        foreach (var (ws, tab) in recent)
        {
            var title = string.IsNullOrWhiteSpace(tab.Title) ? "(untitled)" : tab.Title;
            var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(10, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            try { if (ws.Colour != null) dot.Fill = (Brush)new BrushConverter().ConvertFromString(ws.Colour)!; } catch (FormatException) { }
            var viewLabel = new TextBlock { Text = ws.Name, MaxWidth = 110, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            viewLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = title, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(dot);
            row.Children.Add(viewLabel);
            var item = new MenuItem { Header = row };
            if (tab.Icon != null)
            {
                var img = new Image { Source = tab.Icon, Width = 16, Height = 16 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                item.Icon = img;
            }
            else
            {
                var glyph = new TextBlock { Text = tab.FallbackGlyph, FontFamily = (FontFamily)FindResource("Glyphs"), FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                item.Icon = glyph;
            }
            AutomationProperties.SetName(item, $"{title}, {ws.Name}");
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => _views.PickTab(ws, tab, "recent menu"));
            menu.Items.Add(item);
        }
    }

    // ───────────── App windows as tabs ─────────────

    /// The round + button: its menu (New web tab · Add open window) opens on a click too.
    /// A click toggles it. A click on + while the menu is open first closes the menu (the popup
    /// dismisses on mouse-down), then arrives here: AddMenu_Closed's time stops it reopening.
    void Add_Click(object sender, RoutedEventArgs e)
    {
        var menu = AddButton.ContextMenu;
        if (menu.IsOpen) { menu.IsOpen = false; return; }
        if (Environment.TickCount64 - _addMenuClosedAt < 300) return;
        menu.PlacementTarget = AddButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    long _addMenuClosedAt; // Environment.TickCount64 when the + menu last closed
    void AddMenu_Closed(object sender, RoutedEventArgs e)
    {
        _addMenuClosedAt = Environment.TickCount64;
        ClearPillFocusRing();
    }

    /// "Add open window…": the window picker. Opened after the + menu has finished closing, so the
    /// closing menu doesn't take the new one (or its keyboard focus) down with it.
    void AddWindow_Click(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(() => ShowWindowPicker(), DispatcherPriority.Input);

    // The picker's app icons by window (and process, in case a handle is reused), kept between opens.
    // Fetching one can take up to 50 ms (TabNative.WindowIcon), so each open spends at most
    // PickerIconBudgetMs on icons it doesn't have yet; the rest show on a later open. A window with no
    // icon yet (still starting, or slow to answer) is asked again once its miss is PickerMissRetryMs old.
    static readonly Dictionary<(IntPtr, string), (ImageSource? Icon, long At)> _pickerIcons = new();
    const int PickerIconBudgetMs = 150, PickerMissRetryMs = 5000;

    void ShowWindowPicker(FrameworkElement? target = null)
    {
        var menu = new ContextMenu { PlacementTarget = target ?? AddButton, Placement = PlacementMode.Bottom };
        var windows = Native.ListAppWindows(_hwnd).Where(w => !_views.IsAttached(w.Hwnd)).ToList();
        foreach (var gone in _pickerIcons.Keys.Except(windows.Select(w => (w.Hwnd, w.Process))).ToList())
            _pickerIcons.Remove(gone);
        var budget = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (h, title, proc) in windows)
        {
            // The app's own icon, the title (a TextBlock, so underscores show), and the process name.
            var item = new MenuItem
            {
                Header = new TextBlock { Text = title.Length > 70 ? title[..70] + "…" : title },
                InputGestureText = proc,
            };
            AutomationProperties.SetName(item, title);
            AutomationProperties.SetHelpText(item, proc);
            _pickerIcons.TryGetValue((h, proc), out var cached);
            var icon = cached.Icon;
            if (icon == null && (cached.At == 0 || Environment.TickCount64 - cached.At >= PickerMissRetryMs)
                && budget.ElapsedMilliseconds < PickerIconBudgetMs)
                _pickerIcons[(h, proc)] = (icon = TabNative.WindowIcon(h), Environment.TickCount64);
            if (icon != null)
            {
                var img = new Image { Source = icon, Width = 16, Height = 16 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                item.Icon = img;
            }
            item.Click += (_, _) => { if (_ws != null) _views.AddWindow(h, _ws, manual: true); };
            // Outlook's main window and admin windows (build plan 2i): listed, but disabled, with the reason.
            if (ViewManager.RefusalFor(h, proc) is { } no)
            {
                item.IsEnabled = false;
                item.ToolTip = no.Why;
                ToolTipService.SetShowOnDisabled(item, true);
            }
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No other windows open", IsEnabled = false });
        menu.Closed += (_, _) => ClearPillFocusRing();
        menu.IsOpen = true;
    }

    /// Lay the active app window out again (after Show all windows moved it to its original place).
    public void PlaceActive() => PositionActiveWindow();
    /// Every pane's shown window, and each strip selects its pane's shown tab: a restore replaced another pane's tab
    /// in place (ShownRules.Replace), which drops that strip's selection (owner, fractal-k).
    void IViewHost.PlaceShown()
    {
        SyncPaneStrips();
        PositionActiveWindow();
    }

    void IViewHost.SyncStrips(Workspace ws) { if (ws == _ws) SyncPaneStrips(); }

    /// Lay the active app window exactly over the content area. Runs inside WPF's WndProc (WM_MOVE, WM_SIZE),
    /// where an exception ends Focus: anything that throws is logged instead (once until a layout gets through,
    /// as a drag calls this dozens of times a second). focusedOnly: about the focused pane's window only (a tab
    /// switch, its own blockers asking again): other panes' windows stay put if nothing about them changed.
    void PositionActiveWindow(bool activate = false, bool focusedOnly = false)
    {
        if (_launchpadOpen) return;
        if (_noKeyboard) activate = false;
        try
        {
            PositionActive(activate, focusedOnly);
            _positionFaultLogged = false;
        }
        catch (Exception ex)
        {
            if (!_positionFaultLogged) Store.Log($"layout failed: {ex}");
            _positionFaultLogged = true;
        }
    }

    bool _positionFaultLogged;

    void PositionActive(bool activate, bool focusedOnly)
    {
        // Windows hides owned windows for us while minimised. Asked of Win32 too: minimising moves the window to
        // -32000 and sends WM_MOVE before the WM_SIZE that sets WindowState, so for that one call WPF's layout is
        // still the full size while the client area is 0 x 0, and KeepOffResizeBorder turned the layout rect
        // inside out (owner crash 2026-11-28, build 28b: "'0' cannot be greater than -48" in VisibleRegion).
        if (!IsLoaded || !IsVisible || WindowState == WindowState.Minimized || Native.IsIconic(_hwnd)) return;
        var tl = Host.PointToScreen(new Point(0, 0));
        var br = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
        // Split panes (PR 3b): null with one pane, and everything below is today's placement over the content area.
        var bodies = PaneBodies(tl, br);
        if (!activate && !_cropRecheck && HoldsAdminWindows()) Guarded("admin windows", () => PlaceShownAdminWindows(tl, br, bodies));
        if (bodies == null) { RemovePaneEdges(); PlaceShown(_active, tl, br, null, activate); return; }
        PlaceOtherPanes(bodies, focusedOnly);
        if (_active is WindowTab shown) _otherBodies.Remove(shown.Hwnd); // placed as the focused one from here
        var focused = bodies[ShownRules.PaneOf(ShownLayout(), _ws!.FocusedPane)];
        PlaceShown(_active, Corner(focused.Left, focused.Top), Corner(focused.Right, focused.Bottom), focused, activate);
    }

    /// Lay tab's window out between tl and br (a pane body when clip is set, which a window with its title bar is
    /// cut back to), with its edge blockers. Only _active takes the keyboard.
    void PlaceShown(TabBase? tab, Point tl, Point br, PxRect? clip, bool activate)
    {
        if (tab is not WindowTab win || win.Released) return;
        if (_cropRecheck && win.Saved.ViaHelper) return; // a crop re-check never moves an admin window (review-284 N5)
        if (!Native.IsWindow(win.Hwnd)) return;
        if (!activate && IsHeldWindowFullScreen(win.Hwnd)) return; // never fight a full-screen held app on passive layout ticks
        // No room to lay it out in (a content area squeezed to nothing, or any other moment the layout and the
        // client area disagree): leave the window where it is, as it is, until the next move or resize.
        if (br.X - tl.X < 1 || br.Y - tl.Y < 1 || IsEmpty(LayoutRect(win, tl, br, clip ?? AreaOf(tl, br))))
        {
            if (!_layoutSkipLogged) Store.Log($"layout skipped [{win.Process}]: content area {tl.X:0},{tl.Y:0} to {br.X:0},{br.Y:0} has no room");
            _layoutSkipLogged = true;
            return;
        }
        _layoutSkipLogged = false;
        Efficiency.InUse(win.Saved.Pid, "shown in its view");
        // A window whose placement threw is logged once, has any crop it may have half set taken off, and isn't
        // cropped again until it's next shown (a tab switch, Focus raised): a fault that persists would otherwise
        // set the crop and take it off again at every move of a drag.
        if (activate)
        {
            _placeFaulted.Remove(win.Hwnd);
            _goneLogged.Remove(win.Hwnd); // the watch's lines: once per window per show
            _heldLogged.Remove(win.Hwnd);
            _recutLater.Remove(win.Hwnd);
        }
        var cropped = false;
        _asked = null;
        _wasMinimised = false;
        var shapedBefore = win.Saved.ShapesItself;
        try { cropped = PlaceActiveTab(win, tl, br, clip, mayCrop: !_placeFaulted.Contains(win.Hwnd)); }
        catch (Exception ex)
        {
            if (_placeFaulted.Add(win.Hwnd)) Store.Log($"layout failed [{win.Process}], shown uncropped until next shown: {ex}");
            win.OverflowCut = null; // no region now: the glitch check looks at it again (review-283 N4)
            Guarded($"[{win.Process}] crop removal", () => win.Saved.ClearCrop());
        }
        // A tab hidden here by a posted hide (HungRule) is still on screen until its app answers: this one goes straight
        // above it, never activated (review-290 S2, R1). A window whose calls are posted is watched until it answers (S3).
        if (!win.Saved.ViaHelper) RaiseOverPendingHide(win);
        if (win.Saved.Posted.On) { _postedHere.Add(win.Hwnd); WatchCrops(); }
        if (cropped || _asked?.How == FramelessHow)
        {
            ScheduleCropCheck(win); // every frame-off layout (review-284 L1)
            _laidOut[win.Hwnd] = (_asked!.Value.Rect.Width, _asked.Value.Rect.Height, Environment.TickCount64);
            WatchCrops();
        }
        QueueInsideLayout(win, shapedBefore);
        PlaceEdges(win, tl, br, CropRules.TopEdgeCovered(cropped, _asked?.How), regionOnly: clip != null && _asked?.How == FramelessHow);
        if (clip is { } body) { LogPaneLayout(win, body); NoteFloor(win, body); }
        else LogPaneLayout(win, AreaOf(tl, br), onePane: true); // one pane, popped out or not: logged the same way
        // Passive: whatever it hits, the window still gets the keyboard and the side panel goes back on top below.
        Guarded("glitch check", () => CheckLayout(win, clip ?? new PxRect((int)tl.X, (int)tl.Y, (int)br.X, (int)br.Y), clip != null));
        // Never take the foreground from another app or another view's window: only when Focus is
        // already in front here (a tab was clicked, or the window was just raised). If that can't be told (null),
        // the window in front may be a game: it keeps the keyboard. Asked once, and only when activate is set.
        var ownsFront = activate ? OwnsForeground() : null;
        if (TabShowRules.LogUnknownFront(activate, ownsFront)) NoteUnknownFront();
        if (TabShowRules.TakesKeyboard(activate, ownsFront))
        {
            if (win.HelperStopped) _views.TellHelperStopped(win);
            // Admin windows are never hidden (WindowOps.Hide): the active tab goes above any left shown.
            if (HoldsAdminWindows()) RaiseShown();
            // An admin window: Focus's own call, no helper Activate (docs/ELEVATED_APPS.md op list). Logged for
            // the owner test of whether it gets past the foreground lock.
            var ok = Native.SetForegroundWindow(win.Hwnd);
            if (win.Saved.ViaHelper) Store.Log($"admin tab 0x{win.Hwnd.ToInt64():X} [{win.Process}]: SetForegroundWindow {ok}, in front: {Native.GetForegroundWindow() == win.Hwnd}");
        }
        RaiseSide(IntPtr.Zero); // a newly shown app window may lie over it; only while this view is in front
    }

    bool _layoutSkipLogged;
    readonly HashSet<IntPtr> _placeFaulted = [];
    // How PlaceActiveTab put the window in, and the window rect it asked for (null: nothing placed).
    (string How, PxRect Rect)? _asked;
    const string FramelessHow = "frameless";
    bool _wasMinimised; // PlaceActiveTab's read before it restored the window
    readonly Dictionary<IntPtr, (string Line, long At)> _paneLogged = [];

    /// The passive self-check after a layout into area (GlitchRules): Focus's move, then the rect asked for against
    /// EdgeBlockers' own read of it. No call on the window; admin and Hands off windows are skipped in Glitch.
    void CheckLayout(WindowTab win, PxRect area, bool inPane)
    {
        if (_asked is not { } a) return;
        Glitch.Act(win, "move", a.Rect);
        var n = EdgesFor(win).FreshRect(win.Hwnd); // null after an unsure Place: no stale read to compare with
        Glitch.Check(win, a.How, area, a.Rect, n is { } r ? new PxRect(r.Left, r.Top, r.Right, r.Bottom) : null, _wasMinimised,
            inPane);
    }

    /// A passive debug.log line per pane layout (owner check 2026-12-03, PanePlacement.LayoutLine): only Focus's own
    /// numbers and EdgeBlockers' last read of the window, no new call on it. Admin windows and windows without
    /// blockers (Hands off, unsure) have no read and log nothing. Throttled while a drag moves it (PanePlacement.LogDue).
    /// onePane: the whole content area (no split, or one pane), body being that area.
    void LogPaneLayout(WindowTab win, PxRect body, bool onePane = false)
    {
        if (_asked is not { } a || win.Saved.ViaHelper || EdgesFor(win).AppRect(win.Hwnd) is not { } n) return;
        var how = PanePlacement.How(a.How, onePane, win.RegionHides, win.Saved.ShapesItself);
        var nowRect = new PxRect(n.Left, n.Top, n.Right, n.Bottom);
        var line = PanePlacement.LayoutLine(win.Process, ShownRules.PaneOf(ShownLayout(), win.PaneId), how, body, a.Rect, nowRect);
        if (onePane)
        {
            // The most common layout: written only when how it went in, where it was asked to go against the area, or
            // whether the app moved itself or kept bigger changes (PanePlacement.OnePaneKey; review-286 N3, R2).
            var key = PanePlacement.OnePaneKey(how, body, a.Rect, nowRect);
            if (key == win.OnePaneLogged) return;
            win.OnePaneLogged = key;
            // The key changes on every step of a resize from the view's edge, so the line also goes through the
            // throttle below (sweep-perf 2). One one-pane window's state is kept: another's that has no pane blockers goes.
            if (_oneLogged != win.Hwnd && !_paneEdges.ContainsKey(_oneLogged)) _paneLogged.Remove(_oneLogged);
            _oneLogged = win.Hwnd;
        }
        else win.OnePaneLogged = null; // back to one pane later: its line is written again (review-286 R3)
        var now = Environment.TickCount64;
        var last = _paneLogged.GetValueOrDefault(win.Hwnd);
        if (!PanePlacement.LogDue(last.Line, last.At, line, now))
        {
            // Held back by the throttle: the newest held-back line is written once the second is up, so a drag's
            // last layout is never lost (review-263 Low 2). One wait per window at a time.
            if (line == last.Line) { _panePending.Remove(win.Hwnd); return; }
            var waiting = _panePending.ContainsKey(win.Hwnd);
            _panePending[win.Hwnd] = line;
            var h = win.Hwnd;
            if (!waiting) _ = Dispatcher.InvokeAsync(async () => { await Task.Delay((int)PanePlacement.LogEveryMs); FlushPaneLog(h); });
            return;
        }
        _panePending.Remove(win.Hwnd);
        _paneLogged[win.Hwnd] = (line, now);
        Store.Log(line);
        Glitch.Note(line);
    }

    readonly Dictionary<IntPtr, string> _panePending = [];
    IntPtr _oneLogged; // the window whose one-pane line was last throttled

    /// Writes h's held-back layout line, only while its blockers still hold a read of it (never once it is Hands off,
    /// hidden or gone: DestroyAll clears the read). Asks nothing of the window.
    void FlushPaneLog(IntPtr h)
    {
        if (!_panePending.Remove(h, out var line)) return;
        var edges = _active is WindowTab a && a.Hwnd == h ? _edges : _paneEdges.GetValueOrDefault(h);
        if (edges?.AppRect(h) == null) return;
        _paneLogged[h] = (line, Environment.TickCount64);
        Store.Log(line);
        Glitch.Note(line);
    }

    /// A frame-off layout of win (owner, fractal-e: an app put its own whole-window shape back after Focus's cut, so
    /// its title bar covered Focus's top bar and pane strips). One timer per view (review-284 L3), due
    /// CropRules.CropCheckMs after the LAST such layout of a burst (M1): each layout pushes it back. Keyed by tab, so a
    /// window attached again in the meantime is checked as its new tab (N3).
    void ScheduleCropCheck(WindowTab win)
    {
        _cropChecks.Add(win);
        _lastFrameOffLayoutAt = Environment.TickCount64;
        if (_cropCheckRunning) return;
        _cropCheckRunning = true;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                while (CropRules.CheckWaitMs(_lastFrameOffLayoutAt, Environment.TickCount64) is var wait and > 0)
                    await Task.Delay(wait);
            }
            finally { _cropCheckRunning = false; }
            RunCropChecks();
        });
    }

    readonly HashSet<WindowTab> _cropChecks = [];
    long _lastFrameOffLayoutAt;
    bool _cropCheckRunning;
    bool _cropRecheck; // the layout RunCropChecks runs: admin windows aren't placed by it (review-284 N5)

    /// Every window laid out frame-off in the burst, read once (AttachedWindow.CheckCropAfterLayout); one not shown
    /// here now (switched away, popped out, the view minimised or hidden) is skipped unread (L2). A lost one is
    /// logged and laid out again in one layout of the panes concerned (no admin window placed): once more cut
    /// (ApplyCrop cuts the app's new shape), then, if lost again, with its title bar and frame for the rest of this
    /// run (fractal-d's behaviour). Bounded: a cut that holds stops it, a give-up ends it for the window.
    /// Passive on a fault: the next layout goes on as before.
    void RunCropChecks()
    {
        try
        {
            var wins = _cropChecks.ToList();
            _cropChecks.Clear();
            var shownHere = ((IViewHost)this).IsShown ? ShownWindowsHere().ToHashSet() : new HashSet<WindowTab>();
            var again = new List<(WindowTab Win, CropRules.LostCrop What)>();
            foreach (var win in wins)
            {
                var shown = !win.Released && !win.PoppedOut && shownHere.Contains(win) && _ws?.Tabs.Contains(win) == true;
                var what = win.Saved.CheckCropAfterLayout(shown);
                if (what == CropRules.LostCrop.Held && shown) { LogHeld(win); _recutLater.Remove(win.Hwnd); }
                if (what is CropRules.LostCrop.Skip or CropRules.LostCrop.Held) continue;
                if (CropLostLog.Allow(Environment.TickCount64, out var dropped))
                {
                    var line = CropRules.LostLine(win.Process, what, win.Saved.LostTimes)
                        + (dropped == 0 ? "" : $" ({dropped} lines before it left out)");
                    Store.Log(line);
                    Glitch.Note(line);
                }
                if (what == CropRules.LostCrop.Later) RecutLater(win); // not in this layout (review-287 S4)
                else again.Add((win, what));
            }
            if (again.Count == 0) return;
            // Only the panes concerned: another pane's window is placed again only when it lost its cut.
            foreach (var (w, _) in again) _otherBodies.Remove(w.Hwnd);
            _cropRecheck = true;
            try { PositionActiveWindow(focusedOnly: true); }
            finally { _cropRecheck = false; }
            foreach (var (w, what) in again)
            {
                // Given up: the layout turned its frame back on (ClearCrop); if it wasn't placed, do it here.
                if (what == CropRules.LostCrop.GiveUp && w.Saved.FrameOff) w.Saved.ClearCrop();
                // Cut again but not placed frame-off (not checked again): its count starts over (L2).
                if (what == CropRules.LostCrop.Recut && !_cropChecks.Contains(w)) w.Saved.LostCheckEnded();
            }
        }
        catch (Exception ex) { if (_stepFaultLogged.Add("crop check")) Store.Log($"layout failed crop check: {ex}"); }
    }

    static readonly LogLimit CropLostLog = new(10, 600_000);

    /// "crop held at check": once per tab show, for a window Focus still cuts. Hands off first; one region read.
    void LogHeld(WindowTab win)
    {
        if (win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid) || win.Saved.CutAsked == null || !_heldLogged.Add(win.Hwnd)) return;
        if (Native.GetWindowRgnBox(win.Hwnd, out var box) != Native.RGN_ERROR && CropHeldLog.Allow(Environment.TickCount64, out _))
            Store.Log(TopCut.HeldLine(win.Process, ToBox(box), Environment.TickCount64 - _lastFrameOffLayoutAt));
    }

    /// Passive self-check (crop-diagnosis c): once a second while this view is shown, each shown window Focus still
    /// cuts has its region and rect read (after the Hands off check; no message to the app, nothing changed). Its
    /// first loss per show is logged. Started by every frame-off layout, stopped once the view isn't shown.
    void WatchCrops()
    {
        if (_cropWatch == null)
        {
            _cropWatch = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _cropWatch.Tick += (_, _) => Guarded("crop watch", CheckCropsNow);
        }
        if (!_cropWatch.IsEnabled) _cropWatch.Start();
    }

    void CheckCropsNow()
    {
        if (!((IViewHost)this).IsShown) { _cropWatch?.Stop(); return; }
        var watched = WatchPosted();
        var fg = Native.GetForegroundWindow();
        foreach (var win in ShownWindowsHere())
        {
            if (win.Released || win.PoppedOut || win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid)) continue; // first
            if (win.Saved.CutAsked is not { } asked || _goneLogged.Contains(win.Hwnd) || !_laidOut.TryGetValue(win.Hwnd, out var laid)) continue;
            watched = true;
            var type = Native.GetWindowRgnBox(win.Hwnd, out var box);
            if (!Native.GetWindowRect(win.Hwnd, out var wr)
                || !CropRules.CropLost(type != Native.RGN_ERROR, ToBox(box), ToBox(asked))) continue;
            _goneLogged.Add(win.Hwnd);
            if (!CropWatchLog.Allow(Environment.TickCount64, out var dropped)) continue;
            Store.Log(TopCut.GoneLine(win.Process, type == Native.RGN_ERROR ? null : ToBox(box), type == Native.SIMPLEREGION,
                wr.Width, wr.Height, laid.W, laid.H, Environment.TickCount64 - laid.At, fg == win.Hwnd)
                + (dropped == 0 ? "" : $" ({dropped} lines before it left out)"));
        }
        if (!watched) _cropWatch?.Stop(); // nothing cut here: the next frame-off layout starts it again
    }

    /// review-290 S3: a shown window laid out while its calls were posted went in with its title bar (no region on a hung
    /// app). On the crop watch's tick: once its calls aren't posted any more (HungRule.KeepPostingMs after it answers)
    /// and any background region removal is done, the view is laid out once, so it is cut again. True while one waits.
    bool WatchPosted()
    {
        if (_postedHere.Count == 0) return false;
        var shown = ShownWindowsHere().Where(t => _postedHere.Contains(t.Hwnd) && !t.Released).ToList();
        _postedHere.IntersectWith(shown.Select(t => t.Hwnd)); // gone from here: its next showing lays it out anyway
        var answered = shown.Where(t => !WindowOps.Posting(t.Saved) && !t.Saved.ClearPending).ToList();
        if (answered.Count == 0) return _postedHere.Count > 0;
        foreach (var t in answered) _postedHere.Remove(t.Hwnd);
        Store.Log($"answering again [{string.Join(", ", answered.Select(t => t.Process))}]: laid out again");
        PositionActiveWindow();
        return _postedHere.Count > 0;
    }
    readonly HashSet<IntPtr> _postedHere = [];

    /// win, just laid out, goes into the z-order slot straight above another tab of a view hosted here whose posted hide
    /// may not have landed (WindowOps.HidePending): only while this view is on top, once per posted hide, and never
    /// over anything that was over that tab (HungRule.RaiseOverPendingHide, review-290 R1). Asks nothing of a tab with
    /// no posted hide; the window above it is checked for Hands off before its handle is passed on.
    void RaiseOverPendingHide(WindowTab win)
    {
        var a = _views.Views.Where(v => _views.HostWindowOf(v) == this).SelectMany(v => v.Tabs).OfType<WindowTab>()
            .FirstOrDefault(t => t != win && !t.Released && !t.Saved.RaisedOverPendingHide && WindowOps.HidePending(t.Saved));
        if (a == null || ViewOnTop() is var top && !top) return; // not on top: asked again at a later layout
        var above = Native.GetWindow(a.Hwnd, Native.GW_HWNDPREV); // a read: zero when it is the top window
        var straight = above == win.Hwnd;
        if (HungRule.RaiseOverPendingHide(top, a.Saved.RaisedOverPendingHide, straight,
                aboveHandsOffOrUnknown: above != IntPtr.Zero && !straight && HandsOff.WindowOrUnknown(above)))
            WindowOps.PutUnder(win.Saved, above);
        a.Saved.RaisedOverPendingHide = true; // once per posted hide, raised or not
    }

    DispatcherTimer? _cropWatch;
    readonly Dictionary<IntPtr, (int W, int H, long At)> _laidOut = [];
    readonly HashSet<IntPtr> _goneLogged = [], _heldLogged = [];
    // Each line its own budget: tab switches' held lines never use up the gone lines' (review-287 S3).
    static readonly LogLimit CropWatchLog = new(10, 600_000), CropHeldLog = new(10, 600_000);

    /// A window gone from this view's panes: the watch forgets it.
    void ForgetWatched(IntPtr h)
    {
        _laidOut.Remove(h);
        _goneLogged.Remove(h);
        _heldLogged.Remove(h);
        _recutLater.Remove(h);
    }

    /// review-287 S4: a window that shapes itself lost its overflow cut again right after its recut (CropRules.LostCrop
    /// .Later): cut once more after CropRules.RecutLaterMs, at most once until a check finds it held or it is shown
    /// again. Its frame stays off throughout.
    void RecutLater(WindowTab win)
    {
        if (!_recutLater.Add(win.Hwnd)) return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(CropRules.RecutLaterMs);
            if (win.Released || _ws?.Tabs.Contains(win) != true) return;
            _otherBodies.Remove(win.Hwnd);
            PositionActiveWindow(focusedOnly: true);
        });
    }

    readonly HashSet<IntPtr> _recutLater = [];

    static bool IsEmpty(Native.RECT r) => r.Width <= 0 || r.Height <= 0;

    /// Run one layout step, logging an exception instead of letting it out (PositionActiveWindow): once per step
    /// until it gets through again. False if it threw.
    bool Guarded(string what, Action step)
    {
        try { step(); _stepFaultLogged.Remove(what); return true; }
        catch (Exception ex)
        {
            if (_stepFaultLogged.Add(what)) Store.Log($"layout failed {what}: {ex}");
            return false;
        }
    }

    readonly HashSet<string> _stepFaultLogged = [];

    /// Move/resize a hidden non-helper window to r before showing it, so it never flashes at its old rect/size.
    static bool MoveWhileHiddenIfNeeded(AttachedWindow saved, Native.RECT r)
    {
        if (saved.ViaHelper) return false;
        var h = new IntPtr(saved.Hwnd);
        if (Native.IsWindowVisible(h)) return false;
        if (Native.GetWindowRect(h, out var cur)
            && cur.Left == r.Left && cur.Top == r.Top && cur.Right == r.Right && cur.Bottom == r.Bottom)
            return false;
        return WindowOps.Place(saved, r.Left, r.Top, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// PositionActiveWindow's placement of the active tab's window: frameless (for self-drawn Chromium/Electron frames,
    /// strictly inside its pane body) or with its title bar strictly inside its pane body. Never shifts any window
    /// above Host.Top to crop its title bar.
    bool PlaceActiveTab(WindowTab win, Point tl, Point br, PxRect? clip, bool mayCrop)
    {
        // The same two reads as ever, in the same order: whether it was minimised is kept for the self-check (Glitch).
        if (Native.IsZoomed(win.Hwnd) || (_wasMinimised = Native.IsIconic(win.Hwnd)))
        {
            var restoreRect = LayoutRect(win, tl, br, clip ?? AreaOf(tl, br));
            WindowOps.RestoreToRect(win.Saved, restoreRect, StrayRule.RestoreActivates(_noKeyboard)); // never activated behind (review-285 R1)
            Glitch.Act(win, "restore");
        }
        win.Saved.RecheckCanCrop(); // a region it had when attached may be gone (T3 Code attached maximized)
        win.RegionHides = RegionHidesFor(win);
        _frameOnWhy = null;
        // Never crop title bars above Host.Top: every held window sits strictly inside its pane body (AreaOf(tl, br)).
        var frameOff = mayCrop && PlaceFrameless(win, tl, br, clip);
        NoteFrameOn(win, frameOff ? null : !mayCrop ? "layout failed earlier, until next shown" : _frameOnWhy);
        if (!frameOff)
        {
            // Title bar shown: remove any crop first, then place strictly inside its pane body so no window border
            // or line can reach onto Focus's TopRow or neighboring pane strips.
            var frameWasOff = win.Saved.FrameOff;
            win.OverflowCut = null; // no region: it keeps today's behaviour (no overflow cut)
            win.Saved.ClearCrop();
            // DWM's frame just came back on: its invisible borders may not read back yet, so lay the window out once
            // more shortly after, with the borders it has by then. Only when it really came back: a hung app's removal
            // runs in the background and may never finish.
            if (frameWasOff && !win.Saved.FrameOff) _ = Dispatcher.InvokeAsync(async () => { await Task.Delay(150); PositionActiveWindow(); });
            var r = LayoutRect(win, tl, br, clip ?? AreaOf(tl, br));
            _asked = ("title bar", new PxRect(r.Left, r.Top, r.Right, r.Bottom));
            // Posted to a hung app (HungRule): it lands later, so no read of it now is compared with the ask (the self-check,
            // the pane log and the pane floor would see the old rect and lay it out again).
            if (!IsEmpty(r))
            {
                var movedHidden = MoveWhileHiddenIfNeeded(win.Saved, r);
                if (WindowOps.Place(win.Saved, r.Left, r.Top, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW) || movedHidden)
                    _asked = null;
            }
        }
        return false;
    }

    static PxRect AreaOf(Point tl, Point br) => new((int)tl.X, (int)tl.Y, (int)br.X, (int)br.Y);

    /// Can a region hide what win draws past its area? Always false: Focus always places held windows strictly inside
    /// their pane body (never shifted above Host.Top or past the body edge), so no app can draw a border or line across
    /// Focus's TopRow or neighboring pane strips. Still reads the window class and style (after the admin / Hands off
    /// check) so Chromium/Electron windows keep OwnFrame set for harmless whole-window regions in PlaceFrameless.
    static bool RegionHidesFor(WindowTab win)
    {
        if (win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid)) return false;
        var ex = (long)Native.GetWindowLongPtr(win.Hwnd, Native.GWL_EXSTYLE);
        // Its class (no message): every Chromium/Electron window is decided up front, custom or system frame (owner
        // 2026-12-07; fractal-k: Stremio Enhanced). Kept on the record (OwnFrame), so its crop record knows a
        // whole-window region of it is harmless (OursOrReplaced).
        var cls = Native.GetClass(win.Hwnd);
        var shapes = TopCut.ShapesItself(cls, win.Saved.ReplacesCrop);
        win.Saved.OwnFrame = TopCut.Chromium(cls);
        if (TopCut.StylesDue(win.StylesLogged, ex, shapes))
        {
            win.StylesLogged = (ex, shapes);
            Store.Log(TopCut.StylesLine(win.Process, (long)Native.GetWindowLongPtr(win.Hwnd, Native.GWL_STYLE), ex, shapes, TopCut.Chromium(cls)));
        }
        return false;
    }

    /// The app replaced Focus's crop during this layout (AttachedWindow.ShapesItself turned true) after the layout had
    /// read the old rule and cut it: lay it out once more from the dispatcher, never inside this layout, so it goes
    /// inside its body now rather than at the next move.
    /// shapedBefore: ShapesItself before this layout placed it; only a flip during it queues (review-287 N1), so a
    /// window whose RegionHides is true for another reason (admin, Hands off, a throw) never queues again and again.
    void QueueInsideLayout(WindowTab win, bool shapedBefore)
    {
        if (!TopCut.FlippedInLayout(shapedBefore, win.Saved.ShapesItself, win.RegionHides)
            || win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid) || !_insideQueued.Add(win.Hwnd)) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _insideQueued.Remove(win.Hwnd);
            _otherBodies.Remove(win.Hwnd); // placed again even when it's in a pane that isn't focused
            PositionActiveWindow(focusedOnly: true);
        });
    }

    readonly HashSet<IntPtr> _insideQueued = []; // per window (review-287 N2)

    /// The app window's rectangle cut back to Focus's client area, so it never lies over Focus's resize
    /// border. That border is Focus's invisible frame just outside its visible edge; the app's own
    /// invisible resize borders sit there when its visible frame lines up with the content area's edge,
    /// and the app (an owned window, so above Focus) then takes the drag and resizes itself instead of
    /// Focus (owner bug 2026-11-27, Brave, right edge). The cost is a strip of content background as
    /// wide as the app's invisible border (7 px at 100%) on the sides that touch Focus's edge, where
    /// the app's border now lies inside Focus. Maximized, Focus has no resize border: nothing is cut.
    /// The top edge has no frame (ViewWindow.Caption.cs): its resize edge is inside the top row, which
    /// the content area, and so every app window, sits below.
    Native.RECT KeepOffResizeBorder(Native.RECT r)
    {
        if (Native.IsZoomed(_hwnd) || !Native.GetClientRect(_hwnd, out var cr)) return r;
        var o = new Native.POINT();
        if (!Native.ClientToScreen(_hwnd, ref o)) return r;
        return new Native.RECT
        {
            Left = Math.Max(r.Left, o.X), Top = Math.Max(r.Top, o.Y),
            Right = Math.Min(r.Right, o.X + cr.Width), Bottom = Math.Min(r.Bottom, o.Y + cr.Height),
        };
    }

    /// Laid out with its title bar, but without DWM's frame: an app that paints its own bar and buttons
    /// (TitleBars.DrawsOwnFrame: Chromium, Electron) has DWM's frame turned off and a region round its visible
    /// frame, so every way of letting go sets it back. DWM's drop shadow
    /// otherwise falls on Focus's tab rail and bottom row along the window's left and bottom edges (owner
    /// 2026-11-28, T3 Code). False when the app keeps DWM's frame; the caller then lays it out with it.
    /// Placed strictly inside its pane body (TopCut.Borders with RegionHides false is default, so no borders reach past
    /// the body edge).
    bool PlaceFrameless(WindowTab win, Point tl, Point br, PxRect? clip)
    {
        // The same checks as before (ViaHelper, a record read, now first); why one kept the frame on goes to
        // _frameOnWhy (no new call).
        if (win.Saved.ViaHelper) return false;
        if (CropRules.FrameOnWhy(win.Saved.CanCrop, win.CropShowsThrough, win.Saved.CropLostThisRun) is { } no) { _frameOnWhy = no; return false; }
        if (Native.IsHungAppWindow(win.Hwnd)) { _frameOnWhy = "not responding"; return false; }
        if (!TitleBars.DrawsOwnFrame(win.Hwnd, win.Saved.Borders(), out var notOwn))
        {
            // A Chromium/Electron window said no: its numbers (review-270 M2). Any other keeps DWM's frame by design.
            _frameOnWhy = notOwn is { } n ? CropRules.NotSelfDrawnWhy(n.Class, n.ClientOffset, n.BordersTop, win.Saved.FrameOff) : null;
            return false;
        }
        // A window DWM composes past a region is placed with no borders outside its area: its window rect is the area.
        var pb = TopCut.Borders(ToPx(win.Saved.Borders()), win.RegionHides);
        var b = new Native.RECT { Left = pb.Left, Top = pb.Top, Right = pb.Right, Bottom = pb.Bottom };
        Native.RECT r;
        CropRules.Box v;
        if (clip is { } body)
        {
            var (w, region) = PanePlacement.Frameless(body, pb);
            (r, v) = (new Native.RECT { Left = w.Left, Top = w.Top, Right = w.Right, Bottom = w.Bottom }, region);
        }
        else
        {
            r = LayoutRect(win, tl, br, borders: b);
            v = CropRules.VisibleRegion(new(r.Left, r.Top, r.Right, r.Bottom), new(b.Left, b.Top, b.Right, b.Bottom));
        }
        if (IsEmpty(r) || v.IsEmpty) { _frameOnWhy = "no room"; return false; } // never cut the window to nothing
        // Cut first, then move, as PlaceCropped does.
        var plain = new Native.RECT { Left = v.Left, Top = v.Top, Right = v.Right, Bottom = v.Bottom };
        var before = CropToAsk(win, plain, clip);
        // Placed inside with no borders, its region is the whole window: the app's own over it is harmless.
        if (!win.Saved.ApplyCrop(before, whole: !win.RegionHides && ToBox(before) == ToBox(plain)))
        {
            _frameOnWhy = win.Saved.RefusedHung ? "not responding" : "region not set";
            return false;
        }
        NoteFrameBack(win, FramelessHow);
        if (TitleBars.CropFailure(win.Hwnd) is { } why)
        {
            Store.Log($"frame kept [{Native.GetProcessName(win.Hwnd)}]: {why}");
            win.CropShowsThrough = true;
            _frameOnWhy = $"frame kept: {why}";
            return false;
        }
        // Hung since the check above (HungRule): posted, and the caller lays it out with its title bar, as PlaceCropped.
        var movedHidden = MoveWhileHiddenIfNeeded(win.Saved, r);
        if (WindowOps.Place(win.Saved, r.Left, r.Top, r.Width, r.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW) || movedHidden) { _frameOnWhy = "not responding"; return false; }
        if (!win.Saved.KeepCropAfterMove()) { _frameOnWhy = "region given up after the move"; return false; } // as PlaceCropped
        _asked = (FramelessHow, new PxRect(r.Left, r.Top, r.Right, r.Bottom));
        if (!CutOverflow(win, plain, before, _asked.Value.Rect, clip)) { _frameOnWhy = "region given up after the overflow cut"; return false; }
        return true;
    }

    /// The crop to set before the move: the last overflow cut when it was made for this same plain crop and body (it
    /// most likely still overflows), else the plain crop. CutOverflow puts it right after the move either way.
    static Native.RECT CropToAsk(WindowTab win, Native.RECT plain, PxRect? body) =>
        body is { } b && win.OverflowCut is { } o && o.Body == b && o.Plain == ToBox(plain) ? ToRect(o.Cut) : plain;

    /// After the move into a pane body (owner 2026-12-04, "Cut the overflow"): a window that stayed bigger than its
    /// pane, or went elsewhere, has its crop cut to the body (PanePlacement.OverflowCut), so it never covers a divider,
    /// a neighbour or the view's edge; one that fits gets the plain crop back. One pane, an admin window (never
    /// cropped: its title-bar layout keeps today's behaviour) or a Hands off one: nothing is read. False: the region
    /// couldn't be set (as KeepCropAfterMove), the caller lays it out with its title bar.
    bool CutOverflow(WindowTab win, Native.RECT plain, Native.RECT before, PxRect asked, PxRect? body)
    {
        if (body is not { } b || win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid) || !Native.GetWindowRect(win.Hwnd, out var wr))
        {
            win.OverflowCut = null;
            _overflowLogged.Remove(win.Hwnd); // a split opened again with the same overflow logs it again (review-283 N3)
            return true;
        }
        var now = new PxRect(wr.Left, wr.Top, wr.Right, wr.Bottom);
        var p = ToBox(plain);
        var cut = PanePlacement.OverflowCut(p, asked, now, b);
        // Never cut the window to nothing: the plain crop stays (a window moved wholly out of its pane).
        var hidden = cut.IsEmpty ? (0, 0) : PanePlacement.Hidden(p, asked, now, cut);
        if (cut.IsEmpty) cut = p;
        win.OverflowCut = cut == p ? null : (p, b, cut);
        var last = _overflowLogged.TryGetValue(win.Hwnd, out var l) ? l : ((int, int)?)null;
        _overflowLogged[win.Hwnd] = hidden;
        if (PanePlacement.OverflowDue(last, hidden)) Store.Log(PanePlacement.OverflowLine(win.Process, hidden, win.RegionHides, win.Saved.ShapesItself));
        // Set only when it differs from what went on before the move: a window that fits asks nothing more.
        return cut == ToBox(before) || win.Saved.ApplyCrop(ToRect(cut), whole: !win.RegionHides && cut == p);
    }

    readonly Dictionary<IntPtr, (int W, int H)> _overflowLogged = [];
    static CropRules.Box ToBox(Native.RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
    static PxRect ToPx(Native.RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
    static Native.RECT ToRect(CropRules.Box b) => new() { Left = b.Left, Top = b.Top, Right = b.Right, Bottom = b.Bottom };

    // Why this layout's PlaceFrameless kept DWM's frame on (null: it didn't, or the window keeps it by design), and
    // the reason last logged per window.
    string? _frameOnWhy;
    readonly Dictionary<IntPtr, string> _frameOnLogged = [];

    /// Passive debug.log line (owner 2026-12-04, "the shadow is back"): why a window kept DWM's frame, and so its
    /// shadow over Focus's bars, once per window and again when the reason changes. Only Focus's own records; admin
    /// and Hands off windows (by the pid Focus holds) are never logged.
    /// Passive: whatever it hits, the layout goes on (review-270 M1); a throw here must never fault the placement and
    /// so turn the frame back on. At most FrameOnLog's lines per 10 minutes.
    void NoteFrameOn(WindowTab win, string? why)
    {
        try
        {
            var last = _frameOnLogged.GetValueOrDefault(win.Hwnd);
            if (why == null) { _frameOnLogged.Remove(win.Hwnd); return; }
            if (!CropRules.FrameOnDue(last, why) || !GlitchRules.MayWatch(win.Saved.ViaHelper, () => HandsOff.Pid(win.Saved.Pid))) return;
            _frameOnLogged[win.Hwnd] = why;
            if (!FrameOnLog.Allow(Environment.TickCount64, out var dropped)) return;
            var line = CropRules.FrameOnLine(win.Process, why) + (dropped == 0 ? "" : $" ({dropped} lines before it left out)");
            Store.Log(line);
            Glitch.Note(line);
        }
        catch { } // passive (review-270 M1)
    }
    static readonly LogLimit FrameOnLog = new(10, 600_000);

    /// ApplyCrop just found the frame Focus had turned off drawn again (AttachedWindow.FoundFrameOn) and turned it off:
    /// logged, at most FrameBackLog's lines per 10 minutes. Same gates as NoteFrameOn.
    void NoteFrameBack(WindowTab win, string how)
    {
        try
        {
            if (!win.Saved.FoundFrameOn || !GlitchRules.MayWatch(win.Saved.ViaHelper, () => HandsOff.Pid(win.Saved.Pid))) return;
            if (!FrameBackLog.Allow(Environment.TickCount64, out var dropped)) return;
            var line = CropRules.FrameBackLine(win.Process, how) + (dropped == 0 ? "" : $" ({dropped} lines before it left out)");
            Store.Log(line);
            Glitch.Note(line);
        }
        catch { } // passive: runs between the crop and the move, so a throw must never fault the layout (review-270 M1)
    }
    static readonly LogLimit FrameBackLog = new(5, 600_000);

    /// Raise the active tab's window above any admin window shown behind it. An admin one's raise goes
    /// through the helper and lands later, over the sidebar and email overlays: put them back on top once
    /// the helper has answered, and once more a little later (its move is async). A tab shown
    /// meanwhile goes back above it (AfterAdminRaise).
    void RaiseActive(WindowTab win)
    {
        var done = WindowOps.Raise(win.Saved);
        if (!win.Saved.ViaHelper) return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await done;
            foreach (var ms in new[] { 50, 300 })
            {
                await Task.Delay(ms);
                AfterAdminRaise(win);
            }
        });
    }

    /// Every admin window shown in this window but not on show (never hidden, WindowOps.Hide) follows the
    /// content area too, so none is left over Focus's tab strips or title row after a move or resize. Never
    /// cropped (step 7), so laid out as a window with its title bar.
    /// Split panes (review H3): never over the whole content area but inside a pane body (PanePlacement.AdminPane),
    /// so pane strips, dividers and gaps stay clear. A window shown in a pane is laid out there instead.
    void PlaceShownAdminWindows(Point tl, Point br, IReadOnlyDictionary<Guid, PxRect>? bodies)
    {
        foreach (var v in _views.Views.Where(v => _views.HostWindowOf(v) == this).ToList())
            foreach (var t in v.Tabs.OfType<WindowTab>())
            {
                if (ShownHere(t) || t.Released || !t.Saved.ViaHelper || !Native.IsWindowVisible(t.Hwnd) || Native.IsIconic(t.Hwnd) || IsHeldWindowFullScreen(t.Hwnd)) continue;
                var r = LayoutRect(t, tl, br, AreaOf(tl, br));
                if (bodies != null)
                {
                    var body = bodies[PanePlacement.AdminPane(ShownLayout(), bodies, v == _ws, t.PaneId)];
                    r = LayoutRect(t, Corner(body.Left, body.Top), Corner(body.Right, body.Bottom), body);
                }
                if (IsEmpty(r)) continue;
                WindowOps.Place(t.Saved, r.Left, r.Top, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            }
    }

    /// Where a window with its title bar goes: its visible frame on the content area's edges. clip (a pane body):
    /// its invisible borders are cut back to it too, so they never reach a gap, a divider or another pane.
    /// borders: in place of the window's own (PlaceFrameless, TopCut.Borders).
    Native.RECT LayoutRect(WindowTab win, Point tl, Point br, PxRect? clip = null, Native.RECT? borders = null)
    {
        var b = borders ?? win.Saved.Borders(); // as read before Focus turned its frame off (PlaceFrameless): DWM reads none then
        var r = KeepOffResizeBorder(new Native.RECT
        {
            Left = (int)tl.X - b.Left, Top = (int)tl.Y - b.Top,
            Right = (int)br.X + b.Right, Bottom = (int)br.Y + b.Bottom,
        });
        if (clip is not { } c) return r;
        var p = PanePlacement.Clip(new PxRect(r.Left, r.Top, r.Right, r.Bottom), c);
        return new Native.RECT { Left = p.Left, Top = p.Top, Right = p.Right, Bottom = p.Bottom };
    }

    /// Every pane's shown window goes above any admin window left shown behind it, the focused pane's last.
    /// One pane: RaiseActive(_active).
    void RaiseShown() { foreach (var w in ShownWindowsHere()) RaiseActive(w); }

    /// A view this window hosts has an admin window tab (shown behind the active tab, never hidden).
    bool HoldsAdminWindows() => _views.Views.Where(v => _views.HostWindowOf(v) == this)
        .Any(v => v.Tabs.Any(t => t is WindowTab { Released: false, Saved.ViaHelper: true }));

    /// The foreground window is this view window, one of its tabs' windows, one of its taskbar tab proxies,
    /// or something they own. Null: that can't be told (an unknown name). Each window is checked before it's
    /// asked for its owner (Decision 18).
    internal bool? OwnsForeground()
    {
        var held = HeldPids();
        return OwnerChain.Owns(Native.GetForegroundWindow(),
            h => h == _hwnd || OwnsTaskbarProxy(h) || _ws?.Tabs.Any(t => t is WindowTab w && w.Hwnd == h) == true,
            Native.Owner, h => HandsOff.Look(h, held.GetValueOrDefault(h)));
    }

    /// After a wheel switch over a pill (ViewManager.WheelFront), once ShowView has run. A wheel turn doesn't give
    /// Focus the foreground right that a click, a hotkey or the tray do, and this PC's foreground lock never
    /// expires, so ShowView's Activate is refused while another app has the foreground. Then this window goes to
    /// the top of the ordinary z-order without activation: the app windows and panels it owns come with it (and
    /// over a full-screen app that isn't always-on-top), the keyboard stays where it was. It never goes over a
    /// window in the topmost band (an always-on-top app, or a full-screen one that is topmost). Activated: Focus has
    /// the foreground. Raised: this window lies above the one that has it (or none has it). TabRaised: so does
    /// the shown tab's window (a web or closed tab is inside this one; an admin window is raised by the helper,
    /// later).
    public (bool Activated, bool Raised, bool TabRaised, IntPtr Foreground) RaiseUnactivated()
    {
        var fg = Native.GetForegroundWindow();
        _raisedOver = IntPtr.Zero;
        // If that can't be told (null), raise, as with a listed app in front. "Activated" would be wrong: the view
        // could stay behind that window, with no hint. This view's own dialog would stay above it anyway.
        // The foreground being one of this view's own app windows doesn't put this window in front: it can sit
        // under the main window while its app window is over it (owner report, fractal-f). Raised all the same.
        if (OwnsForeground() == true)
        {
            if (PillWheel.RaiseWhenOwned(fg == _hwnd, ((IViewHost)this).IsShown)) RaiseNoActivate();
            return (true, true, true, fg);
        }
        if (!IsVisible || WindowState == WindowState.Minimized) return (false, false, false, fg);
        RaiseNoActivate();
        var raised = fg == IntPtr.Zero || Above(_hwnd, fg);
        if (raised) _raisedOver = fg; // the sidebar and email panel treat the view as in front (ViewOnTop)
        var win = _active is WindowTab { Released: false, PoppedOut: false } t && Native.IsWindow(t.Hwnd) ? t : null;
        // The fix-ups PositionActive does when activated, none of which needs the foreground: the admin tab
        // over any admin window left shown, then the sidebar and email panel over the shown tab.
        if (win != null && HoldsAdminWindows()) RaiseActive(win);
        RaiseSide(IntPtr.Zero);
        var tabRaised = win == null || win.Saved.ViaHelper || fg == IntPtr.Zero || Above(win.Hwnd, fg);
        return (false, raised, raised && tabRaised, fg);
    }

    /// To the top of the ordinary z-order without activation; the windows it owns come with it.
    void RaiseNoActivate()
    {
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2;
        Native.SetWindowPos(_hwnd, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    /// A quietly restored app window of this view came up in front with the keyboard while this window was behind
    /// another Focus window (StrayRule.Behind.LiftHost): this window comes up under it, without activation.
    public void LiftUnderRestored()
    {
        if (((IViewHost)this).IsShown && _hwnd != IntPtr.Zero) RaiseNoActivate();
    }

    // The foreground window this one was raised over without activation (RaiseUnactivated); zero when none.
    IntPtr _raisedOver;

    /// This view lies over the app in front, raised there by a wheel switch without the keyboard.
    bool RaisedOverForeground() =>
        _raisedOver != IntPtr.Zero && Native.GetForegroundWindow() == _raisedOver && Above(_hwnd, _raisedOver);

    /// Show a short hint unless a toast is already up (it may hold an Undo).
    public void ShowHint(string text)
    {
        if (ToastBar.Visibility != Visibility.Visible) ShowToast(text, duration: TimeSpan.FromSeconds(2));
    }

    /// True when this window's active attached app window (or a dialog it owns) already has the foreground:
    /// calling Window.Activate() would steal focus away from it and cause an app -> Focus -> app bounce.
    bool OwnsActiveForeground()
    {
        if (_active is not WindowTab { Released: false } win) return false;
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (fg == win.Hwnd) return true;
        var held = HeldPids();
        return OwnerChain.Owns(fg, h => h == win.Hwnd, Native.Owner, h => HandsOff.Look(h, held.GetValueOrDefault(h))) == true;
    }

    // place false: the caller selects a tab next (ShowAdded), or SwitchTo already placed on a visible host.
    void BringToFront(bool place = true)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!OwnsActiveForeground()) Activate();
        if (place) PositionActiveWindow(activate: true);
    }

    // ───────────── Keyboard + shutdown ─────────────

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        _pillKeyboardNav = PillFocusRule.IsTabNavigation(e.Key == Key.Tab, ctrl, alt);
        if (ctrl && e.Key == Key.T) { NewWebTab(); e.Handled = true; }
        else if (ctrl && e.Key == Key.W && _active != null && _ws != null) { CloseTab(_ws, _active); e.Handled = true; }
        else if (ctrl && e.Key == Key.L && _active is WebTab) { AddressBar.Focus(); AddressBar.SelectAll(); e.Handled = true; }
        // F2 renames only from the view's own chrome: a web page (WebView2 forwards F2 here) or a
        // text box keeps it, e.g. to edit a spreadsheet cell.
        else if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None && !_renaming
                 && !Host.IsKeyboardFocusWithin && Keyboard.FocusedElement is not (TextBoxBase or HwndHost))
        { BeginRename(true); e.Handled = true; }
        // Esc clears the tab multi-select, unless a text field (the address bar) wants it.
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && _picked.Count > 0 && !_renaming
                 && Keyboard.FocusedElement is not TextBoxBase)
        { ClearPicks(); e.Handled = true; }
        // F6: into the sidebar, then a toast, and back (each lives in its own window, outside this one's Tab order).
        else if (e.Key == Key.F6 && Keyboard.Modifiers == ModifierKeys.None && (ToggleSideKeys() || FocusToast())) e.Handled = true;
        else if (ctrl && e.Key == Key.Tab)
        {
            SelectNext(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    /// Shared main window ✕ / WM_CLOSE minimizes to the taskbar; popped-out view ✕ hides it to the tray.
    /// Windows are only really closed by Delete or Quit, both of which give their windows back first
    /// (or by a logoff, after SessionEnding gave them back).
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        var source = TaskbarRules.CloseSource(_closeFromButton, _closeFromSysCommand);
        _closeFromButton = false;
        _closeFromSysCommand = false;
        base.OnClosing(e);
        if (e.Cancel) return;
        // Really closing (delete, Quit, logoff): free the pages while their windows still exist.
        if (_destroying || _views.Quitting) { DisposeWebViews(); return; }
        e.Cancel = true;
        Store.Log($"view window ({(Shared ? "main" : "popped out")}) close ({source}) -> {(Shared ? "minimize" : "hide to tray")}");
        SavePlacement();
        _views.CloseView(this);
    }

    void SyncUpdatePill()
    {
        if (_views.Updates.AvailableRelease is { } rel)
        {
            UpdatePillButton.ToolTip = $"Focus {rel.Tag} is available — click to update";
            UpdatePillButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdatePillButton.Visibility = Visibility.Collapsed;
        }
    }

    void UpdatePill_Click(object sender, RoutedEventArgs e) =>
        SettingsWindow.Open(this, _views, page: SettingsIndex.UpdatesPage);

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _views.Updates.Changed -= SyncUpdatePill;
        DetachHandsOffToast();
        _cropWatch?.Stop(); // review-287 N5
        DisposeWebViews(); // anything the Closing pass missed; nothing on the second pass usually
        _views.WindowClosed(this);
    }
}
