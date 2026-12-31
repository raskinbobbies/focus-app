using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FocusApp.Tasks;

namespace FocusApp;

/// The view overlay (Decision 16): an always-on-top pill with the current view's dot and name. Dragging it
/// moves it (its spot is kept per monitor); a click opens the list of views (ViewOverlayList).
/// Changed: owner 2026-11-28: two halves. The views half is the dot and name; the apps half shows the view's
/// shown tab (icon and title) and a click there opens the list of its tabs. The mouse wheel over a half steps
/// through views or tabs, live: WM_MOUSEWHEEL, which Windows sends to the window under the pointer ("Scroll
/// inactive windows", on by default), read in the pill's own WndProc (no hooks).
/// Added 2026-11-29 (owner): a search section after the apps half. A click opens the quick switcher's search lined
/// up with the pill (ViewManager.OpenPillSearch: still only one switcher), a click there again closes it; the wheel
/// over it does nothing. The switcher takes the foreground (the click gives Focus that right); the pill never does.
/// Added fractal 9a-2: an overview section at the right end. A click (or Narrator's invoke) opens or closes the overview
/// (ViewManager.ToggleOverview, behind its Hands off guard); the wheel over it does nothing.
/// It never takes activation (WS_EX_NOACTIVATE, MA_NOACTIVATE), so the app being typed in keeps the
/// keyboard. Not in the taskbar or Alt+Tab (WS_EX_TOOLWINDOW). It stays above a window full screen on its monitor
/// (raised again whenever that window may have covered it); with Hide view overlay in full-screen apps on, it
/// hides instead until that window leaves full screen there, is minimised or goes, wherever the foreground moves
/// meanwhile. It steps aside while the taskbar, Start, search or a jump list is in front. Checked on each
/// foreground change, on the shell's full-screen notice to appbars (ABN_FULLSCREENAPP) and, while a window is
/// full screen there, on that window's own events; nothing polls. An exclusive-mode D3D game owns the screen
/// outright, so no ordinary window (this one included) can draw over it. Clicks reach it over elevated windows: UIPI limits messages and
/// hooks between processes, not the mouse input Windows delivers to the window under the pointer, and a
/// topmost window of Focus's own sits above ordinary (and, once raised again, other topmost) windows.
public partial class ViewOverlay : Window
{
    const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3, WM_POINTERACTIVATE = 0x024B, PA_NOACTIVATE = 3, WM_DISPLAYCHANGE = 0x7E, WM_SETTINGCHANGE = 0x1A, WM_MOUSEWHEEL = 0x20A;
    const int SPI_SETWORKAREA = 0x2F, ABM_NEW = 0, ABM_REMOVE = 1, ABN_FULLSCREENAPP = 2;
    const int QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4;
    const long WS_SYSMENU = 0x80000, WS_CAPTION = 0xC00000;
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2;
    const int MarginDip = 8, GapDip = 4;
    static readonly string AddGlyph = ((char)0xE710).ToString(); // Add, as on the + menu
    static readonly string ChevronDown = ((char)0xE70D).ToString(), ChevronUp = ((char)0xE70E).ToString();
    static readonly string AppsGlyph = ((char)0xE737).ToString(); // Multitask: the apps half with no tab shown

    [StructLayout(LayoutKind.Sequential)]
    struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public Native.RECT rc; public IntPtr lParam; }
    [DllImport("shell32.dll")] static extern UIntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    delegate bool MonitorEnumProc(IntPtr mon, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    /// The setting was switched in Settings or the tray: ViewManager shows or closes the overlay.
    public static event Action? Toggled;
    /// False if the setting couldn't be saved (it still applies until Focus quits).
    public static bool SetShown(bool on)
    {
        Settings.Current.ShowViewOverlay = on;
        var saved = Settings.Current.Save();
        Toggled?.Invoke();
        return saved;
    }

    /// Settings → Hide view overlay in full-screen apps was switched: the open overlay checks again.
    public static event Action? FullScreenRuleChanged;
    /// False if the setting couldn't be saved (it still applies until Focus quits).
    public static bool SetHideInFullScreen(bool on)
    {
        Settings.Current.HideOverlayInFullScreen = on;
        var saved = Settings.Current.Save();
        FullScreenRuleChanged?.Invoke();
        return saved;
    }

    readonly ViewManager _views;
    readonly OverlayStart _start = new();
    readonly uint _appBarMsg = RegisterWindowMessage("Focus view overlay appbar");
    IntPtr _hwnd;
    bool _appBar, _pressed, _dragging, _closed, _checkPending, _dpiMoved, _hidden;
    bool _taskbar; // the taskbar, Start, search or a jump list is in front: hidden until the foreground moves on
    // The taskbar itself just came to the front: _taskbar is set only if it is still there after
    // OverlayPlace.TaskbarSettle (a click on a taskbar button hands the foreground on to the app at once).
    readonly DispatcherTimer _taskbarSettle = new() { Interval = OverlayPlace.TaskbarSettle };
    // The full-screen window that hid the pill (zero: shown), and a hook on that window's thread while it does,
    // so leaving full screen without a foreground change is seen (the shell's notice may have come already).
    IntPtr _cover, _coverHook, _coverMoveHook, _watched;
    readonly Native.WinEventProc _onCoverEvent;
    Native.POINT _downAt;
    // Where the pointer holds the pill, in DIPs from its top-left: the same spot on a monitor of another DPI.
    Point _grab;
    ViewOverlayList? _list;
    TaskPillPopover? _taskPopover;
    readonly DispatcherTimer _taskTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool _listApps; // the open list is the apps half's
    AppsScope _appsScope = AppsScope.ThisView;
    // The part of the pill the press was on, and whether the search was open then.
    enum Part { None, Views, Apps, Search, Overview, Task }
    Part _downPart;
    bool _searchAtDown;
    // The search just closed for a list (TickCount64 until then), or the list just opened: foreground changes
    // inside this grace window mustn't close the list. Also track the foreground window at open time so stale
    // out-of-context foreground events for it don't immediately dismiss the list.
    long _keepListUntil;
    IntPtr _listOpenedOverFg;
    const int KeepListMs = 500;

    // The wheel (PillWheel): the views half's is shared with the Focus window's view pill (ViewWheel); the apps
    // half's notches add up and switch at most every PillWheel.MinSwitchGapMs the same way (WheelPacer).
    readonly ViewWheel _viewWheel;
    readonly WheelPacer _tabWheel;
    // What the wheel or the list last switched to and what was shown just after (PillWheel.From): a popped-out
    // tab isn't what is shown, and the next notch must go on from it.
    Workspace? _tabPickIn;
    TabBase? _tabPick, _tabAtPick;
    // The view and tab the apps half shows, watched for changes.
    Workspace? _watchedView;
    TabBase? _watchedTab;

    public ViewOverlay(ViewManager views)
    {
        _views = views;
        _onCoverEvent = (_, _, hwnd, idObject, _, _, _) =>
        {
            if (hwnd == _cover && idObject == Native.OBJID_WINDOW) CheckSoon();
        };
        _viewWheel = new ViewWheel(views, Dispatcher, () => _closed, "view overlay", () => _views.LastView);
        _tabWheel = new WheelPacer(Dispatcher, StepTabs, () => _closed || _views.Quitting, "view overlay");
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            NoActivate(this, _hwnd);
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
            var data = AppBar();
            _appBar = SHAppBarMessage(ABM_NEW, ref data) != UIntPtr.Zero;
            if (!_appBar) Store.Log("view overlay: no full-screen notices from the shell; foreground changes and the full-screen window's own events still decide");
            MoveToMonitor(); // its DPI, before it is measured
            if (_start.HandleReady()) PlaceFirstSoon();
        };
        // WPF raises Loaded before SourceInitialized here: placed once both happened (OverlayStart).
        Loaded += (_, _) => { if (_start.Loaded()) PlaceFirstSoon(); };
        Pill.PreviewMouseLeftButtonDown += Down;
        Pill.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.XButton1) { CloseList("back"); _views.GoBack(); e.Handled = true; }
            else if (e.ChangedButton == MouseButton.XButton2) { CloseList("forward"); _views.GoForward(); e.Handled = true; }
        };
        Pill.MouseMove += (_, _) => { _dpiMoved = false; Move(); };
        Pill.PreviewMouseLeftButtonUp += Up;
        Pill.LostMouseCapture += (_, _) => { if (_pressed) Up(null, null); };
        // The halves have fixed widths; a DPI or font change can still resize it: kept on screen.
        SizeChanged += (_, _) => { if (!_pressed) Dispatcher.BeginInvoke(KeepOnScreen, DispatcherPriority.Loaded); };
        Pill.MouseLeave += (_, _) => { _viewWheel.Leave(); _tabWheel.Reset(); };
        // Narrator's invoke: as a click (Windows may refuse the switcher the foreground then; it says so in debug.log).
        SearchHalf.Invoked += () =>
        {
            if (_closed || _pressed) return;
            _searchAtDown = _views.PillSearchOpen;
            ToggleSearch();
        };
        OverviewHalf.Invoked += () => { if (_closed || _pressed) return; CloseList(); _views.ToggleOverview("pill"); };
        OverviewHalf.ToolTipOpening += (_, _) => OverviewHalf.ToolTip = OverviewKeys.Tip(Settings.Current.OverviewShortcut);
        TaskHalf.Invoked += () => { if (_closed || _pressed) return; ToggleTaskPopover(); };
        _views.ViewsChanged += Refresh;
        _views.RecentChanged += Refresh;
        _views.ShowingAllChanged += Refresh;
        _views.ForegroundChanged += ForegroundMoved;
        _views.ActiveTaskChanged += RefreshTaskChip;
        _taskTimer.Tick += (_, _) => UpdateTaskChipTimer();
        _taskbarSettle.Tick += (_, _) => TaskbarSettled();
        FullScreenRuleChanged += CheckSoon;
        Settings.Current.HandsOffApps.Changed += CheckSoon;
        Closed += (_, _) =>
        {
            _closed = true;
            _views.ViewsChanged -= Refresh;
            _views.RecentChanged -= Refresh;
            _views.ShowingAllChanged -= Refresh;
            _views.ForegroundChanged -= ForegroundMoved;
            _views.ActiveTaskChanged -= RefreshTaskChip;
            _taskTimer.Stop();
            _taskbarSettle.Stop();
            _viewWheel.Stop();
            _tabWheel.Stop();
            Watch(null, null);
            _views.ClosePillSearch(); // a search opened from it goes with it (not another switcher)
            FullScreenRuleChanged -= CheckSoon;
            Settings.Current.HandsOffApps.Changed -= CheckSoon;
            CloseList();
            _watched = IntPtr.Zero;
            WatchCover(IntPtr.Zero);
            if (_appBar) { var data = AppBar(); SHAppBarMessage(ABM_REMOVE, ref data); }
        };
        Refresh();
        RefreshTaskChip();
    }

    /// Placed once it has its handle and its size, then shown (Root starts see-through, so it never flashes elsewhere).
    /// Posted: both events come inside Show(), and a full-screen check must not Hide() it mid-Show.
    void PlaceFirstSoon() => Dispatcher.BeginInvoke(() =>
    {
        if (_closed) return;
        Place();
        Root.Opacity = 1;
        CheckFullScreen();
    }, DispatcherPriority.Loaded);

    APPBARDATA AppBar() => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd, uCallbackMessage = _appBarMsg };

    /// No activation (on a click too), out of the taskbar and Alt+Tab, no Alt+Space menu. Never having the
    /// keyboard, Alt+F4 can't reach it either.
    internal static void NoActivate(Window w, IntPtr h)
    {
        var ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE,
            new IntPtr(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)); // topmost: the Topmost property
        var style = (long)Native.GetWindowLongPtr(h, Native.GWL_STYLE);
        Native.SetWindowLongPtr(h, Native.GWL_STYLE, new IntPtr(style & ~WS_SYSMENU));
        HwndSource.FromHwnd(h)?.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
        {
            if (msg == WM_MOUSEACTIVATE) { handled = true; return new IntPtr(MA_NOACTIVATE); }
            if (msg == WM_POINTERACTIVATE) { handled = true; return new IntPtr(PA_NOACTIVATE); }
            return IntPtr.Zero;
        });
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _appBarMsg && wParam.ToInt64() == ABN_FULLSCREENAPP)
        {
            // A full-screen app opened (lParam true): straight back on top of it, then checked once it settles.
            if (lParam != IntPtr.Zero && IsVisible) Raise();
            CheckSoon();
            ShellFullScreen?.Invoke(); // the hotkeys look again too (Hotkeys.CheckSoon)
        }
        else if (msg == WM_MOUSEWHEEL)
        {
            // Screen pixels in lParam; the delta in wParam's high word (positive: away from the user, up).
            var at = new Point((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
            var part = PartAt(at);
            if (part != Part.None) handled = true; // over the search or overview section: swallowed, nothing switches
            if (part is Part.Views or Part.Apps) Wheel(part == Part.Apps, (short)((wParam.ToInt64() >> 16) & 0xFFFF));
        }
        else if (msg == WM_DISPLAYCHANGE || msg == WM_SETTINGCHANGE && wParam.ToInt64() == SPI_SETWORKAREA)
        {
            // A search placed and sized for the old work area (and the pill may move): closed.
            Dispatcher.BeginInvoke(() => _views.ClosePillSearch());
            Dispatcher.BeginInvoke(Place, DispatcherPriority.Background); // monitors may still be settling
        }
        return IntPtr.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // After the new size: kept on screen, or mid-drag put back under the pointer at the new DPI, once per
        // real mouse move (that move could cross back over the boundary and bounce between the two DPIs).
        Dispatcher.BeginInvoke(() =>
        {
            if (!_dragging) { if (!_pressed) KeepOnScreen(); return; }
            if (_dpiMoved) return;
            _dpiMoved = true;
            Move();
        }, DispatcherPriority.Loaded);
    }

    /// The pill's view: the view used last (as the first row of Alt+`).
    void Refresh()
    {
        if (_closed) return;
        var ws = _views.LastView;
        var item = ws != null ? SwitcherItem.ForView(ws, true, () => { })
            : new SwitcherItem("No view", null, "", "", "", false, () => { });
        DataContext = item;
        var name = _views.ShowingAll ? $"{item.Label}, showing all windows" : item.Label;
        // The window's name is what Narrator reads for it (a Border has no automation peer of its own).
        Title = $"View overlay: {name}";
        AutomationProperties.SetName(this, Title);
        AutomationProperties.SetHelpText(this, "Click the view or the app for a list to switch. Turn the mouse wheel over either to step through them. Click Search to find a view or tab. Drag to move it.");
        RefreshApps();
        if (!_listApps) _list?.SetRows(Rows());
        if (_views.ActiveTask is { } active && ActiveTaskDisplay.ShowPillChip(active)) _taskPopover?.Update(active);
    }

    /// The apps half: the view's shown tab, its icon and title; "No apps" for a view without app or web tabs.
    /// Called again when the view's shown tab, its tabs, or that tab's title or icon change.
    void RefreshApps()
    {
        if (_closed) return;
        var ws = _views.LastView;
        var tabs = ws != null ? _views.PillTabs(ws) : [];
        var tab = ws != null ? Shown(ws, tabs) : null;
        Watch(ws, tab);
        AppIcon.Source = tab?.Icon;
        AppGlyph.Text = tab == null ? AppsGlyph : tab.Icon == null ? tab.FallbackGlyph : "";
        AppTitle.Text = tab != null ? TitleOf(tab)
            : tabs.Count == 0 ? "No apps" : tabs.Count == 1 ? "1 app" : $"{tabs.Count} apps";
        AutomationProperties.SetName(this, $"{Title}, app: {AppTitle.Text}");
        if (_listApps)
        {
            var showScope = AllAppsRules.ShowOverlayScopeToggle(_views.Views.Count);
            if (!showScope) _appsScope = AppsScope.ThisView;
            _list?.SetScopeToggle(showScope, _appsScope);
            _list?.SetRows(TabRows());
        }
    }

    static string TitleOf(TabBase t) => string.IsNullOrWhiteSpace(t.Title) ? "(untitled)" : t.Title;

    /// The tab the apps half shows: the one the wheel or the list switched to while nothing else has been shown
    /// since (a popped-out tab doesn't become the view's shown tab), else the view's shown tab. Never an email.
    TabBase? Shown(Workspace ws, List<TabBase> tabs)
    {
        var t = PillWheel.From(tabs, ws.ActiveTab, _tabPickIn == ws ? _tabPick : null, _tabAtPick);
        return t != null && tabs.Contains(t) ? t : null;
    }

    void Watch(Workspace? ws, TabBase? tab)
    {
        if (_watchedView != ws)
        {
            if (_watchedView != null) { _watchedView.PropertyChanged -= ViewPropertyChanged; _watchedView.Tabs.CollectionChanged -= TabsChanged; }
            _watchedView = ws;
            if (ws != null) { ws.PropertyChanged += ViewPropertyChanged; ws.Tabs.CollectionChanged += TabsChanged; }
        }
        if (_watchedTab != tab)
        {
            if (_watchedTab != null) _watchedTab.PropertyChanged -= TabPropertyChanged;
            _watchedTab = tab;
            if (tab != null) tab.PropertyChanged += TabPropertyChanged;
        }
    }

    /// Any tab shown in the view (a click on the shown one again too) ends what the wheel or the list picked.
    void ViewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Workspace.ActiveTab)) return;
        _tabPick = null;
        RefreshApps();
    }

    // Posted: the view window places a new tab in its area after the list changes.
    void TabsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Dispatcher.BeginInvoke(RefreshApps, DispatcherPriority.Background);

    void TabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabBase.Title) or nameof(TabBase.Icon) or nameof(TabBase.Area)) RefreshApps();
    }

    /// The apps list: current view's tabs (This view) or every view's tabs (All views), greyed ones dimmed.
    /// Picking one does what a click on its tab does (ViewManager.PickTab).
    List<SwitcherItem> TabRows()
    {
        if (_appsScope == AppsScope.AllViews && AllAppsRules.ShowOverlayScopeToggle(_views.Views.Count))
            return AllTabRows();
        if (_views.LastView is not { } ws) return [];
        var tabs = _views.OrderedViewTabs(ws);
        if (tabs.Count == 0) return [new SwitcherItem("No apps", null, AppsGlyph, "", "", false, () => { }) { Dim = true }];
        var shown = Shown(ws, tabs);
        return tabs.Select(t => new SwitcherItem(TitleOf(t), null, t.Icon == null ? t.FallbackGlyph : "",
            t.HelperStopped ? "Helper stopped" : t.IsClosed ? "Closed" : t.PoppedOut ? "Popped out" : "", "", t == shown,
            () => Picked(ws, t, "list")) { Icon = t.Icon, Dim = t.IsClosed || t.HelperStopped }).ToList();
    }

    List<SwitcherItem> AllTabRows()
    {
        var last = _views.LastView;
        var shown = last != null ? Shown(last, _views.OrderedViewTabs(last)) : null;
        var all = AllAppsRules.FlattenAllApps(_views.Views, ws => ws == last, ws => _views.OrderedViewTabs(ws));
        if (all.Count == 0) return [new SwitcherItem("No apps", null, AppsGlyph, "", "", false, () => { }) { Dim = true }];
        return all.Select(m => new SwitcherItem(TitleOf(m.Tab), null, m.Tab.Icon == null ? m.Tab.FallbackGlyph : "",
            ViewName(m.View), "", m.View == last && m.Tab == shown, () => Picked(m.View, m.Tab, "list"))
            { Icon = m.Tab.Icon, Dim = m.Tab.IsClosed || m.Tab.HelperStopped, DetailColour = m.View.Colour }).ToList();
    }

    static string ViewName(Workspace ws) => string.IsNullOrWhiteSpace(ws.Name) ? "(unnamed)" : ws.Name;

    /// Kept after the pick: showing the tab assigns the view's ActiveTab, which forgets the last pick.
    void Picked(Workspace ws, TabBase t, string cause)
    {
        _views.PickTab(ws, t, cause);
        _tabPickIn = ws;
        _tabPick = t;
        _tabAtPick = ws.ActiveTab;
        RefreshApps();
    }

    /// The part of the pill under a screen point (physical pixels): None over the shadow's margin and the dividers.
    Part PartAt(Point screen)
    {
        if (_closed || !IsVisible || PresentationSource.FromVisual(this) == null) return Part.None;
        static bool Within(FrameworkElement e, Point p)
        {
            var l = e.PointFromScreen(p);
            return l.X >= 0 && l.Y >= 0 && l.X < e.ActualWidth && l.Y < e.ActualHeight;
        }
        if (TaskHalf.Visibility == Visibility.Visible && Within(TaskHalf, screen)) return Part.Task;
        return Within(AppsHalf, screen) ? Part.Apps : Within(ViewsHalf, screen) ? Part.Views
            : Within(SearchHalf, screen) ? Part.Search : Within(OverviewHalf, screen) ? Part.Overview : Part.None;
    }

    /// A wheel turn over a half: whole notches (high-resolution deltas added up) become steps, down the list
    /// for a turn towards the user.
    void Wheel(bool apps, int delta)
    {
        if (_closed || _views.Quitting || _pressed) return; // pressed: a click or a drag is under way
        if (apps ? _tabWheel.Turn(delta) : _viewWheel.Turn(delta)) CloseList("wheel");
    }

    /// The view's tabs in tab-bar order, passing emails and greyed tabs (PillWheel.IsStop). The switch is a
    /// click on its tab.
    void StepTabs(int steps)
    {
        // A parked view's tabs: only a click resumes it (stepping would, through Open).
        if (_views.LastView is not { Parked: false } ws) return;
        var tabs = _views.PillTabs(ws);
        var from = Shown(ws, tabs);
        var to = PillWheel.Next(tabs, t => PillWheel.IsStop(t.IsEmail, t.IsClosed, t.HelperStopped), from, steps);
        if (to == null || to == from) return;
        Picked(ws, to, "wheel");
        _views.WheelFront(ws, "view overlay"); // the shown tab's window comes to the front with its view
    }

    /// The same views in the same order as Alt+` (ViewManager.SwitchOrder), then New view.
    List<SwitcherItem> Rows()
    {
        var last = _views.LastView;
        var rows = _views.SwitchOrder().Select(ws => SwitcherItem.ForView(ws, ws == last, () => _views.Open(ws))).ToList();
        rows.Add(new SwitcherItem("New view", null, AddGlyph, "", "", false, _views.NewView));
        return rows;
    }

    // Monitors, in physical pixels.
    static Box BoxOf(Native.RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
    static string KeyOf(Native.MONITORINFOEX m) => OverlayPlace.MonitorKey(m.szDevice, BoxOf(m.rcMonitor));

    static IntPtr FindMonitor(string? key)
    {
        if (key == null) return IntPtr.Zero;
        var found = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (mon, _, _, _) =>
        {
            if (!string.Equals(KeyOf(Native.MonitorInfo(mon)), key, StringComparison.OrdinalIgnoreCase)) return true;
            found = mon;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    int Px(int dip) => (int)Math.Round(dip * Native.GetDpiForWindow(_hwnd) / 96.0);

    /// On the monitor it was last left on (the primary one if that is gone), at that monitor's saved spot.
    /// At start, after a display change and after a late read of settings.json. Moved onto the monitor first, so it takes that monitor's DPI and
    /// size before its spot is clamped.
    public void Place()
    {
        if (_hwnd == IntPtr.Zero || _closed || _pressed) return; // pressed: a click or a drag is under way
        var info = MoveToMonitor();
        UpdateLayout(); // measured at that monitor's DPI before its size is read
        Native.GetWindowRect(_hwnd, out var r);
        var spot = Settings.Current.OverlaySpots.TryGetValue(KeyOf(info), out var s) ? s : (OverlaySpot?)null;
        var (x, y) = OverlayPlace.At(spot, r.Width, r.Height, BoxOf(info.rcWork), Px(MarginDip));
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | Native.SWP_NOACTIVATE);
        UpdateChevron();
        CheckSoon(); // maybe on another monitor now (a game's resolution switch moved the hidden pill)
    }

    Native.MONITORINFOEX MoveToMonitor()
    {
        var mon = FindMonitor(Settings.Current.OverlayMonitor);
        if (mon == IntPtr.Zero) mon = Native.MonitorFromPoint(default, Native.MONITOR_DEFAULTTOPRIMARY);
        var info = Native.MonitorInfo(mon);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, info.rcWork.Left, info.rcWork.Top, 0, 0, SWP_NOSIZE | Native.SWP_NOACTIVATE);
        return info;
    }

    /// Fully inside the work area of the monitor it is on (after a DPI change resized it).
    void KeepOnScreen()
    {
        if (_hwnd == IntPtr.Zero || _closed) return;
        Native.GetWindowRect(_hwnd, out var r);
        var work = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
        var (x, y) = OverlayPlace.Clamp(r.Left, r.Top, r.Width, r.Height, BoxOf(work));
        if (x != r.Left || y != r.Top)
            Native.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        UpdateChevron();
    }

    /// The chevron points the way the list would open from here (OverlayPlace.OpensUp, as ListAt uses): after
    /// every place, drag step, drop, DPI change and monitor change.
    void UpdateChevron()
    {
        if (_hwnd == IntPtr.Zero || _closed) return;
        Native.GetWindowRect(_hwnd, out var r);
        var work = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
        var glyph = OverlayPlace.OpensUp(BoxOf(r), BoxOf(work)) ? ChevronUp : ChevronDown;
        if (Chevron.Text != glyph) Chevron.Text = AppsChevron.Text = glyph;
    }

    void Down(object sender, MouseButtonEventArgs e)
    {
        Native.GetCursorPos(out _downAt);
        Native.GetWindowRect(_hwnd, out var r);
        var scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        _grab = new Point((_downAt.X - r.Left) / scale, (_downAt.Y - r.Top) / scale);
        // A divider counts as the views half, as before the search section.
        // By x only, so a divider counts as the section on its left.
        _downPart = e.GetPosition(OverviewHalf).X >= 0 ? Part.Overview : e.GetPosition(SearchHalf).X >= 0 ? Part.Search : e.GetPosition(AppsHalf).X >= 0 ? Part.Apps : Part.Views;
        if (TaskHalf.Visibility == Visibility.Visible && e.GetPosition(TaskHalf).X >= 0) _downPart = Part.Task;
        _searchAtDown = _views.PillSearchOpen;
        _pressed = true;
        _dragging = false;
        Pill.CaptureMouse();
        e.Handled = true;
    }

    /// Moved past Windows' drag distance: a drag, which follows the pointer (no system move loop, so no
    /// drop strip and no activation).
    void Move()
    {
        if (!_pressed) return;
        Native.GetCursorPos(out var p);
        if (!_dragging)
        {
            const int SM_CXDRAG = 68, SM_CYDRAG = 69;
            if (!OverlayPlace.IsDrag(p.X - _downAt.X, p.Y - _downAt.Y,
                Math.Max(Native.GetSystemMetrics(SM_CXDRAG), Px(4)),
                Math.Max(Native.GetSystemMetrics(SM_CYDRAG), Px(4)))) return;
            _dragging = true;
            CloseList("drag");
            _views.ClosePillSearch(); // it would be left behind where the pill was
        }
        var scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        Native.SetWindowPos(_hwnd, IntPtr.Zero, p.X - (int)Math.Round(_grab.X * scale), p.Y - (int)Math.Round(_grab.Y * scale), 0, 0,
            SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        UpdateChevron();
    }

    void Up(object? sender, MouseButtonEventArgs? e)
    {
        if (!_pressed) return;
        _pressed = false;
        var dragged = _dragging;
        if (e != null) { e.Handled = true; Pill.ReleaseMouseCapture(); }
        _dragging = false;
        if (dragged) Dropped();
        else if (e == null) return;
        else if (_downPart == Part.Search) ToggleSearch();
        else if (_downPart == Part.Overview) { CloseList(); _views.ToggleOverview("pill"); }
        else if (_downPart == Part.Task) ToggleTaskPopover();
        else ToggleList(_downPart == Part.Apps);
    }

    /// The search section: opens the quick switcher's search lined up with the pill (the list closes), or closes the
    /// search if it was open when the button went down. Opened in this click (synchronous): the click gives Focus
    /// the right to take the foreground, which the switcher needs to be typed in.
    void ToggleSearch()
    {
        CloseList();
        _list = null;
        if (_searchAtDown) { _views.ClosePillSearch(); return; }
        if (_views.Quitting) return;
        Native.GetWindowRect(_hwnd, out var r);
        var work = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
        _views.OpenPillSearch(new SwitcherAnchor(BoxOf(r), BoxOf(work), PillInset(r), Px(GapDip)));
    }

    /// The pill's card's left edge, in pixels from its window's (Root's margin, as laid out at this DPI).
    int PillInset(Native.RECT r) => (int)Math.Round(Pill.PointToScreen(new Point(0, 0)).X) - r.Left;

    /// A drag ended: clamped onto the monitor it was dropped on, and that spot kept for that monitor.
    void Dropped()
    {
        KeepOnScreen();
        Native.GetWindowRect(_hwnd, out var r);
        var info = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST));
        var key = KeyOf(info);
        Settings.Current.SetOverlaySpot(key, OverlayPlace.SpotOf(r.Left, r.Top, BoxOf(info.rcWork)));
        Settings.Current.OverlayMonitor = key;
        if (!Settings.Current.Save()) Store.Log("view overlay: its spot wasn't saved");
    }

    /// apps: the apps half's list of tabs, else the list of views. A click on the half whose list is open closes
    /// it; on the other half, that half's list takes its place.
    void ToggleList(bool apps)
    {
        CloseTaskPopover();
        if (_list != null)
        {
            var same = _listApps == apps;
            CloseList("toggle");
            _list = null;
            if (same) return;
        }
        if (_views.Quitting) return;
        // Before the list opens: the keyboard goes back to the app, and that foreground change mustn't close the list.
        _keepListUntil = _views.ClosePillSearch() ? Environment.TickCount64 + KeepListMs : 0;
        _listOpenedOverFg = Native.GetForegroundWindow();
        _keepListUntil = Math.Max(_keepListUntil, Environment.TickCount64 + OverlayDismissRule.OpenGraceMs);
        Native.GetWindowRect(_hwnd, out var r);
        var work = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
        var inset = PillInset(r);
        _listApps = apps;
        _appsScope = AppsScope.ThisView;
        var showScope = apps && AllAppsRules.ShowOverlayScopeToggle(_views.Views.Count);
        Action<AppsScope>? onScope = apps ? scope => { _appsScope = scope; _list?.SetRows(TabRows()); } : null;
        var l = _list = new ViewOverlayList(apps ? "Apps" : "Views", apps ? TabRows() : Rows(), BoxOf(r), BoxOf(work), inset, Px(GapDip), PillContains, delta => Wheel(apps, delta), onScope, showScope);
        l.Closed += (_, _) => { if (_list == l) { _list = null; _listOpenedOverFg = IntPtr.Zero; } };
        l.Open();
    }

    bool PillContains(Native.POINT p) => Native.GetWindowRect(_hwnd, out var r) && r.Contains(p);

    void CloseList(string reason = "")
    {
        _listOpenedOverFg = IntPtr.Zero;
        _list?.Dismiss(reason);
        CloseTaskPopover();
    }

    void CloseTaskPopover()
    {
        if (_taskPopover != null && _list == null) _listOpenedOverFg = IntPtr.Zero;
        _taskPopover?.Dismiss();
        _taskPopover = null;
    }

    void RefreshTaskChip()
    {
        if (_closed) return;
        var active = _views.ActiveTask;
        var show = ActiveTaskDisplay.ShowPillChip(active);
        TaskSep.Visibility = TaskHalf.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OverviewHalf.CornerRadius = show ? new CornerRadius(0) : new CornerRadius(0, 18, 18, 0);
        if (!show)
        {
            _taskTimer.Stop();
            CloseTaskPopover();
            return;
        }
        TaskHalf.ToolTip = active!.Title;
        AutomationProperties.SetName(TaskHalf, $"Active task: {active.Title}");
        UpdateTaskChipTimer();
        _taskPopover?.Update(active);
        if (active.Mode == ActiveTaskMode.Running && !_hidden)
        {
            if (!_taskTimer.IsEnabled) _taskTimer.Start();
        }
        else
        {
            _taskTimer.Stop();
        }
    }

    void UpdateTaskChipTimer()
    {
        var active = _views.ActiveTask;
        if (_closed || _hidden || !ActiveTaskDisplay.ShowPillChip(active))
        {
            _taskTimer.Stop();
            return;
        }
        TaskChipTimer.Text = ActiveTaskDisplay.FormatRemaining(active, DateTimeOffset.UtcNow);
        if (active!.Mode != ActiveTaskMode.Running) _taskTimer.Stop();
    }

    void ToggleTaskPopover()
    {
        if (_taskPopover != null)
        {
            CloseTaskPopover();
            return;
        }
        if (_views.Quitting || _views.ActiveTask is not { } active || !ActiveTaskDisplay.ShowPillChip(active)) return;
        CloseList("toggle");
        _list = null;
        _keepListUntil = _views.ClosePillSearch() ? Environment.TickCount64 + KeepListMs : 0;
        _listOpenedOverFg = Native.GetForegroundWindow();
        _keepListUntil = Math.Max(_keepListUntil, Environment.TickCount64 + OverlayDismissRule.OpenGraceMs);
        Native.GetWindowRect(_hwnd, out var r);
        var work = Native.MonitorInfo(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
        var pop = _taskPopover = new TaskPillPopover(_views, active, BoxOf(r), BoxOf(work), PillInset(r), Px(GapDip), PillContains);
        pop.Closed += (_, _) => { if (_taskPopover == pop) { _taskPopover = null; if (_list == null) _listOpenedOverFg = IntPtr.Zero; } };
        pop.Open();
    }

    /// Another window came to the front: the list closes (a click on another app, even an elevated one the
    /// mouse hook can't see), the pill goes back above a topmost or full-screen app that just came up, and it
    /// hides or comes back for the taskbar (and for a full-screen app if that setting is on).
    void ForegroundMoved(IntPtr fg)
    {
        if (_closed) return;
        if (OverlayDismissRule.ShouldCloseOnForeground(fg, _hwnd, _list?.Hwnd ?? _taskPopover?.Hwnd ?? IntPtr.Zero, _listOpenedOverFg, Environment.TickCount64, _keepListUntil))
            CloseList("foreground");
        var ask = fg != IntPtr.Zero && !HandsOff.WindowOrUnknown(fg); // Decision 18
        var cls = ask ? ClassOf(fg) : "";
        var taskbar = ask && OverlayPlace.IsTaskbarUi(cls, () => Native.GetProcessName(fg));
        _taskbarSettle.Stop();
        // Not hidden for the taskbar yet and it's the taskbar itself: wait to see whether it stays in front.
        if (taskbar && !_taskbar && OverlayPlace.WaitsBeforeHiding(cls)) _taskbarSettle.Start();
        else _taskbar = taskbar;
        CheckFullScreen();
        if (IsVisible && fg != IntPtr.Zero && Native.GetPid(fg) != Environment.ProcessId) Raise();
    }

    /// TaskbarSettle after the taskbar came to the front: hide for it if it (or Start, search…) still is.
    void TaskbarSettled()
    {
        _taskbarSettle.Stop();
        if (_closed) return;
        var fg = Native.GetForegroundWindow();
        _taskbar = fg != IntPtr.Zero && !HandsOff.WindowOrUnknown(fg) && OverlayPlace.IsTaskbarUi(ClassOf(fg), () => Native.GetProcessName(fg));
        CheckFullScreen();
    }

    void CheckSoon()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(CheckSoon, DispatcherPriority.Background); return; }
        if (_checkPending || _closed) return;
        _checkPending = true;
        Dispatcher.BeginInvoke(() => { _checkPending = false; CheckFullScreen(); }, DispatcherPriority.Background);
    }

    /// The window full screen on the pill's monitor: the one found before while it still is (the foreground may be
    /// on another monitor by now), else the foreground window if it is. The pill stays above it, or hides while it
    /// is there with Hide view overlay in full-screen apps on.
    void CheckFullScreen()
    {
        if (_closed || _hwnd == IntPtr.Zero) return;
        var mon = Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var shell = ShellSaysFull();
        var fg = Native.GetForegroundWindow();
        var cover = FullScreenOn(_cover, mon, shell) ? _cover : FullScreenOn(fg, mon, shell) ? fg : IntPtr.Zero;
        if (cover != _cover)
        {
            Store.Log(cover == IntPtr.Zero ? "view overlay: the full-screen window left"
                : $"view overlay: [{Native.GetProcessName(cover)}] is full screen on its monitor");
            _cover = cover;
        }
        // The full-screen window's own thread is watched only when the pill hides for it: with the hide off,
        // foreground changes and the shell's notice already re-raise the pill, and games (anti-cheat) are
        // better left untouched.
        var watch = Settings.Current.HideOverlayInFullScreen ? _cover : IntPtr.Zero;
        if (watch != _watched) { _watched = watch; WatchCover(watch); }
        var hide = OverlayPlace.Hides(_cover != IntPtr.Zero, Settings.Current.HideOverlayInFullScreen, _taskbar);
        if (hide != _hidden)
        {
            _hidden = hide;
            if (hide) { _taskTimer.Stop(); CloseList("hidden"); Hide(); return; }
            Show(); // ShowActivated is off
            RefreshTaskChip();
        }
        else if (hide || _cover == IntPtr.Zero) return;
        // Shown again, or shown over a full-screen window: back on top of it (a topmost game or player may
        // have raised itself above the pill when it went full screen).
        Raise();
    }

    /// To the top of the topmost windows, without activation: z-order only, so no app loses the keyboard.
    void Raise() => Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | Native.SWP_NOACTIVATE);

    static string ClassOf(IntPtr w)
    {
        var cls = new StringBuilder(64);
        GetClassName(w, cls, cls.Capacity);
        return cls.ToString();
    }

    /// The full-screen window's own events (moved, resized, minimised, hidden, destroyed), from its thread only
    /// and only while it is full screen on the pill's monitor: the shell's "closed" notice can come when the
    /// foreground leaves that monitor, before the player leaves full screen on its own. Each one also puts the
    /// shown pill back above it.
    void WatchCover(IntPtr cover)
    {
        if (_coverHook != IntPtr.Zero) { Native.UnhookWinEvent(_coverHook); _coverHook = IntPtr.Zero; }
        if (_coverMoveHook != IntPtr.Zero) { Native.UnhookWinEvent(_coverMoveHook); _coverMoveHook = IntPtr.Zero; }
        if (cover == IntPtr.Zero) return;
        // Destroy, show and hide (0x8001-0x8003), and location change (moved, resized, minimised): not the
        // focus, selection and state events in between, which a busy app's thread raises all the time.
        const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_HIDE = 0x8003, EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        var thread = Native.GetWindowThreadProcessId(cover, out var pid);
        _coverHook = Native.SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE, IntPtr.Zero, _onCoverEvent,
            pid, thread, Native.WINEVENT_OUTOFCONTEXT);
        _coverMoveHook = Native.SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _onCoverEvent,
            pid, thread, Native.WINEVENT_OUTOFCONTEXT);
        if (_coverHook == IntPtr.Zero || _coverMoveHook == IntPtr.Zero) Store.Log("view overlay: couldn't watch the full-screen window; the next foreground change checks it again");
    }

    /// The shell's ABN_FULLSCREENAPP reached the pill's appbar: an app entered or left full screen. A system-wide
    /// notice: nothing is read of the app.
    public static event Action? ShellFullScreen;

    /// System-wide, so only a hint for a window that already covers its monitor (FullScreenOn).
    internal static bool ShellSaysFull() => SHQueryUserNotificationState(out var state) == 0
        && state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;

    /// fg (the window in front) is full screen on its own monitor, by the pill's own test (FullScreenOn: nothing is
    /// read of a Hands off or unknown window). Hotkeys gives every key up meanwhile (HotkeyGate).
    public static bool FullScreenInFront(IntPtr fg)
    {
        if (fg == IntPtr.Zero || HandsOff.WindowOrUnknown(fg)) return false; // its monitor isn't asked either (Decision 18)
        var mon = Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONULL);
        return mon != IntPtr.Zero && FullScreenOn(fg, mon, ShellSaysFull());
    }

    /// w is full screen on mon: shown, not minimised, not Focus's or the desktop, on mon and covering all of it,
    /// not maximised (a maximised window covers it too with the taskbar auto-hidden), and without a caption
    /// unless the shell says a full-screen app is running.
    static bool FullScreenOn(IntPtr w, IntPtr mon, bool shellSaysFull)
    {
        if (w == IntPtr.Zero || HandsOff.WindowOrUnknown(w) // asked nothing more, nor watched (Decision 18)
            || !Native.IsWindow(w) || !Native.IsWindowVisible(w) || Native.IsIconic(w) || Native.IsZoomed(w)
            || w == GetShellWindow() || Native.GetPid(w) == Environment.ProcessId
            || Native.MonitorFromWindow(w, Native.MONITOR_DEFAULTTONULL) != mon) return false;
        var m = Native.MonitorInfo(mon).rcMonitor;
        if (!Native.GetWindowRect(w, out var r) || r.Left > m.Left || r.Top > m.Top || r.Right < m.Right || r.Bottom < m.Bottom)
            return false;
        var style = (long)Native.GetWindowLongPtr(w, Native.GWL_STYLE);
        if ((style & WS_CAPTION) == WS_CAPTION && !shellSaysFull) return false;
        return ClassOf(w) is not ("Progman" or "WorkerW");
    }

    /// Focus is quitting or the setting went off.
    public void CloseForGood()
    {
        if (!_closed) Close();
    }
}

/// The overlay's list of views: the Alt+` switcher's rows (SwitcherItem, Theme/Menus.xaml's SwitcherRow), then
/// New view; or, from the apps half, the view's tabs (icon and title). Like the pill it never takes activation, so while it is open the keyboard stays with the app in
/// front. Esc and a click outside close it, seen by AltReleaseWatch's hooks while it is open (never at idle;
/// they don't see keys or clicks meant for an elevated window, but that window coming to the front closes
/// it too). Picking a row switches views as the switcher does: the click is input to Focus, so Windows lets
/// Focus bring the view's window to the front.
sealed class ViewOverlayList : Window
{
    readonly ListBox _list = new();
    readonly Grid _root = new() { Margin = new Thickness(8, 8, 8, 12) };
    readonly Border _card;
    readonly Box _pill, _work;
    readonly int _pillInset, _gap;
    readonly Func<Native.POINT, bool> _onPill;
    readonly Action<int>? _onWheel;
    Border? _scopeBar;
    Action<AppsScope>? _syncScope;
    AltReleaseWatch? _watch;
    IntPtr _hwnd;
    int _cardInset;
    bool _closing;
    internal IntPtr Hwnd => _hwnd;

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    /// pill: the pill window's rectangle; work: its monitor's work area; pillInset: its card's left edge from
    /// its window's (pixels).
    public ViewOverlayList(string name, List<SwitcherItem> rows, Box pill, Box work, int pillInset, int gap, Func<Native.POINT, bool> onPill, Action<int>? onWheel = null, Action<AppsScope>? onScopeChanged = null, bool showScopeBar = false)
    {
        _pill = pill;
        _work = work;
        _pillInset = pillInset;
        _gap = gap;
        _onPill = onPill;
        _onWheel = onWheel;
        Title = name;
        AutomationProperties.SetName(this, name);
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 350;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 15;
        SetResourceReference(ForegroundProperty, "Fg");
        SetResourceReference(Ui.AnimateProperty, SystemParameters.ClientAreaAnimationKey);
        var app = Application.Current;
        var row = new Style(typeof(ListBoxItem), (Style)app.FindResource("SwitcherRow"));
        row.Setters.Add(new EventSetter(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(Row_Click)));
        var hdr = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(SwitcherItem.Header)), Value = true };
        hdr.Setters.Add(new Setter(IsEnabledProperty, false));
        row.Triggers.Add(hdr);
        _list.ItemContainerStyle = row;
        _list.ItemTemplate = (DataTemplate)app.FindResource("SwitcherRowTemplate");
        _list.Focusable = false;
        _list.BorderThickness = new Thickness(0);
        _list.Background = Brushes.Transparent;
        _list.MaxHeight = 464; // 12 rows of 38 px, plus 8; FitRows lowers it on a short work area
        _list.SetResourceReference(ForegroundProperty, "Fg");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(_list, name);
        UIElement body = _list;
        if (onScopeChanged != null)
        {
            var dock = new DockPanel();
            var up = OverlayPlace.OpensUp(_pill, _work);
            (_scopeBar, _syncScope) = MakeScopeBar(onScopeChanged, up);
            _scopeBar.Visibility = showScopeBar ? Visibility.Visible : Visibility.Collapsed;
            DockPanel.SetDock(_scopeBar, up ? Dock.Bottom : Dock.Top);
            dock.Children.Add(_scopeBar);
            dock.Children.Add(_list);
            body = dock;
        }
        var shadow = new Border { CornerRadius = new CornerRadius(14), Effect = (System.Windows.Media.Effects.Effect)app.FindResource("MenuShadow") };
        shadow.SetResourceReference(Border.BackgroundProperty, "Content");
        var card = _card = new Border { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(8), SnapsToDevicePixels = true, Child = body };
        card.SetResourceReference(Border.BackgroundProperty, "Content");
        card.SetResourceReference(Border.BorderBrushProperty, "Stroke");
        _root.Children.Add(shadow);
        _root.Children.Add(card);
        _root.RenderTransform = new TranslateTransform();
        Content = _root;
        SetRows(rows);
        PreviewMouseWheel += (_, e) =>
        {
            if (_closing || _onWheel == null || e.Delta == 0 || !PillWheel.ShouldDismissListOnWheel(ScrollableHeight())) return;
            e.Handled = true;
            _onWheel(e.Delta);
        };
        Closed += (_, _) => { _closing = true; StopWatching(); };
    }

    static (Border Bar, Action<AppsScope> Sync) MakeScopeBar(Action<AppsScope> onScopeChanged, bool opensUp)
    {
        var btnStyle = (Style)Application.Current.FindResource("Btn");
        var thisBtn = new Button { Style = btnStyle, Content = "This view", Focusable = false, Height = 26, Padding = new Thickness(10, 0, 10, 0), FontSize = 12.5 };
        var allBtn = new Button { Style = btnStyle, Content = "All views", Focusable = false, Height = 26, Padding = new Thickness(10, 0, 10, 0), FontSize = 12.5, Margin = new Thickness(2, 0, 0, 0) };
        Ui.SetRadius(thisBtn, new CornerRadius(6));
        Ui.SetRadius(allBtn, new CornerRadius(6));
        AutomationProperties.SetName(thisBtn, "This view");
        AutomationProperties.SetName(allBtn, "All views");
        void StyleSeg(Button b, bool active)
        {
            b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            if (active)
            {
                b.SetResourceReference(BackgroundProperty, "MenuHover");
                b.SetResourceReference(BorderBrushProperty, "MenuHover");
                b.SetResourceReference(ForegroundProperty, "MenuHoverFg");
            }
            else
            {
                b.Background = Brushes.Transparent;
                b.SetResourceReference(BorderBrushProperty, "Subtle");
                b.SetResourceReference(ForegroundProperty, "Muted");
            }
        }
        var current = AppsScope.ThisView;
        void Sync(AppsScope scope)
        {
            current = scope;
            StyleSeg(thisBtn, scope == AppsScope.ThisView);
            StyleSeg(allBtn, scope == AppsScope.AllViews);
        }
        void Select(AppsScope scope)
        {
            if (current == scope) return;
            Sync(scope);
            onScopeChanged(scope);
        }
        Sync(AppsScope.ThisView);
        thisBtn.Click += (_, _) => Select(AppsScope.ThisView);
        allBtn.Click += (_, _) => Select(AppsScope.AllViews);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(thisBtn);
        panel.Children.Add(allBtn);
        var margin = opensUp ? new Thickness(0, 6, 0, 0) : new Thickness(0, 0, 0, 6);
        var bar = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Margin = margin, HorizontalAlignment = HorizontalAlignment.Left, SnapsToDevicePixels = true, Child = panel };
        bar.SetResourceReference(Border.BackgroundProperty, "Subtle");
        return (bar, Sync);
    }

    public void SetScopeToggle(bool visible, AppsScope scope)
    {
        if (_scopeBar == null) return;
        _syncScope?.Invoke(scope);
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_scopeBar.Visibility == vis) return;
        _scopeBar.Visibility = vis;
        if (_hwnd != IntPtr.Zero && IsVisible) FitRows();
    }

    double ScrollableHeight() => FindScrollViewer(_list)?.ScrollableHeight ?? 0;

    static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            if (FindScrollViewer(child) is { } found) return found;
        }
        return null;
    }

    public void SetRows(List<SwitcherItem> rows) => _list.ItemsSource = rows;

    /// Shown under (or over) the pill, on the pill's monitor, without activation; then the hooks go on.
    public void Open()
    {
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        ViewOverlay.NoActivate(this, _hwnd);
        // Onto the pill's monitor first (its top-left: the pill's bottom edge may be another monitor's top), so
        // it has that monitor's DPI when it is measured.
        const uint SWP_NOSIZE = 0x1;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _pill.Left, _pill.Top, 0, 0, SWP_NOSIZE | Native.SWP_NOACTIVATE);
        _root.Opacity = 0;
        Show();
        FitRows();
        UpdateLayout();
        Native.GetWindowRect(_hwnd, out var r);
        // The card's left edge from this window's, measured on screen like the pill's: the same rounding at any DPI.
        _cardInset = (int)Math.Round(_card.PointToScreen(new Point(0, 0)).X) - r.Left;
        var (x, y) = OverlayPlace.ListAt(_pill, r.Width, r.Height, _work, _gap, _pillInset, _cardInset);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | Native.SWP_NOACTIVATE);
        HwndSource.FromHwnd(_hwnd)?.AddHook(AnchorHook);
        Appear(up: OverlayPlace.OpensUp(_pill, _work)); // the slide comes from the pill, as the chevron points
        _watch = new AltReleaseWatch(_ => { }, () => Dismiss("escape"), ButtonDown);
    }

    /// Re-anchors the popup in the same SetWindowPos whenever SizeToContent resizes it (e.g. toggling This view | All views).
    IntPtr AnchorHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_WINDOWPOSCHANGING = 0x46;
        if (msg != WM_WINDOWPOSCHANGING || lParam == IntPtr.Zero) return IntPtr.Zero;
        var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        if ((pos.flags & Native.SWP_NOSIZE) != 0) return IntPtr.Zero;
        (pos.x, pos.y) = OverlayPlace.ListAt(_pill, pos.cx, pos.cy, _work, _gap, _pillInset, _cardInset);
        pos.flags &= ~Native.SWP_NOMOVE;
        Marshal.StructureToPtr(pos, lParam, false);
        return IntPtr.Zero;
    }

    /// At most 12 rows, and never more than fit on the side it opens (in this monitor's DIPs, with the room
    /// round the card), so on a short work area it scrolls instead of being clamped over the pill.
    void FitRows()
    {
        var room = OverlayPlace.ListRoom(_pill, _work, _gap) * 96.0 / Native.GetDpiForWindow(_hwnd); // as ViewOverlay.Px
        var around = _root.Margin.Top + _root.Margin.Bottom + _card.BorderThickness.Top + _card.BorderThickness.Bottom
            + _card.Padding.Top + _card.Padding.Bottom + (_scopeBar?.Visibility == Visibility.Visible ? 38 : 0);
        _list.MaxHeight = Math.Max(46, Math.Min(464, Math.Floor(room - around))); // one 38 px row and the list's 8 at the least
    }

    /// The menus' 160 ms opacity + 8 px slide, ease-out, away from the pill; none while animations are off.
    void Appear(bool up)
    {
        _root.Opacity = 1;
        if (!Ui.GetAnimate(this)) return;
        var time = new Duration(TimeSpan.FromMilliseconds(160));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
        _root.RenderTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(up ? 8 : -8, 0, time) { EasingFunction = ease });
    }

    /// A press anywhere but the list (the pill handles its own: a click there closes the list).
    void ButtonDown(Native.POINT p)
    {
        if (_closing || _onPill(p) || Native.GetWindowRect(_hwnd, out var r) && r.Contains(p)) return;
        Dismiss("outside click");
    }

    void Row_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as ListBoxItem)?.DataContext is not SwitcherItem { Header: false } item || _closing) return;
        e.Handled = true;
        StopWatching(); // before the switch: a slow one mustn't stall the hooks
        try { item.Run(); }
        catch (Exception ex) { Store.Log($"view overlay: {item.Label} failed: {ex}"); }
        Dismiss("row click");
    }

    void StopWatching()
    {
        _watch?.Dispose();
        _watch = null;
    }

    /// Esc, a click outside or on the pill, a pick, another window in front. Posted: WPF may be mid-event.
    public void Dismiss(string reason = "")
    {
        StopWatching();
        if (_closing) return;
        _closing = true;
        if (reason.Length > 0) Store.Log($"view overlay list: dismissed ({reason})");
        Dispatcher.BeginInvoke(Close, DispatcherPriority.Input);
    }
}

/// The pill's search section: a Border that UI Automation sees as a button (a Border has no automation peer of its
/// own), so Narrator can name it and invoke it like a click.
public sealed class SearchSection : Border
{
    /// Invoked through UI Automation (a click is the pill's own Down/Up).
    public event Action? Invoked;

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(SearchSection owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner),
        System.Windows.Automation.Provider.IInvokeProvider
    {
        protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() =>
            System.Windows.Automation.Peers.AutomationControlType.Button;
        protected override string GetClassNameCore() => nameof(SearchSection);
        public override object? GetPattern(System.Windows.Automation.Peers.PatternInterface pattern) =>
            pattern == System.Windows.Automation.Peers.PatternInterface.Invoke ? this : base.GetPattern(pattern);
        // Posted, as a WPF button's peer does: the caller isn't held while the switcher opens.
        public void Invoke()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            owner.Dispatcher.BeginInvoke(() => owner.Invoked?.Invoke());
        }
    }
}
