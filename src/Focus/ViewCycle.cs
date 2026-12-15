using System.Runtime.InteropServices;

namespace FocusApp;

/// A low-level keyboard hook that exists only while the Alt+` switcher is open: it reports Alt let go
/// and swallows Esc (Alt+Esc would otherwise send the front window to the back). Esc as part of another
/// shortcut (Ctrl+Shift+Esc, Ctrl+Esc, Win+Esc) goes on to Windows (ViewCycle.EscPassesOn). A
/// medium-integrity hook doesn't see keys meant for an elevated window, so the switcher takes the
/// foreground first; a short timer reading Alt's state backs it up. Never installed while idle.
/// The view overlay's list uses it too, while it is open: for Esc, and (with a mouse callback) for a
/// click outside it, as the list never takes activation and so never hears of either otherwise.
/// The hook runs on its own thread with its own message loop: every keystroke in the system waits for
/// it, so it must never wait on Focus's UI thread (a hook slower than LowLevelHooksTimeout is silently
/// removed by Windows). It only posts to the UI thread's dispatcher.
public sealed class AltReleaseWatch : IDisposable
{
    const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14, WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207;
    const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
    const uint WM_QUIT = 0x12, PM_NOREMOVE = 0;
    const uint VK_ESCAPE = 0x1B, VK_MENU = 0x12, VK_LMENU = 0xA4, VK_RMENU = 0xA5;
    const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    const int StartWaitMs = 1000, StopWaitMs = 500;

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", SetLastError = true)] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern uint GetTickCount();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT { public Native.POINT pt; public uint mouseData, flags, time; public IntPtr extra; }

    readonly HookProc _proc, _mouseProc; // kept alive: the hooks call them
    readonly Action<uint> _altUp;
    readonly Action _escape;
    readonly Action<Native.POINT>? _buttonDown;
    readonly string _name;
    readonly System.Windows.Threading.Dispatcher _ui;
    readonly Thread _thread;
    readonly ManualResetEventSlim _ready = new();
    uint _threadId;
    volatile bool _stopped;
    bool _escSwallowed; // hook thread only: the last Esc key-down was swallowed, so its key-up is too

    /// The switcher is now the search: only Esc with Alt is swallowed (ViewCycle.EscPassesOn).
    public bool Search { set => _search = value; }
    volatile bool _search;

    /// Made on the UI thread; altUp gets when the hook saw it (Windows' message clock). Both callbacks run there (posted, so the hook returns at once), never
    /// after Dispose. buttonDown (screen pixels): a low-level mouse hook too, which only reports presses.
    public AltReleaseWatch(Action<uint> altUp, Action escape, Action<Native.POINT>? buttonDown = null)
    {
        _altUp = altUp;
        _escape = escape;
        _buttonDown = buttonDown;
        _name = buttonDown == null ? "view cycle" : "view overlay"; // for the log
        _ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        _proc = Proc;
        _mouseProc = MouseProc;
        _thread = new Thread(Run) { IsBackground = true, Name = buttonDown == null ? "Focus Alt+` hook" : "Focus overlay hook" };
        _thread.Start();
    }

    void Run()
    {
        PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE); // make the queue, so WM_QUIT can be posted
        _threadId = GetCurrentThreadId();
        var hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            _ui.BeginInvoke(() => Store.Log($"{_name}: keyboard hook failed (error {error}), "
                + (_buttonDown == null ? "the timer stands in" : "Esc won't close the list")));
        }
        var mouse = _buttonDown != null ? SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0) : IntPtr.Zero;
        if (_buttonDown != null && mouse == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            _ui.BeginInvoke(() => Store.Log($"view overlay: mouse hook failed (error {error}), only a foreground change closes the list"));
        }
        _ready.Set();
        // The hook is called from inside GetMessage; nothing else arrives but WM_QUIT. Stopped before
        // the queue was ready (Dispose gave up waiting): no WM_QUIT is coming, so don't wait for one.
        if (hook != IntPtr.Zero || mouse != IntPtr.Zero)
        {
            if (!_stopped)
            while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
        }
        GC.KeepAlive(_proc);
        GC.KeepAlive(_mouseProc);
    }

    IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        // The clock of GetMessageTime. Not the event's own time: injected input can carry any.
        var now = GetTickCount();
        if (code >= 0 && !_stopped)
        {
            var msg = wParam.ToInt32();
            var vk = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam).vkCode;
            if (vk is VK_MENU or VK_LMENU or VK_RMENU && msg is WM_KEYUP or WM_SYSKEYUP)
                Post(() => _altUp(now));
            else if (vk == VK_ESCAPE && msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                _escSwallowed = !ViewCycle.EscPassesOn(Down(VK_CONTROL), Down(VK_SHIFT), Down(VK_LWIN) || Down(VK_RWIN),
                    Down((int)VK_MENU), switcher: _buttonDown == null, _search);
                if (_escSwallowed) { Post(_escape); return new IntPtr(1); }
            }
            else if (vk == VK_ESCAPE && msg is WM_KEYUP or WM_SYSKEYUP && _escSwallowed)
            {
                _escSwallowed = false;
                return new IntPtr(1); // the app never saw its key-down
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_stopped && _buttonDown is { } down && wParam.ToInt32() is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
        {
            var pt = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam).pt;
            Post(() => down(pt));
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    void Post(Action a) => _ui.BeginInvoke(() => { if (!_stopped) a(); });

    /// Removes the hook: the thread leaves its loop on WM_QUIT and unhooks. Waits briefly; a thread
    /// that doesn't stop in time is a background thread and ends with the process (its hook with it).
    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        if (!_ready.Wait(StartWaitMs)) Store.Log($"{_name}: keyboard hook thread didn't start in time");
        if (_threadId != 0 && !PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero) && _thread.IsAlive)
            Store.Log($"{_name}: couldn't stop the keyboard hook thread (error {Marshal.GetLastWin32Error()})");
        if (!_thread.Join(StopWaitMs)) Store.Log($"{_name}: keyboard hook thread didn't stop in time");
    }
}
