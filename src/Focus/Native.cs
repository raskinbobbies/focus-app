using System.Runtime.InteropServices;
using System.Text;

namespace FocusApp;

/// Win32 calls used to treat other apps' windows as tabs.
public static class Native
{
    public const int SW_HIDE = 0, SW_SHOW = 5, SW_RESTORE = 9;
    public const int SW_SHOWMINIMIZED = 2, SW_SHOWMAXIMIZED = 3, SW_SHOWNOACTIVATE = 4, SW_MINIMIZE = 6,
        SW_SHOWMINNOACTIVE = 7, SW_SHOWNA = 8;
    public const uint WPF_ASYNCWINDOWPLACEMENT = 0x4;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint STILL_ACTIVE = 259;
    public const int GWL_EXSTYLE = -20, GWLP_HWNDPARENT = -8;
    public const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
    public const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOOWNERZORDER = 0x200;
    public const uint GW_OWNER = 4, GW_HWNDFIRST = 0, GW_HWNDNEXT = 2, GW_HWNDPREV = 3;
    public const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    public const uint WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    public const int OBJID_WINDOW = 0;
    public const int DWMWA_CLOAKED = 14;
    public const int DWMWA_NCRENDERING_ENABLED = 1;

    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    public delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int processId);
    public const int ASFW_ANY = -1;
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    // GetWindowLongPtrW only exists in 64-bit user32; fall back to the 32-bit names so an x86 build still works.
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong32(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong32(IntPtr hwnd, int index, int value);
    public static IntPtr GetWindowLongPtr(IntPtr hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : GetWindowLong32(hwnd, index);
    public static IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hwnd, index, value) : SetWindowLong32(hwnd, index, value.ToInt32());
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT wp);
    [DllImport("user32.dll")] public static extern bool SetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT wp);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc cb, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

    /// Turn Windows' fade/zoom on show and hide off (or back on) for a window. Unlike DWMWA_CLOAK this
    /// works on other processes' windows (S_OK; CLOAK gives E_ACCESSDENIED). Talks only to DWM, never
    /// waits on the app. Returns the HRESULT.
    public static int SetTransitionsDisabled(IntPtr hwnd, bool disabled)
    {
        var v = disabled ? 1 : 0;
        return DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref v, sizeof(int));
    }

    const int DWMWA_NCRENDERING_POLICY = 2;
    public const int DWMNCRP_USEWINDOWSTYLE = 0, DWMNCRP_DISABLED = 1, DWMNCRP_ENABLED = 2;
    public const long WS_CAPTION = 0xC00000, WS_THICKFRAME = 0x40000;

    /// Set DWM's frame policy for a window. DWMNCRP_DISABLED: DWM draws no frame, caption buttons,
    /// rounded corners or drop shadow, and a window region clips the window again (on Windows 11 26H2
    /// DWM keeps drawing the frame through a region while it's on). Works on other processes' windows
    /// and talks only to DWM: on a hung app it returned in 1 ms where SetWindowRgn waited 9 s
    /// (measured 2026-11-27). Returns the HRESULT.
    public static int SetDwmFrame(IntPtr hwnd, int policy) =>
        DwmSetWindowAttribute(hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));

    public const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const long WS_EX_NOACTIVATE = 0x08000000;
    public static readonly IntPtr HWND_TOPMOST = new(-1), HWND_NOTOPMOST = new(-2);
    /// The window at the top of the z-order (topmost windows first).
    [DllImport("user32.dll")] public static extern IntPtr GetTopWindow(IntPtr parent);
    public const uint MONITOR_DEFAULTTONULL = 0, MONITOR_DEFAULTTOPRIMARY = 1, MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] public static extern int DwmGetWindowRect(IntPtr hwnd, int attr, out RECT value, int size);

    // Window regions (hidden title bars). SetWindowRgn on another app's window waits for that app,
    // even with redraw false: never call it on a hung window from a thread that must not block.
    [DllImport("user32.dll")] public static extern int SetWindowRgn(IntPtr hwnd, IntPtr rgn, bool redraw);
    /// ERROR (0) means the window has no region.
    [DllImport("user32.dll")] public static extern int GetWindowRgnBox(IntPtr hwnd, out RECT box);
    public const int RGN_ERROR = 0;
    public const int SIMPLEREGION = 2; // GetWindowRgnBox: the region is one rectangle (COMPLEXREGION 3: a shape)
    [DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    /// Copies the window's region into rgn (which must exist). ERROR (0): no region.
    [DllImport("user32.dll")] public static extern int GetWindowRgn(IntPtr hwnd, IntPtr rgn);
    [DllImport("gdi32.dll")] public static extern int CombineRgn(IntPtr dest, IntPtr src1, IntPtr src2, int mode);
    [DllImport("gdi32.dll")] public static extern int GetRgnBox(IntPtr rgn, out RECT box);
    public const int RGN_AND = 1, RGN_COPY = 5, NULLREGION = 1;
    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    public const uint WM_NCHITTEST = 0x0084, SMTO_ABORTIFHUNG = 0x2;
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string name);
    public const int SM_CXDOUBLECLK = 36, SM_CYDOUBLECLK = 37;
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    public static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFOEX info);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromRect(ref RECT r, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly bool Contains(POINT p) => p.X >= Left && p.X < Right && p.Y >= Top && p.Y < Bottom;
    }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    public static MONITORINFOEX MonitorInfo(IntPtr mon)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        GetMonitorInfo(mon, ref info);
        return info;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int length;
        public uint flags;
        public int showCmd;
        public POINT ptMinPosition, ptMaxPosition;
        public RECT rcNormalPosition;
    }

    /// A live window that isn't top-level: a child control, or a message-only window. False for a window
    /// that's gone.
    public static bool IsChildWindow(IntPtr hwnd)
    {
        var parent = GetAncestor(hwnd, GA_PARENT);
        return parent != IntPtr.Zero && parent != Desktop;
    }

    public static uint GetPid(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    /// Process creation time (FILETIME ticks), or 0 if the process can't be opened.
    /// Together with the pid this identifies a process even after its pid is reused.
    /// A hands-off or unknown-name process (Decision 18, fail-closed) is never opened: 0, as if it couldn't be.
    public static long GetProcessStartTime(uint pid) => HandsOff.PidOrUnknown(pid) ? 0 : StartTime(pid);

    /// Ungated, only for StillSameWindow, so that a window can be given back even if its app was put on the list
    /// since, and for checking a window before Focus re-owns it (MoveCheck), after its pid and name: there, 0 for an
    /// app put on the list since would look like a missing start time.
    public static long StartTimeToUndo(uint pid) => StartTime(pid);

    static long StartTime(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try { return GetProcessTimes(h, out var created, out _, out _, out _) ? created : 0; }
        finally { CloseHandle(h); }
    }

    /// Opens a validated PROCESS_QUERY_LIMITED_INFORMATION handle for pid (matching expectedStartTime when non-zero),
    /// or returns null if the process is hands-off/unknown (Decision 18, fail-closed), gone, or its PID was reused.
    public static ProcessExitWatch? OpenProcessExitWatch(uint pid, long expectedStartTime)
    {
        if (pid == 0 || HandsOff.PidOrUnknown(pid)) return null;
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        if (expectedStartTime != 0 && (!GetProcessTimes(h, out var created, out _, out _, out _) || created != expectedStartTime))
        {
            CloseHandle(h);
            return null;
        }
        return new ProcessExitWatch(h);
    }

    /// Exit status of an already-opened, validated process handle.
    public static ProcessExitKind GetProcessExitStatus(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return ProcessExitKind.Gone;
        if (!GetExitCodeProcess(handle, out var code)) return ProcessExitKind.Gone;
        if (code == STILL_ACTIVE) return ProcessExitKind.StillRunning;
        return code == 0 ? ProcessExitKind.CleanExit : ProcessExitKind.AbnormalExit;
    }

    internal static void CloseProcessHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    /// Exit status of pid (matching expectedStartTime when non-zero), using only PROCESS_QUERY_LIMITED_INFORMATION.
    /// A hands-off or unknown-name process (Decision 18, fail-closed) is never opened.
    public static ProcessExitKind GetProcessExitStatus(uint pid, long expectedStartTime)
    {
        using var watch = OpenProcessExitWatch(pid, expectedStartTime);
        return watch?.Probe() ?? ProcessExitKind.Gone;
    }

    /// Retains a validated PROCESS_QUERY_LIMITED_INFORMATION handle across follow-up probes so Windows keeps
    /// the process exit code in the kernel object even if the process terminates between probes.
    public sealed class ProcessExitWatch : IDisposable
    {
        IntPtr _handle;

        internal ProcessExitWatch(IntPtr handle) => _handle = handle;

        /// Queries exit status on the retained handle without re-opening by PID.
        public ProcessExitKind Probe()
        {
            var h = Volatile.Read(ref _handle);
            return h == IntPtr.Zero ? ProcessExitKind.Gone : GetProcessExitStatus(h);
        }

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (h != IntPtr.Zero) CloseProcessHandle(h);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    /// When you last pressed a key, clicked or moved the mouse, on Environment.TickCount64's clock
    /// (GetLastInputInfo counts in 32-bit ticks). Now if it can't be read.
    public static long LastInputAt()
    {
        var now = Environment.TickCount64;
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? now - unchecked((uint)now - info.dwTime) : now;
    }

    public static RECT WorkAreaAt(POINT p)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST), ref info);
        return info.rcWork;
    }

    /// Windows 10/11 windows have invisible resize borders included in GetWindowRect.
    /// Returns how much to grow a target rect so the *visible* frame lands on it. A read that can't be
    /// trusted (TryInvisibleBorders false) gives the system's default frame (DefaultBorders), not none.
    public static RECT InvisibleBorders(IntPtr hwnd) =>
        TryInvisibleBorders(hwnd, out var b) ? b : DefaultBorders(hwnd);

    /// The invisible borders as DWM reports them. False when either rectangle can't be read or the two
    /// don't make sense together (PlacementRules.Borders): a window not shown yet or mid-move can read an
    /// empty or stale frame, which would place it off screen. A caller that kept an earlier reading uses
    /// that instead, and a bad read is never stored.
    public static bool TryInvisibleBorders(IntPtr hwnd, out RECT borders)
    {
        borders = default;
        if (!GetWindowRect(hwnd, out var outer)) return false;
        if (DwmGetWindowRect(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT visible, Marshal.SizeOf<RECT>()) != 0)
            return false;
        if (PlacementRules.Borders(new(outer.Left, outer.Top, outer.Right, outer.Bottom),
                new(visible.Left, visible.Top, visible.Right, visible.Bottom), GetDpiForWindow(hwnd)) is not { } b) return false;
        borders = new RECT { Left = b.Left, Top = b.Top, Right = b.Right, Bottom = b.Bottom };
        return true;
    }

    /// The invisible borders Windows 10/11 gives a resizable window at its DPI: the sizing frame plus padding
    /// on the left, right and bottom, none at the top. None for a window without a sizing frame.
    public static RECT DefaultBorders(IntPtr hwnd)
    {
        if (((long)GetWindowLongPtr(hwnd, GWL_STYLE) & WS_THICKFRAME) == 0) return default;
        var dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        var pad = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        int x = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + pad, y = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + pad;
        return new RECT { Left = x, Top = 0, Right = x, Bottom = y };
    }

    const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);

    /// Is this move/size gesture a move? A resize grabs the frame edge; a move grabs the
    /// inside (title bar, tab strip). Works for maximized windows, which change size when dragged.
    public static bool IsMoveGrab(IntPtr hwnd, POINT cursor)
    {
        if (DwmGetWindowRect(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT f, Marshal.SizeOf<RECT>()) != 0)
            GetWindowRect(hwnd, out f);
        const int edge = 8;
        return cursor.X >= f.Left + edge && cursor.X < f.Right - edge
            && cursor.Y >= f.Top + edge && cursor.Y < f.Bottom - edge
            || IsZoomed(hwnd); // a maximized window can't be resized, so any drag is a move
    }

    /// Can this window be dropped into a focus view?
    public static bool IsAppWindow(IntPtr h)
    {
        if (!IsWindowVisible(h)) return false;
        if (((long)GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return false;
        return GetTitle(h).Length > 0;
    }

    public static string GetTitle(IntPtr hwnd)
    {
        var len = GetWindowTextLength(hwnd);
        if (len == 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// The window's process name as Process.ProcessName gives it ("notepad"), or "?". Read from the process
    /// list (HandsOff.ExeName), so no process is opened for it, hands off or not.
    public static string GetProcessName(IntPtr hwnd) => ProcessNameOf(GetExeFile(hwnd));

    /// The window's exe file name verbatim ("MapleStory.exe"), from the same process-list read GetProcessName
    /// makes; null when it can't be read.
    public static string? GetExeFile(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return HandsOff.ExeName(pid) is { Length: > 0 } exe ? exe : null;
    }

    /// GetProcessName's answer for an exe file name already read: ".exe" dropped, "?" when there is none.
    public static string ProcessNameOf(string? exe) =>
        exe is not { Length: > 0 } ? "?" : exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;

    /// Top-level windows a person would think of as "an app window". A Hands off window, or one whose app name can't
    /// be read while anything is on the Hands off list, is asked nothing but its pid (AppWindowRule), and isn't listed.
    public static List<(IntPtr Hwnd, string Title, string Process)> ListAppWindows(IntPtr exclude)
    {
        var self = (uint)Environment.ProcessId;
        var result = new List<(IntPtr, string, string)>();
        EnumWindows((h, _) =>
        {
            var title = AppWindowRule.Title(h, exclude, self, GetPid, pid => HandsOff.LookPid(pid, 0),
                IsWindowVisible, w => GetWindow(w, GW_OWNER) != IntPtr.Zero,
                w => ((long)GetWindowLongPtr(w, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0,
                w => DwmGetWindowAttribute(w, DWMWA_CLOAKED, out var cloaked, 4) == 0 && cloaked != 0, GetTitle);
            if (title != null) result.Add((h, title, GetProcessName(h)));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    // ───────────── New windows joining their view (Decision 7) ─────────────

    public const uint EVENT_OBJECT_CREATE = 0x8000;
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02, SM_SWAPBUTTON = 23;
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    /// Ctrl or Shift is held (physical keys: right for a window that doesn't have the keyboard).
    public static bool CtrlOrShiftDown => (GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x10) & 0x8000) != 0;
    /// Alt (either one) is held.
    public static bool AltDown => (GetAsyncKeyState(0x12) & 0x8000) != 0;

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder? info, int length, out int needed);

    /// The keyboard is on another desktop: the lock screen, a UAC prompt or Ctrl+Alt+Del (the secure
    /// desktop). GetAsyncKeyState reads every key as up meanwhile, so "Alt is up" means nothing then.
    /// The input desktop is one Focus can't open, or isn't the user's "Default".
    public static bool InputOnOtherDesktop()
    {
        const uint DESKTOP_READOBJECTS = 0x1;
        const int UOI_NAME = 2;
        var desk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (desk == IntPtr.Zero) return true;
        try
        {
            var name = new StringBuilder(64);
            return GetUserObjectInformation(desk, UOI_NAME, name, name.Capacity * 2, out _)
                && !string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desk); }
    }
    /// The primary (logical left) mouse button is held. GetAsyncKeyState reads physical buttons.
    public static bool PrimaryButtonDown =>
        (GetAsyncKeyState(GetSystemMetrics(SM_SWAPBUTTON) != 0 ? VK_RBUTTON : VK_LBUTTON) & 0x8000) != 0;
    /// Any of the left, right or middle mouse buttons is held (physical buttons).
    public static bool AnyButtonDown =>
        (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0
        || (GetAsyncKeyState(0x04) & 0x8000) != 0; // VK_MBUTTON
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_ASYNCWINDOWPOS = 0x4000;
    public const long WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20;
    public const int GWL_STYLE = -16;
    public const long WS_CHILD = 0x40000000, WS_MINIMIZEBOX = 0x20000, WS_EX_TOPMOST = 0x8;
    const uint GA_PARENT = 1, GA_ROOT = 2, GA_ROOTOWNER = 3, TOKEN_QUERY = 0x8;
    [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
    static readonly IntPtr Desktop = GetDesktopWindow();
    const int TokenElevation = 20;
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int cls, out int value, int size, out int returned);

    /// The top of a window's owner chain: for an attached window or its dialog, the view window owning it.
    public static IntPtr RootOwner(IntPtr hwnd) => GetAncestor(hwnd, GA_ROOTOWNER);
    /// The top-level window a child window is in (the window itself if it is top-level).
    public static IntPtr Root(IntPtr hwnd) => GetAncestor(hwnd, GA_ROOT) is var r && r != IntPtr.Zero ? r : hwnd;
    /// Every top-level window, topmost first (EnumWindows): no window is asked anything.
    public static List<IntPtr> TopDown()
    {
        var order = new List<IntPtr>();
        EnumWindows((h, _) => { order.Add(h); return true; }, IntPtr.Zero);
        return order;
    }

    public static bool IsTopmost(IntPtr h) =>
        h != IntPtr.Zero && ((long)GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    /// The window's owner (GW_OWNER), or zero.
    public static IntPtr Owner(IntPtr hwnd) => GetWindow(hwnd, GW_OWNER);

    public static string GetClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, 4) == 0 && cloaked != 0;

    /// Runs elevated, or can't be told (its token can't be opened from here): UIPI may block owner changes.
    /// A hands-off or unknown-name process (Decision 18, fail-closed) isn't opened: true, as if its token couldn't be.
    public static bool IsElevated(uint pid)
    {
        if (HandsOff.PidOrUnknown(pid)) return true;
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return true;
        try
        {
            if (!OpenProcessToken(h, TOKEN_QUERY, out var token)) return true;
            try { return !GetTokenInformation(token, TokenElevation, out var elevated, 4, out _) || elevated != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(h); }
    }

    static bool? _selfElevated;
    public static bool SelfElevated => _selfElevated ??= IsElevated((uint)Environment.ProcessId);

    const int TokenIntegrityLevel = 25;
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation")]
    static extern bool GetTokenInformationBuffer(IntPtr token, int cls, IntPtr buffer, int size, out int returned);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    /// The process's integrity level (the label's RID: 0x2000 medium, 0x3000 high, 0x4000 system), or
    /// null if its token can't be read from here (another user's process, an anti-cheat game).
    public static int? IntegrityLevel(uint pid)
    {
        if (HandsOff.PidOrUnknown(pid)) return null; // never opened (Decision 18, fail-closed)
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(h, TOKEN_QUERY, out var token)) return null;
            try
            {
                GetTokenInformationBuffer(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var size);
                if (size <= 0) return null;
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformationBuffer(token, TokenIntegrityLevel, buffer, size, out _)) return null;
                    var sid = Marshal.ReadIntPtr(buffer); // TOKEN_MANDATORY_LABEL.Label.Sid
                    var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return count == 0 ? null : Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)count - 1));
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(h); }
    }

    static int? _selfIntegrity;

    /// The process runs at a higher integrity level than Focus, so Windows blocks Focus's writes to its
    /// windows (UIPI): an admin app while Focus isn't one, or a UIAccess app such as the on-screen keyboard.
    /// UIPI compares integrity levels, not handle rights. Null: its level can't be read, so it's unknown
    /// (the attach may try; ViewManager.Attach catches an owner change that doesn't take).
    public static bool? OutranksFocus(uint pid)
    {
        _selfIntegrity ??= IntegrityLevel((uint)Environment.ProcessId);
        return IntegrityLevel(pid) is { } level && _selfIntegrity is { } self ? level > self : null;
    }
}
