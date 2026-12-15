using System;
using System.Runtime.InteropServices;

namespace FocusHelper;

/// Window class, painting and GDI calls for the helper's own drop strip (Strip.cs).
static unsafe partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public char* lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct PAINTSTRUCT { public IntPtr hdc; public int fErase; public RECT rcPaint; public int fRestore, fIncUpdate; public fixed byte rgbReserved[32]; }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }

    public const uint WS_POPUP = 0x80000000, WS_DISABLED = 0x08000000;
    public const uint WS_EX_TOPMOST = 0x8, WS_EX_NOACTIVATE = 0x08000000;
    public const uint WM_PAINT = 0xF, WM_ERASEBKGND = 0x14, WM_MOUSEACTIVATE = 0x21, WM_TIMER = 0x113, WM_DPICHANGED = 0x2E0;
    public static readonly IntPtr MA_NOACTIVATE = 3, HTTRANSPARENT = -1, HWND_TOPMOST = -1;
    public const int VK_ESCAPE = 0x1B;
    public const uint DT_VCENTER = 0x4, DT_SINGLELINE = 0x20, DT_NOPREFIX = 0x800, DT_END_ELLIPSIS = 0x8000;
    public const uint SRCCOPY = 0xCC0020;

    [LibraryImport("kernel32")] public static partial IntPtr GetModuleHandleW(char* name);
    [LibraryImport("user32")] public static partial ushort RegisterClassExW(WNDCLASSEXW* wc);
    [LibraryImport("user32")]
    public static partial IntPtr CreateWindowExW(uint ex, char* cls, char* title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [LibraryImport("user32")] public static partial IntPtr DefWindowProcW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ShowWindow(IntPtr h, int cmd);
    [LibraryImport("user32")] public static partial IntPtr SetTimer(IntPtr h, uint id, uint ms, IntPtr proc);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool KillTimer(IntPtr h, uint id);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool InvalidateRect(IntPtr h, RECT* r, int erase);
    [LibraryImport("user32")] public static partial IntPtr BeginPaint(IntPtr h, PAINTSTRUCT* ps);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool EndPaint(IntPtr h, PAINTSTRUCT* ps);
    [LibraryImport("user32")] public static partial IntPtr GetDC(IntPtr h);
    [LibraryImport("user32")] public static partial int ReleaseDC(IntPtr h, IntPtr dc);
    [LibraryImport("user32")] public static partial int DrawTextW(IntPtr dc, char* text, int len, RECT* r, uint format);
    [LibraryImport("user32")] public static partial IntPtr MonitorFromPoint(POINT p, uint flags);
    // Not a static import: loaded on first use, from System32 only (DefaultDllImportSearchPaths).
    [LibraryImport("shcore")] public static partial int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);

    [LibraryImport("gdi32")] public static partial IntPtr CreateCompatibleDC(IntPtr dc);
    [LibraryImport("gdi32")] public static partial IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [LibraryImport("gdi32")] public static partial IntPtr SelectObject(IntPtr dc, IntPtr o);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteDC(IntPtr dc);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool BitBlt(IntPtr dc, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [LibraryImport("gdi32")] public static partial IntPtr CreateSolidBrush(uint colour);
    [LibraryImport("gdi32")] public static partial IntPtr CreatePen(int style, int width, uint colour);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RoundRect(IntPtr dc, int l, int t, int r, int b, int w, int h);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool Ellipse(IntPtr dc, int l, int t, int r, int b);
    [LibraryImport("gdi32")] public static partial int SetBkMode(IntPtr dc, int mode);
    [LibraryImport("gdi32")] public static partial uint SetTextColor(IntPtr dc, uint colour);
    [LibraryImport("gdi32")]
    public static partial IntPtr CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike,
        uint charset, uint outPrecision, uint clipPrecision, uint quality, uint pitch, char* face);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetTextExtentPoint32W(IntPtr dc, char* s, int len, out SIZE size);
    [LibraryImport("gdi32")] public static partial IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
}
