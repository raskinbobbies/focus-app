using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusApp;

/// A tab dragged off its bar (TabListBase): a small see-through copy of the tab (or "3 tabs" for a
/// selection) that follows the cursor, to another area or out of Focus, where letting go gives it back. Click-through (layered and
/// WS_EX_TRANSPARENT, so WindowFromPoint skips it), never activated, never in the taskbar.
sealed class TabDragGhost : Window
{
    IntPtr _hwnd;

    /// count: how many tabs the drag carries (a multi-select); more than one reads "3 tabs".
    public TabDragGhost(TabBase tab, int count = 1)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = 0.8;
        Theme.Track(this);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (tab.Icon != null) row.Children.Add(new Image { Source = tab.Icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) });
        else
        {
            var glyph = new TextBlock { Text = tab.FallbackGlyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            row.Children.Add(glyph);
        }
        var title = new TextBlock { Text = count > 1 ? $"{count} tabs" : tab.Title, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        row.Children.Add(title);
        var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 12, 6), Child = row };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Stroke");
        Content = card;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE
                | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT));
        };
    }

    /// Show the ghost just below and right of the cursor (screen pixels, any monitor's DPI).
    public void MoveTo(Native.POINT cursor)
    {
        if (_hwnd == IntPtr.Zero) new WindowInteropHelper(this).EnsureHandle(); // runs SourceInitialized
        // Placed before it first shows, so it never flashes at Windows' default spot.
        Native.SetWindowPos(_hwnd, IntPtr.Zero, cursor.X + 14, cursor.Y + 18, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        if (!IsVisible) Show();
    }
}

/// Esc during a tab drag. Keyboard focus is usually in the tab's app window by then (showing a tab
/// gives it focus), so the key never reaches Focus's own handlers: a low-level keyboard hook, installed
/// only while a drag is under way, takes it before any app sees it and cancels the drag. Only a bare Esc
/// is swallowed (its key-up too, so the app gets neither half); everything else passes on untouched. Reads
/// keys only, injects nothing. Windows doesn't pass an elevated app's keys to a non-elevated hook, so over
/// an elevated app Esc can't cancel.
/// The hook runs on its own thread with its own message loop, as AltReleaseWatch's does: every keystroke
/// in the system waits for it, so it must never wait on a busy UI thread (a hook slower than
/// LowLevelHooksTimeout is silently removed by Windows). It only posts to the UI thread's dispatcher.
sealed class EscapeHook : IDisposable
{
    const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105, VK_ESCAPE = 0x1B;
    const uint WM_QUIT = 0x12, PM_NOREMOVE = 0;
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);

    readonly HookProc _proc; // kept alive for as long as the hook is installed
    readonly Action _onEscape;
    readonly Dispatcher _ui;
    readonly Thread _thread;
    readonly object _gate = new();
    uint _threadId; // under _gate: the hook thread, once its queue exists
    bool _quit;     // under _gate: the hook thread was told to stop
    volatile bool _upPending, _disposed;

    /// Made on the UI thread; onEscape runs there (posted, so the hook returns at once), never after Dispose.
    public EscapeHook(Action onEscape)
    {
        _onEscape = onEscape;
        _ui = Dispatcher.CurrentDispatcher;
        _proc = Callback;
        _thread = new Thread(Run) { IsBackground = true, Name = "Focus tab drag Esc hook" };
        _thread.Start();
    }

    void Run()
    {
        PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE); // make the queue, so WM_QUIT can be posted
        lock (_gate)
        {
            _threadId = GetCurrentThreadId();
            if (_quit) return; // the drag ended before the hook was up
        }
        var hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            _ui.BeginInvoke(() => Store.Log($"tab drag: no Esc hook ({error})"));
            return;
        }
        // The hook is called from inside GetMessage; nothing else arrives but WM_QUIT.
        while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
        UnhookWindowsHookEx(hook);
        GC.KeepAlive(_proc);
    }

    IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && Marshal.ReadInt32(lParam) == VK_ESCAPE)
        {
            var msg = (int)wParam;
            // Bare Esc only: Ctrl+Shift+Esc (Task Manager), Ctrl+Esc (Start) and Alt+Esc pass on.
            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN && !_disposed && !ModifierHeld())
            {
                _upPending = true;
                _ui.BeginInvoke(() => { if (!_disposed) _onEscape(); });
                return 1;
            }
            if (msg is WM_KEYUP or WM_SYSKEYUP && _upPending)
            {
                _upPending = false;
                if (_disposed) Quit();
                return 1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    static bool ModifierHeld()
    {
        foreach (var vk in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }) // Shift, Ctrl, Alt, left and right Win
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        return false;
    }

    /// The drag is over: the hook goes now, unless Esc ended it and is still down, when it stays for that
    /// key-up (at most 500 ms) so the app doesn't get a key-up without its key-down. Never waits.
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_upPending) { Quit(); return; }
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        t.Tick += (_, _) => { t.Stop(); Quit(); };
        t.Start();
    }

    /// Any thread: ends the hook thread's loop, which unhooks.
    void Quit()
    {
        lock (_gate)
        {
            if (_quit) return;
            _quit = true;
            if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
