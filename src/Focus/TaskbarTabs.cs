using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FocusApp;

/// Manages Windows taskbar multi-view thumbnail previews (ITaskbarList3 tabbed thumbnails) for Focus's
/// shared main window. When 2 or more docked views exist, the main window is visible, and Explorer has
/// delivered TaskbarButtonCreated, each docked view gets a lightweight off-screen HwndSource proxy registered
/// as a taskbar tab on the main window. With 0 or 1 docked view, all proxies are unregistered so the main
/// window uses its single native preview.
sealed class TaskbarTabs : ITaskbarTabsBackend, IDisposable
{
    /// Exact Windows SDK ShObjIdl_core.h vtable order: ITaskbarList (5) + ITaskbarList2 (1) + ITaskbarList3 (12) = 18 methods.
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ITaskbarList3
    {
        // ITaskbarList
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);
        // ITaskbarList2
        [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        // ITaskbarList3
        [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(IntPtr hwnd, int flags);
        [PreserveSig] int RegisterTab(IntPtr hwndTab, IntPtr hwndMdi);
        [PreserveSig] int UnregisterTab(IntPtr hwndTab);
        [PreserveSig] int SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
        [PreserveSig] int SetTabActive(IntPtr hwndTab, IntPtr hwndMdi, uint reserved);
        [PreserveSig] int ThumbBarAddButtons(IntPtr hwnd, uint count, IntPtr buttons);
        [PreserveSig] int ThumbBarUpdateButtons(IntPtr hwnd, uint count, IntPtr buttons);
        [PreserveSig] int ThumbBarSetImageList(IntPtr hwnd, IntPtr imageList);
        [PreserveSig] int SetOverlayIcon(IntPtr hwnd, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
        [PreserveSig] int SetThumbnailTooltip(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string? tip);
        [PreserveSig] int SetThumbnailClip(IntPtr hwnd, IntPtr clip);
    }

    static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");

    const int WS_OVERLAPPED = 0x00000000;
    const int WS_CAPTION = 0x00C00000;
    const int WS_SYSMENU = 0x00080000;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int SW_SHOWNOACTIVATE = 4;

    const uint WM_GETICON = 0x007F;
    const uint WM_SETICON = 0x0080;
    const int ICON_SMALL = 0, ICON_BIG = 1, ICON_SMALL2 = 2;
    const int GCLP_HICON = -14, GCLP_HICONSM = -34;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool SetWindowText(IntPtr hwnd, string text);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);

    sealed class TabProxy
    {
        public required Workspace Workspace { get; init; }
        public required HwndSource Source { get; init; }
        public required HwndSourceHook Hook { get; init; }
        public IntPtr Hwnd => Source.Handle;
    }

    readonly ViewWindow _owner;
    readonly ViewManager _views;
    readonly IntPtr _mainHwnd;
    readonly TaskbarTabsCoordinator _coordinator;
    readonly Dictionary<Guid, TabProxy> _proxyObjects = [];
    readonly Dictionary<Workspace, NotifyCollectionChangedEventHandler> _watchedTabs = [];
    ITaskbarList3? _taskbar;
    DispatcherTimer? _retryTimer;
    Workspace? _pendingOpen;
    bool _pendingClose;
    bool _disposed;

    public bool HasTabs => _coordinator.HasTabs;

    public bool OwnsProxy(IntPtr hwnd) => !_disposed && _coordinator.OwnsProxy(hwnd);

    public TaskbarTabs(ViewWindow owner, ViewManager views, IntPtr mainHwnd)
    {
        _owner = owner;
        _views = views;
        _mainHwnd = mainHwnd;
        _coordinator = new TaskbarTabsCoordinator(this, owner.View?.Id);

        WatchViews();
        _views.Views.CollectionChanged += OnViewsChanged;
        Theme.Changed += OnThemeChanged;
        _owner.IsVisibleChanged += OnOwnerVisibleChanged;
        _owner.TaskbarCreated += OnTaskbarCreated;
        _owner.TaskbarButtonCreated += OnTaskbarButtonCreated;
        _owner.Closed += OnOwnerClosed;

        Sync();
    }

    /// Updates which docked view tab is highlighted as active on the taskbar.
    public void SetActive(Workspace? ws)
    {
        if (_disposed) return;
        _coordinator.SetActive(ws?.Id);
    }

    /// Invalidates the active view's taskbar tab preview when tabbed mode is active.
    public void InvalidateActive()
    {
        if (_disposed || _coordinator.ActiveViewId is not { } id) return;
        if (_coordinator.TryGetProxy(id, out var hwnd))
            IconicBitmaps.Invalidate(hwnd);
    }

    /// Invalidates a specific view's taskbar tab preview if registered.
    public void InvalidateView(Workspace ws)
    {
        if (_disposed) return;
        if (_coordinator.TryGetProxy(ws.Id, out var hwnd))
            IconicBitmaps.Invalidate(hwnd);
    }

    /// Invalidates every registered taskbar tab preview.
    public void InvalidateAll()
    {
        if (_disposed) return;
        foreach (var hwnd in _coordinator.ProxyHandles)
            IconicBitmaps.Invalidate(hwnd);
    }

    IReadOnlyList<Guid> DesiredIds() =>
        TaskbarTabsRule.DockedViews(_views.Views).Select(w => w.Id).ToList();

    void Sync()
    {
        if (_disposed || _mainHwnd == IntPtr.Zero) return;
        _coordinator.Sync(DesiredIds(), _owner.IsVisible, _owner.IsTaskbarButtonReady);
    }

    void OnOwnerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_disposed) return;
        Sync();
    }

    void OnThemeChanged()
    {
        if (_disposed) return;
        InvalidateAll();
    }

    void OnViewsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        WatchViews();
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _owner.ForgetAllViewPreviews();
        }
        else if (e.OldItems != null)
        {
            foreach (var ws in e.OldItems.OfType<Workspace>())
                if (!_views.Views.Contains(ws))
                    _owner.ForgetViewPreview(ws.Id);
        }
        _coordinator.OnDockedViewsChanged(DesiredIds(), _owner.IsVisible, _owner.IsTaskbarButtonReady);
    }

    void WatchViews()
    {
        var current = new HashSet<Workspace>(_views.Views);
        foreach (var (gone, tabsHandler) in _watchedTabs.Where(kv => !current.Contains(kv.Key)).ToList())
        {
            gone.PropertyChanged -= OnViewPropertyChanged;
            gone.Tabs.CollectionChanged -= tabsHandler;
            _watchedTabs.Remove(gone);
        }
        foreach (var ws in current)
        {
            if (_watchedTabs.ContainsKey(ws)) continue;
            ws.PropertyChanged += OnViewPropertyChanged;
            NotifyCollectionChangedEventHandler tabsHandler = (_, _) => OnViewTabsChanged(ws);
            ws.Tabs.CollectionChanged += tabsHandler;
            _watchedTabs[ws] = tabsHandler;
        }
    }

    void OnViewTabsChanged(Workspace ws)
    {
        if (_disposed) return;
        _owner.ForgetViewPreview(ws.Id);
        InvalidateView(ws);
    }

    void OnViewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || sender is not Workspace ws) return;
        if (e.PropertyName == nameof(Workspace.PoppedOut))
        {
            _coordinator.OnDockedViewsChanged(DesiredIds(), _owner.IsVisible, _owner.IsTaskbarButtonReady);
            return;
        }
        if (!_coordinator.TryGetProxy(ws.Id, out var proxyHwnd)) return;
        if (e.PropertyName is nameof(Workspace.Name) or nameof(Workspace.Parked))
        {
            SetWindowText(proxyHwnd, TaskbarTabsRule.TabTitle(ws));
            if (e.PropertyName == nameof(Workspace.Parked)) _owner.ForgetViewPreview(ws.Id);
            IconicBitmaps.Invalidate(proxyHwnd);
        }
        else if (e.PropertyName is nameof(Workspace.Colour) or nameof(Workspace.TabCount))
        {
            IconicBitmaps.Invalidate(proxyHwnd);
        }
    }

    /// Explorer restarted (TaskbarCreated): drop the stale COM interface and local proxies without calling COM,
    /// then wait for Explorer to send TaskbarButtonCreated before re-registering tabs.
    void OnTaskbarCreated()
    {
        if (_disposed) return;
        _coordinator.OnTaskbarCreated();
    }

    /// Explorer created the main window's taskbar button (TaskbarButtonCreated): register all docked views
    /// in order and mark the active tab.
    void OnTaskbarButtonCreated()
    {
        if (_disposed || _mainHwnd == IntPtr.Zero) return;
        _coordinator.OnTaskbarButtonCreated(DesiredIds(), _owner.IsVisible, _owner.IsTaskbarButtonReady);
        if (_coordinator.HasTabs)
            Store.Log($"taskbar tabs TaskbarButtonCreated: registered {_coordinator.Proxies.Count} view preview(s)");
    }

    void OnRetryTimerTick(object? sender, EventArgs e)
    {
        _retryTimer?.Stop();
        if (_disposed || _mainHwnd == IntPtr.Zero) return;
        _coordinator.OnRetryTick(DesiredIds(), _owner.IsVisible, _owner.IsTaskbarButtonReady);
    }

    IntPtr ProxyWndProc(Workspace ws, IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            if (_disposed) return IntPtr.Zero;
            if (msg == IconicBitmaps.WM_DWMSENDICONICTHUMBNAIL)
            {
                var l = lParam.ToInt64();
                var maxW = (int)((l >> 16) & 0xFFFF);
                var maxH = (int)(l & 0xFFFF);
                handled = true;
                _owner.SendViewThumbnail(ws, hwnd, maxW, maxH, () => _coordinator.IsProxyAlive(ws.Id, hwnd));
                return IntPtr.Zero;
            }
            if (msg == IconicBitmaps.WM_DWMSENDICONICLIVEPREVIEWBITMAP)
            {
                handled = true;
                _owner.SendViewLivePreview(ws, hwnd, () => _coordinator.IsProxyAlive(ws.Id, hwnd));
                return IntPtr.Zero;
            }
            if (TaskbarTabsRule.ShouldActivateOnMessage(msg, wParam))
            {
                handled = true;
                Native.AllowSetForegroundWindow(Environment.ProcessId);
                if (_pendingOpen != ws)
                {
                    _pendingOpen = ws;
                    _owner.Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                    {
                        if (_pendingOpen == ws) _pendingOpen = null;
                        if (!_disposed && _views.Views.Contains(ws))
                            _views.Open(ws, "taskbar tab");
                    });
                }
                return IntPtr.Zero;
            }
            if (TaskbarTabsRule.ShouldMinimizeMainOnProxyClose(msg))
            {
                // Never delete a view from a taskbar proxy WM_CLOSE (card ✕ or taskbar "Close all windows"):
                // minimize the main window instead so views and web tabs are never destroyed.
                handled = true;
                if (!_pendingClose)
                {
                    _pendingClose = true;
                    _owner.Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                    {
                        _pendingClose = false;
                        if (!_disposed && _owner.IsVisible)
                        {
                            Store.Log("taskbar tab WM_CLOSE -> minimize main window");
                            _views.CloseView(_owner);
                        }
                    });
                }
                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            WndProcFailures.Log("taskbar tab", msg, ex);
            handled = false;
        }
        return IntPtr.Zero;
    }

    // ───────────── ITaskbarTabsBackend ─────────────

    bool ITaskbarTabsBackend.EnsureTaskbarList()
    {
        if (_taskbar != null) return true;
        try
        {
            var list = (ITaskbarList3)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidTaskbarList, throwOnError: true)!)!;
            var hr = list.HrInit();
            if (hr < 0)
            {
                Marshal.ReleaseComObject(list);
                Store.Log($"taskbar tabs HrInit failed: 0x{hr:X8}");
                return false;
            }
            _taskbar = list;
            return true;
        }
        catch (Exception ex)
        {
            Store.Log($"taskbar tabs COM init failed: {ex.Message}");
            return false;
        }
    }

    void ITaskbarTabsBackend.ReleaseTaskbarList()
    {
        if (_taskbar == null) return;
        try { Marshal.ReleaseComObject(_taskbar); } catch { }
        _taskbar = null;
    }

    IntPtr ITaskbarTabsBackend.CreateProxy(Guid viewId)
    {
        var ws = _views.Views.FirstOrDefault(v => v.Id == viewId);
        if (ws == null) return IntPtr.Zero;
        HwndSource? source = null;
        HwndSourceHook? hook = null;
        try
        {
            var title = TaskbarTabsRule.TabTitle(ws);
            // Off-screen 1x1 WS_EX_TOOLWINDOW proxy (excluded from Alt+Tab and top-level taskbar buttons),
            // shown via SW_SHOWNOACTIVATE (WS_VISIBLE, without WS_EX_NOACTIVATE) so Windows DWM delivers
            // iconic thumbnails/Peek and Explorer's thumbnail click can activate it to fire WM_ACTIVATE.
            var parameters = new HwndSourceParameters(title)
            {
                WindowStyle = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
                ExtendedWindowStyle = WS_EX_TOOLWINDOW,
                PositionX = -32000,
                PositionY = -32000,
                Width = 1,
                Height = 1,
                UsesPerPixelOpacity = false,
                AcquireHwndFocusInMenuMode = false,
            };
            source = new HwndSource(parameters);
            hook = (IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                ProxyWndProc(ws, hwnd, msg, wParam, lParam, ref handled);
            var proxy = new TabProxy
            {
                Workspace = ws,
                Source = source,
                Hook = hook,
            };
            source.AddHook(hook);
            IconicBitmaps.Enable(proxy.Hwnd);
            SetWindowText(proxy.Hwnd, title);
            CopyMainIcon(proxy.Hwnd);
            Native.ShowWindow(proxy.Hwnd, SW_SHOWNOACTIVATE);
            _proxyObjects[viewId] = proxy;
            return proxy.Hwnd;
        }
        catch (Exception ex)
        {
            if (source != null)
            {
                if (hook != null) try { source.RemoveHook(hook); } catch { }
                try { source.Dispose(); } catch { }
            }
            Store.Log($"taskbar tab proxy creation failed for \"{ws.Name}\": {ex.Message}");
            return IntPtr.Zero;
        }
    }

    void ITaskbarTabsBackend.DisposeProxy(Guid viewId, IntPtr hwnd)
    {
        if (!_proxyObjects.Remove(viewId, out var proxy)) return;
        try { proxy.Source.RemoveHook(proxy.Hook); } catch { }
        try { proxy.Source.Dispose(); } catch { }
    }

    int ITaskbarTabsBackend.RegisterTab(IntPtr proxyHwnd)
    {
        if (_taskbar == null) return unchecked((int)0x80004005);
        try
        {
            var hr = _taskbar.RegisterTab(proxyHwnd, _mainHwnd);
            if (hr != 0) Store.Log($"taskbar tabs RegisterTab failed: 0x{hr:X8}");
            return hr;
        }
        catch (Exception ex)
        {
            Store.Log($"taskbar tabs RegisterTab threw: {ex.Message}");
            ((ITaskbarTabsBackend)this).ReleaseTaskbarList();
            return unchecked((int)0x80004005);
        }
    }

    int ITaskbarTabsBackend.UnregisterTab(IntPtr proxyHwnd)
    {
        if (_taskbar == null) return 0;
        try
        {
            return _taskbar.UnregisterTab(proxyHwnd);
        }
        catch (Exception ex)
        {
            Store.Log($"taskbar tabs UnregisterTab threw: {ex.Message}");
            ((ITaskbarTabsBackend)this).ReleaseTaskbarList();
            return unchecked((int)0x80004005);
        }
    }

    int ITaskbarTabsBackend.SetTabOrder(IntPtr proxyHwnd, IntPtr insertBefore)
    {
        if (_taskbar == null) return unchecked((int)0x80004005);
        try
        {
            var hr = _taskbar.SetTabOrder(proxyHwnd, insertBefore);
            if (hr != 0) Store.Log($"taskbar tabs SetTabOrder failed: 0x{hr:X8}");
            return hr;
        }
        catch (Exception ex)
        {
            Store.Log($"taskbar tabs SetTabOrder threw: {ex.Message}");
            ((ITaskbarTabsBackend)this).ReleaseTaskbarList();
            return unchecked((int)0x80004005);
        }
    }

    int ITaskbarTabsBackend.SetTabActive(IntPtr activeProxyHwnd)
    {
        if (_taskbar == null) return unchecked((int)0x80004005);
        try
        {
            var hr = _taskbar.SetTabActive(activeProxyHwnd, _mainHwnd, 0);
            if (hr < 0) Store.Log($"taskbar tabs SetTabActive failed: 0x{hr:X8}");
            return hr;
        }
        catch (Exception ex)
        {
            Store.Log($"taskbar tabs SetTabActive threw: {ex.Message}");
            ((ITaskbarTabsBackend)this).ReleaseTaskbarList();
            return unchecked((int)0x80004005);
        }
    }

    void ITaskbarTabsBackend.ScheduleRetry(int delayMs)
    {
        if (_disposed) return;
        if (_retryTimer == null)
        {
            _retryTimer = new DispatcherTimer(DispatcherPriority.Background, _owner.Dispatcher);
            _retryTimer.Tick += OnRetryTimerTick;
        }
        _retryTimer.Stop();
        _retryTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _retryTimer.Start();
    }

    void ITaskbarTabsBackend.CancelRetry() => _retryTimer?.Stop();

    void ITaskbarTabsBackend.InvalidateOwnerPreviews() => _owner.InvalidatePreviews();

    void ITaskbarTabsBackend.InvalidateProxy(IntPtr proxyHwnd) => IconicBitmaps.Invalidate(proxyHwnd);

    void ITaskbarTabsBackend.Log(string message) => Store.Log(message);

    void CopyMainIcon(IntPtr proxyHwnd)
    {
        var small = QueryIcon(_mainHwnd, ICON_SMALL) is var s && s != IntPtr.Zero ? s
            : QueryIcon(_mainHwnd, ICON_SMALL2) is var s2 && s2 != IntPtr.Zero ? s2
            : GetClassLongPtr(_mainHwnd, GCLP_HICONSM);
        var big = QueryIcon(_mainHwnd, ICON_BIG) is var b && b != IntPtr.Zero ? b
            : GetClassLongPtr(_mainHwnd, GCLP_HICON);
        if (small == IntPtr.Zero) small = big;
        if (big == IntPtr.Zero) big = small;
        if (small != IntPtr.Zero) Native.SendMessageTimeout(proxyHwnd, WM_SETICON, new IntPtr(ICON_SMALL), small, Native.SMTO_ABORTIFHUNG, 50, out _);
        if (big != IntPtr.Zero) Native.SendMessageTimeout(proxyHwnd, WM_SETICON, new IntPtr(ICON_BIG), big, Native.SMTO_ABORTIFHUNG, 50, out _);
    }

    static IntPtr QueryIcon(IntPtr hwnd, int kind) =>
        Native.SendMessageTimeout(hwnd, WM_GETICON, new IntPtr(kind), IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 50, out var icon) != IntPtr.Zero
            ? icon
            : IntPtr.Zero;

    void OnOwnerClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_retryTimer != null)
        {
            _retryTimer.Stop();
            _retryTimer.Tick -= OnRetryTimerTick;
            _retryTimer = null;
        }
        _views.Views.CollectionChanged -= OnViewsChanged;
        foreach (var (ws, tabsHandler) in _watchedTabs)
        {
            ws.PropertyChanged -= OnViewPropertyChanged;
            ws.Tabs.CollectionChanged -= tabsHandler;
        }
        _watchedTabs.Clear();
        Theme.Changed -= OnThemeChanged;
        _owner.IsVisibleChanged -= OnOwnerVisibleChanged;
        _owner.TaskbarCreated -= OnTaskbarCreated;
        _owner.TaskbarButtonCreated -= OnTaskbarButtonCreated;
        _owner.Closed -= OnOwnerClosed;
        _coordinator.Dispose();
    }
}
