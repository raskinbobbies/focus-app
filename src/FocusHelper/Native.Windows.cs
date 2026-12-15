using System;
using System.Runtime.InteropServices;

namespace FocusHelper;

/// Window calls, for the op list (Ops) and the title-bar probe.
static unsafe partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }
    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT ptMin, ptMax; public RECT rcNormal; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO { public int cbSize; public uint flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public RECT rcCaret; }

    public const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A, EVENT_SYSTEM_MOVESIZEEND = 0x000B, EVENT_OBJECT_DESTROY = 0x8001, WINEVENT_OUTOFCONTEXT = 0;
    public const int OBJID_WINDOW = 0;
    public const int GWL_STYLE = -16, GWL_EXSTYLE = -20, GWLP_HWNDPARENT = -8;
    public const long WS_CHILD = 0x40000000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000;
    public const uint LWA_ALPHA = 2;
    public const int VK_LBUTTON = 1, VK_RBUTTON = 2;
    public const uint GA_ROOT = 2, GW_OWNER = 4;
    public const int RGN_ERROR = 0;
    public const int SW_HIDE = 0, SW_SHOWMINIMIZED = 2, SW_SHOWMAXIMIZED = 3, SW_SHOWNOACTIVATE = 4, SW_MINIMIZE = 6,
        SW_SHOWMINNOACTIVE = 7, SW_SHOWNA = 8, SW_RESTORE = 9;
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10,
        SWP_SHOWWINDOW = 0x40, SWP_HIDEWINDOW = 0x80, SWP_ASYNCWINDOWPOS = 0x4000;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const int TokenIntegrityLevel = 25;
    public const uint WM_NULL = 0, WM_NCHITTEST = 0x84, SMTO_ABORTIFHUNG = 2;

    [LibraryImport("user32")]
    public static partial IntPtr SetWinEventHook(uint min, uint max, IntPtr module, delegate* unmanaged<IntPtr, uint, IntPtr, int, int, uint, uint, void> proc, uint pid, uint tid, uint flags);
    [LibraryImport("user32")] public static partial uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsWindow(IntPtr h);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsWindowVisible(IntPtr h);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsHungAppWindow(IntPtr h);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsZoomed(IntPtr h);
    [LibraryImport("user32")] public static partial IntPtr GetWindowLongPtrW(IntPtr h, int index);
    [LibraryImport("user32", SetLastError = true)] public static partial IntPtr SetWindowLongPtrW(IntPtr h, int index, IntPtr value);
    [LibraryImport("user32")] public static partial int GetWindowTextLengthW(IntPtr h);
    [LibraryImport("user32")] public static partial int GetClassNameW(IntPtr h, char* buf, int max);
    [LibraryImport("user32")] public static partial IntPtr GetAncestor(IntPtr h, uint flags);
    [LibraryImport("user32")] public static partial IntPtr GetWindow(IntPtr h, uint cmd);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetWindowRect(IntPtr h, out RECT r);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int cy, uint flags);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ShowWindowAsync(IntPtr h, int cmd);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetWindowPlacement(IntPtr h, in WINDOWPLACEMENT wp);
    [LibraryImport("user32")] public static partial int SetWindowRgn(IntPtr h, IntPtr rgn, int redraw);
    [LibraryImport("user32")] public static partial int GetWindowRgnBox(IntPtr h, out RECT r);
    [LibraryImport("user32")]
    public static partial IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetCursorPos(out POINT p);
    [LibraryImport("user32")] public static partial uint GetDpiForWindow(IntPtr h);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetMonitorInfoW(IntPtr m, ref MONITORINFO mi);
    [LibraryImport("user32")] public static partial short GetAsyncKeyState(int vk);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO gi);
    public const uint GUI_INMOVESIZE = 0x2;
    [LibraryImport("gdi32")] public static partial IntPtr CreateRectRgn(int l, int t, int r, int b);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteObject(IntPtr o);

    public static uint PidOf(IntPtr h) { GetWindowThreadProcessId(h, out var pid); return pid; }
    public static uint ThreadOf(IntPtr h) => GetWindowThreadProcessId(h, out _);

    /// Does the window's thread answer within ms? False for a hung (or slow) app: then nothing that
    /// waits on it may run while the helper holds its lock.
    public static bool Responsive(IntPtr h, uint ms = 200) =>
        SendMessageTimeoutW(h, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, ms, out _) != IntPtr.Zero;

    public static string ClassName(IntPtr h)
    {
        var buf = stackalloc char[256];
        var n = GetClassNameW(h, buf, 256);
        return n > 0 ? new string(buf, 0, n) : "";
    }

    /// Mandatory integrity RID of a process (0x2000 Medium, 0x3000 High, 0x4000 System); -1 if unreadable.
    public static int Integrity(uint pid)
    {
        var p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if (p == IntPtr.Zero) return -1;
        try
        {
            if (!OpenProcessToken(p, TOKEN_QUERY, out var t)) return -1;
            try
            {
                var buf = stackalloc byte[256];
                if (!GetTokenInformation(t, TokenIntegrityLevel, buf, 256, out _)) return -1;
                var sid = *(IntPtr*)buf; // TOKEN_MANDATORY_LABEL.Label.Sid
                return (int)*GetSidSubAuthority(sid, (uint)(*GetSidSubAuthorityCount(sid) - 1));
            }
            finally { CloseHandle(t); }
        }
        finally { CloseHandle(p); }
    }
}
