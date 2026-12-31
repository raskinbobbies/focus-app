using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FocusApp;

/// Focus's own title bar (docs/UI_PLAN.md item 13, PLAN.md Decision 14): Windows' caption is removed and the
/// top row (pill, tabs, buttons) takes its place, with minimise, maximise and close at its right end.
///
/// Done by hand instead of WPF's WindowChrome, so the left, right and bottom edges keep Windows' own
/// frame: its invisible resize borders still lie outside the visible edge, where attached app windows
/// never reach (KeepOffResizeBorder clips them to the client area). Only the caption goes:
/// WM_NCCALCSIZE gives the client area the top of the window, and WM_NCHITTEST answers for it: a thin
/// top resize edge, HTMAXBUTTON over maximise (so Windows 11 shows Snap layouts on hover), HTCAPTION on
/// the row's empty space (drag, double-click maximises, right-click and Alt+Space show the system menu),
/// and the client everywhere else. The window keeps WS_CAPTION, so Snap, Aero Shake and the taskbar
/// treat it as a normal window.
public partial class ViewWindow
{
    const int WM_MOUSEACTIVATE = 0x0021, WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084, WM_NCACTIVATE = 0x0086, WM_NCMOUSEMOVE = 0x00A0,
        WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2, WM_NCLBUTTONDBLCLK = 0x00A3, WM_NCRBUTTONUP = 0x00A5, WM_NCXBUTTONDOWN = 0x00AB, WM_NCXBUTTONDBLCLK = 0x00AD,
        WM_NCMOUSELEAVE = 0x02A2, WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONDBLCLK = 0x0203, WM_XBUTTONDOWN = 0x020B, WM_XBUTTONDBLCLK = 0x020D,
        WM_DPICHANGED = 0x02E0, WM_DISPLAYCHANGE = 0x007E;
    const int XBUTTON1 = 1, XBUTTON2 = 2;
    bool _suppressVisitOnActivate, _wasForegroundBeforeClick, _mouseActivatePending;
    const int HTCLIENT = 1, HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14,
        HTMAXBUTTON = 9;
    const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92, HTNOWHERE = 0;

    bool _maxHot; // the pointer is over maximise (non-client, so WPF's IsMouseOver doesn't see it)

    // Maximise's tooltip, opened by hand: WPF never sees the pointer over HTMAXBUTTON. Windows 11 shows
    // Snap layouts there too, as it does for its own button, which also keeps its tooltip.
    readonly ToolTip _maxTip = new() { Placement = PlacementMode.Bottom };
    System.Windows.Threading.DispatcherTimer? _maxTipTimer;

    /// Called from OnSourceInitialized after the hook is in: extends the DWM frame 1 px at the top (removing
    /// Windows 11's 1 px non-client seam while keeping Left/Right/Bottom = 0 for native resize borders) and
    /// makes Windows ask WM_NCCALCSIZE again.
    void RemoveCaption()
    {
        var margins = new MARGINS { Left = 0, Right = 0, Top = 1, Bottom = 0 };
        DwmExtendFrameIntoClientArea(_hwnd, ref margins);
        Native.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        MaxButton.ToolTip = _maxTip; // for keyboard focus; the pointer opens it in SetMaxHot
        _maxTip.PlacementTarget = MaxButton;
        StateChanged += (_, _) => ShowMaxGlyph();
        ShowMaxGlyph();
    }

    void ShowMaxGlyph()
    {
        var max = WindowState == WindowState.Maximized;
        MaxButton.Content = max ? "\uE923" : "\uE922";
        System.Windows.Automation.AutomationProperties.SetName(MaxButton, max ? "Restore" : "Maximise");
        _maxTip.Content = max ? "Restore" : "Maximise";
    }

    /// The caption's messages; true when handled (result in <paramref name="result"/>).
    bool CaptionMessage(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        switch (msg)
        {
            case WM_NCCALCSIZE when wParam != IntPtr.Zero:
                CalcSize(lParam);
                return true;
            case WM_NCHITTEST:
                result = (IntPtr)HitTest(lParam);
                return true;
            // lParam = -1 updates activation state without repainting the legacy non-client caption border/line
            // across TopRow (when minimized, let DefWindowProc run normally).
            case WM_NCACTIVATE when !Native.IsIconic(_hwnd):
                result = DefWindowProc(_hwnd, WM_NCACTIVATE, wParam, new IntPtr(-1));
                return true;
            case WM_NCMOUSEMOVE:
                SetMaxHot(wParam.ToInt64() == HTMAXBUTTON);
                return false;
            case WM_NCMOUSELEAVE:
            case WM_MOUSEMOVE:
                SetMaxHot(false);
                return false;
            // Over maximise, Windows would track and draw its own old-style button: take the press and
            // click on release, like a WPF button.
            case WM_NCLBUTTONDOWN or WM_NCLBUTTONDBLCLK:
                _mouseActivatePending = false;
                if (wParam.ToInt64() != HTMAXBUTTON) return false;
                MaxButton.Tag = "Pressed";
                ShowMaxTip(false);
                return true;
            case WM_NCLBUTTONUP when wParam.ToInt64() == HTMAXBUTTON:
                var pressed = Equals(MaxButton.Tag, "Pressed");
                MaxButton.Tag = _maxHot ? "Hot" : null;
                if (pressed) ToggleMaximize();
                return true;
            case WM_NCRBUTTONUP when wParam.ToInt64() == HTCAPTION:
                int rx = (short)(lParam.ToInt64() & 0xFFFF), ry = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (Contains(ViewStripRow, rx, ry)) { ShowViewStripBackgroundMenu(); return true; }
                return false;
            case WM_MOUSEACTIVATE:
                _wasForegroundBeforeClick = OwnsForeground() == true;
                var mouseMsg = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                var hasPos = Native.GetCursorPos(out var mp);
                var onPins = hasPos && Contains(GlobalPinsStrip, mp.X, mp.Y);
                _mouseActivatePending = onPins && mouseMsg is WM_LBUTTONDOWN or WM_LBUTTONDBLCLK;
                _suppressVisitOnActivate = !IsActive && (mouseMsg is WM_XBUTTONDOWN or WM_XBUTTONDBLCLK or WM_NCXBUTTONDOWN or WM_NCXBUTTONDBLCLK
                    || (hasPos && (Contains(BackButton, mp.X, mp.Y) || Contains(SearchButton, mp.X, mp.Y) || onPins
                        || _stripPills.Any(p => p.View != _ws && Contains(p.Pill, mp.X, mp.Y)))));
                return false;
            // Mouse side buttons over TopRow's empty caption space (never over hosted apps or WebView2).
            case WM_NCXBUTTONDOWN or WM_NCXBUTTONDBLCLK when (wParam.ToInt64() & 0xFFFF) == HTCAPTION:
                var xbtn = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                if (xbtn == XBUTTON1) { _views.GoBack(); result = (IntPtr)1; return true; }
                if (xbtn == XBUTTON2) { _views.GoForward(); result = (IntPtr)1; return true; }
                return false;
            case WM_DPICHANGED:
                SetMaxHot(false);
                RelayoutAfterDisplayChange();
                return false;
            case WM_DISPLAYCHANGE:
                RelayoutAfterDisplayChange();
                return false;
        }
        return false;
    }

    /// A display, resolution or scale change (sweep-windows #3): the view's size in DIPs may stay the same, so no
    /// SizeChanged lays its windows out again, while each held app rescales itself on its own WM_DPICHANGED, often
    /// after Focus's layout. Laid out once more HungRule.DisplayDelayMs after the last message of the burst (Debounce);
    /// every view window gets WM_DISPLAYCHANGE, popped-out views included, and a minimised or hidden one does nothing.
    /// PlaceCropped measures the title bar again for a window whose DPI changed.
    void RelayoutAfterDisplayChange()
    {
        var id = _displayChange.Poke();
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(HungRule.DisplayDelayMs);
            if (!_displayChange.Fire(id) || !IsLoaded) return;
            Store.Log("display changed: laid out again");
            PositionActiveWindow();
        });
    }
    readonly Debounce _displayChange = new();

    /// Windows' frame on the left, right and bottom; the client area reaches the window's top. Maximised,
    /// the window overhangs the monitor by its frame, so the client area is the work area instead (no
    /// row cut off at the top), one pixel short on an auto-hide taskbar's side so it can still come up.
    void CalcSize(IntPtr lParam)
    {
        var proposed = Marshal.PtrToStructure<Native.RECT>(lParam);
        DefWindowProc(_hwnd, WM_NCCALCSIZE, (IntPtr)1, lParam);
        var r = Marshal.PtrToStructure<Native.RECT>(lParam);
        if (Native.IsZoomed(_hwnd))
        {
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(Native.MonitorFromRect(ref proposed, 2 /* nearest */), ref info))
            {
                r = info.rcWork;
                if (info.rcWork.Equals(info.rcMonitor)) LeaveAutoHideTaskbarEdge(info.rcMonitor, ref r);
            }
        }
        else r.Top = proposed.Top;
        Marshal.StructureToPtr(r, lParam, false);
    }

    static void LeaveAutoHideTaskbarEdge(Native.RECT monitor, ref Native.RECT r)
    {
        var data = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
        if (((int)SHAppBarMessage(ABM_GETSTATE, ref data) & ABS_AUTOHIDE) == 0) return;
        for (uint edge = 0; edge < 4; edge++) // left, top, right, bottom
        {
            data = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), uEdge = edge, rc = monitor };
            if (SHAppBarMessage(ABM_GETAUTOHIDEBAREX, ref data) == IntPtr.Zero) continue;
            switch (edge)
            {
                case 0: r.Left++; break;
                case 1: r.Top++; break;
                case 2: r.Right--; break;
                default: r.Bottom--; break;
            }
            return;
        }
    }

    int HitTest(IntPtr lParam)
    {
        var hit = (int)DefWindowProc(_hwnd, WM_NCHITTEST, IntPtr.Zero, lParam);
        int x = (short)(lParam.ToInt64() & 0xFFFF), y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        // Maximised, the only non-client pixels on screen are the one left for an auto-hide taskbar:
        // nothing there. Windows would answer with its old caption's codes (system menu, ✕, …).
        if (Native.IsZoomed(_hwnd)) return hit == HTCLIENT ? ClientHit(x, y) : HTNOWHERE;
        Native.GetWindowRect(_hwnd, out var wr);
        // The top resize edge lies inside the client area now; Windows' frame still handles the others.
        // Its corners reach a side frame's width in from each side, as far as Windows' frame reaches out.
        var dpi = Native.GetDpiForWindow(_hwnd);
        var top = y < wr.Top + GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi);
        var corner = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        var o = new Native.POINT();
        Native.ClientToScreen(_hwnd, ref o);
        Native.GetClientRect(_hwnd, out var cr);
        if (top && (hit == HTLEFT || x < o.X + corner)) return HTTOPLEFT;
        if (top && (hit == HTRIGHT || x >= o.X + cr.Width - corner)) return HTTOPRIGHT;
        if (hit != HTCLIENT) return hit;
        if (top) return HTTOP;
        return ClientHit(x, y);
    }

    /// In the client area: maximise, the top row's empty space, or the client.
    int ClientHit(int x, int y)
    {
        if (Contains(MaxButton, x, y)) return HTMAXBUTTON;
        return IsCaption(x, y) ? HTCAPTION : HTCLIENT;
    }

    static bool Contains(FrameworkElement e, int x, int y)
    {
        if (!e.IsVisible || PresentationSource.FromVisual(e) == null) return false;
        var p = e.PointFromScreen(new Point(x, y));
        return p.X >= 0 && p.Y >= 0 && p.X < e.ActualWidth && p.Y < e.ActualHeight;
    }

    /// Empty space in the view strip or top row: nothing under the pointer that takes clicks or tooltips (view
    /// pills, the pill, the active task timer badge, a tab, a button, the rename box).
    bool IsCaption(int x, int y)
    {
        if (Contains(ViewStripRow, x, y))
        {
            var stripHit = ViewStripRow.InputHitTest(ViewStripRow.PointFromScreen(new Point(x, y))) as DependencyObject;
            for (var d = stripHit; d != null && d != ViewStripRow; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d is ButtonBase or TextBoxBase or ListBoxItem or Thumb or ScrollBar) return false;
            return true;
        }
        if (!Contains(TopRow, x, y)) return false;
        // InputHitTest skips disabled controls; keep BackButton/SearchButton HTCLIENT so disabled tooltips & menus work.
        if (Contains(BackButton, x, y) || Contains(SearchButton, x, y)) return false;
        if (Contains(GlobalPinsStrip, x, y)) return false;
        var hit = TopRow.InputHitTest(TopRow.PointFromScreen(new Point(x, y))) as DependencyObject;
        for (var d = hit; d != null && d != TopRow; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ButtonBase or TextBoxBase or ListBoxItem or Thumb or ScrollBar || ReferenceEquals(d, TaskTimerBadge)) return false;
        return true;
    }

    void SetMaxHot(bool hot)
    {
        if (hot == _maxHot && (hot || MaxButton.Tag == null)) return;
        _maxHot = hot;
        if (hot)
        {
            // Ask for WM_NCMOUSELEAVE, so the highlight goes when the pointer leaves the window.
            var t = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE | TME_NONCLIENT, hwndTrack = _hwnd };
            TrackMouseEvent(ref t);
        }
        MaxButton.Tag = hot ? (Equals(MaxButton.Tag, "Pressed") ? "Pressed" : "Hot") : null;
        ShowMaxTip(hot);
    }

    /// Opens maximise's tooltip after the usual hover delay, or closes it.
    void ShowMaxTip(bool show)
    {
        _maxTipTimer?.Stop();
        if (!show) { _maxTip.IsOpen = false; return; }
        _maxTipTimer ??= new System.Windows.Threading.DispatcherTimer();
        _maxTipTimer.Interval = SystemParameters.MouseHoverTime;
        _maxTipTimer.Tick -= MaxTipTick;
        _maxTipTimer.Tick += MaxTipTick;
        _maxTipTimer.Start();
    }

    void MaxTipTick(object? sender, EventArgs e)
    {
        _maxTipTimer?.Stop();
        if (_maxHot && Equals(MaxButton.Tag, "Hot")) _maxTip.IsOpen = true;
    }

    void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    // Through WM_SYSCOMMAND, like Windows' own buttons: SC_MINIMIZE clears pending closes first (WndProc).
    void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    void Close_Click(object sender, RoutedEventArgs e)
    {
        _closeFromButton = true;
        SystemCommands.CloseWindow(this); // OnClosing: minimizes main window, or hides popped-out view to tray
    }

    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_FRAMECHANGED = 0x20;
    const uint TME_LEAVE = 0x2, TME_NONCLIENT = 0x10;
    const uint ABM_GETSTATE = 0x4, ABM_GETAUTOHIDEBAREX = 0xB;
    const int ABS_AUTOHIDE = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    struct TRACKMOUSEEVENT { public int cbSize; public uint dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }

    [StructLayout(LayoutKind.Sequential)]
    struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage; public uint uEdge; public Native.RECT rc; public IntPtr lParam; }

    [StructLayout(LayoutKind.Sequential)]
    struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT t);
    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
}
