using System.Runtime.InteropServices;

namespace FocusApp;

/// Spots a "manual drag": an app moving its own window with the mouse (a custom title bar that calls
/// SetWindowPos on mouse move, e.g. Nexon Launcher) instead of entering Windows' move loop, so no
/// EVENT_SYSTEM_MOVESIZESTART comes.
///
/// Cost: EVENT_OBJECT_LOCATIONCHANGE fires very often system-wide (caret, cursor, child windows), so it is
/// never hooked globally. Only when the primary button goes down on an app window (it takes the mouse
/// capture, EVENT_SYSTEM_CAPTURESTART, or comes to the front) is a LOCATIONCHANGE hook installed, scoped to
/// that window's process, and it comes off again on the first move or when the button is released. No
/// low-level mouse hook: an app that neither captures the mouse nor comes to the front isn't seen. With a
/// Hands off window above it in the z-order, even a hidden one, only one that captures the mouse is seen.
public sealed class ManualDrag
{
    public const uint EVENT_SYSTEM_CAPTURESTART = 0x0008, EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    const uint GA_ROOT = 2, GUI_INMOVESIZE = 0x2;
    const long WS_EX_TRANSPARENT = 0x20;
    const int MinMove = 4; // px the window must move, size unchanged, before it counts as a drag

    /// The primary button is held. The test harness replaces it, since it can't hold the owner's mouse.
    public Func<bool> ButtonDown { get; set; } = () => Native.PrimaryButtonDown;
    public Action<string> Log { get; set; } = _ => { };
    /// The windows Focus holds, with their saved pids (HandsOff.Look).
    public Func<IReadOnlyDictionary<IntPtr, uint>> HeldPids { get; set; } = () => new Dictionary<IntPtr, uint>();
    /// A window started moving itself with the button held: (window, cursor when the button went down).
    public event Action<IntPtr, Native.POINT>? Started;

    readonly Native.WinEventProc _proc; // referenced so the GC keeps it while hooked
    IntPtr _hook;
    uint _pid;
    IntPtr _cand;
    Native.RECT _candRect;
    Native.POINT _cursor;

    public ManualDrag() => _proc = OnLocationChange;

    /// The LOCATIONCHANGE hook is on: call Tick until it isn't.
    public bool Armed => _hook != IntPtr.Zero;

    /// The button went down on hwnd (or one of its child windows): watch its process's windows move.
    public void Arm(IntPtr hwnd)
    {
        // Cheap checks first: this runs on every CAPTURESTART system-wide, and PressedOn takes a window list.
        // Only the window the button went down on: not one Focus brought forward from its tab bar. Both windows
        // are checked against the Hands off list before they're asked anything (Decision 18).
        if (!ButtonDown()) return;
        var held = HeldPids();
        if (!MayAsk(hwnd, held)) return;
        var root = GetAncestor(hwnd, GA_ROOT);
        if (root == IntPtr.Zero || !MayAsk(root, held) || !IsCandidate(root) || InMoveLoop(root)) return;
        if (!PressedOn(root, held)) return;
        var pid = Native.GetPid(root);
        if (!AskRules.MayAsk(HandsOff.LookPid(pid, held.GetValueOrDefault(root)))) return; // no hook on its process, no token checks
        if (!Native.SelfElevated && IsElevated(pid)) return; // can't be attached anyway (UIPI)
        if (_hook == IntPtr.Zero || pid != _pid)
        {
            Disarm();
            _hook = Native.SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero, _proc, pid, 0, Native.WINEVENT_OUTOFCONTEXT);
            if (_hook == IntPtr.Zero) return;
            _pid = pid;
        }
        _cand = root;
        Native.GetWindowRect(root, out _candRect);
        Native.GetCursorPos(out _cursor);
    }

    /// Call on a short timer while Armed: unhooks once the button is up.
    public void Tick()
    {
        if (Armed && !ButtonDown()) Disarm();
    }

    public void Disarm()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
        _cand = IntPtr.Zero;
    }

    void OnLocationChange(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Cheap filters first: only the whole window, not its caret, scroll bars or child windows.
        if (idObject != Native.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero || hook != _hook) return;
        try { Moved(hwnd); }
        catch (Exception ex) { Log($"manual drag check failed: {ex}"); Disarm(); }
    }

    void Moved(IntPtr hwnd)
    {
        // Only the window the button went down on: the app's other windows (a call mini-window, a shadow
        // window moving along with it, one Focus is placing) neither start a drag nor reset the measure.
        if (hwnd != _cand) return;
        if (!ButtonDown()) { Disarm(); return; }
        var held = HeldPids();
        if (!MayAsk(hwnd, held)) { Disarm(); return; } // listed, or its name can't be read: the next press looks again
        Native.GetWindowRect(hwnd, out var r);
        if (r.Width != _candRect.Width || r.Height != _candRect.Height)
        {
            _candRect = r; // resized (by its frame, or restored from maximised): measure the move from here
            return;
        }
        if (Math.Abs(r.Left - _candRect.Left) + Math.Abs(r.Top - _candRect.Top) < MinMove) return;
        if (InMoveLoop(hwnd)) { Disarm(); return; } // Windows' own move loop: MOVESIZESTART covers it
        if (!PressedOn(hwnd, held)) return; // not following the cursor (yet): moved by something else
        Disarm();
        Log($"manual drag [{Native.GetProcessName(hwnd)}] \"{Native.GetTitle(hwnd)}\"");
        Started?.Invoke(hwnd, _cursor);
    }

    /// A window a person drags as an app window: not Focus's own, not a dialog or popup of another window
    /// (Focus owns attached windows, so those count), not minimised, and one that takes the mouse.
    static bool IsCandidate(IntPtr h)
    {
        var self = (uint)Environment.ProcessId;
        if (Native.GetPid(h) == self || !Native.IsAppWindow(h) || Native.IsIconic(h)) return false;
        var owner = Native.GetWindow(h, Native.GW_OWNER);
        if (owner != IntPtr.Zero && Native.GetPid(owner) != self) return false;
        var ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
        return (ex & (Native.WS_EX_NOACTIVATE | WS_EX_TRANSPARENT)) == 0;
    }

    static bool MayAsk(IntPtr h, IReadOnlyDictionary<IntPtr, uint> held) =>
        AskRules.MayAsk(HandsOff.Look(h, held.GetValueOrDefault(h)));

    /// A click at the cursor would reach root (AskRules.PressedOn). Looks down one window list itself instead of
    /// WindowFromPoint, which can ask any window, and only skips a click-through (WS_EX_TRANSPARENT) one if it's
    /// also layered: an overlay over the title area must not hide the window being dragged.
    static bool PressedOn(IntPtr root, IReadOnlyDictionary<IntPtr, uint> held)
    {
        Native.GetCursorPos(out var p);
        ZSeen? Seen(IntPtr h) => HandsOff.Look(h, held.GetValueOrDefault(h));
        return AskRules.PressedOn(root, Native.TopDown, Seen, h => Covers(h, p),
            () => AskRules.HasPress(root, Native.GetForegroundWindow(),
                () => ThreadInfo(root)?.hwndCapture ?? IntPtr.Zero, Seen, c => GetAncestor(c, GA_ROOT)));
    }

    /// h would take a click at p if nothing were above it. Only for a window that may be asked.
    static bool Covers(IntPtr h, Native.POINT p)
    {
        if (!Native.IsWindowVisible(h) || Native.IsCloaked(h)) return false;
        if (((long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE) & (Native.WS_EX_NOACTIVATE | WS_EX_TRANSPARENT)) != 0) return false;
        // The visible frame, not GetWindowRect's invisible resize borders, which overlap the window behind.
        if (Native.DwmGetWindowRect(h, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT r, Marshal.SizeOf<Native.RECT>()) != 0)
            Native.GetWindowRect(h, out r);
        return p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
    }

    // Elevation per process (pid + start time, so a reused pid isn't trusted): checked on every click otherwise.
    static readonly Dictionary<uint, (long Start, bool Elevated)> _elevated = new();

    static bool IsElevated(uint pid)
    {
        var start = Native.GetProcessStartTime(pid);
        if (_elevated.TryGetValue(pid, out var e) && e.Start == start && start != 0) return e.Elevated;
        if (_elevated.Count > 256) _elevated.Clear();
        var elevated = Native.OutranksFocus(pid) == true; // a level it can't read: unknown, so not skipped
        _elevated[pid] = (start, elevated);
        return elevated;
    }

    static bool InMoveLoop(IntPtr hwnd) => ThreadInfo(hwnd) is { } i && (i.flags & GUI_INMOVESIZE) != 0;

    /// The window's thread still has the mouse captured (it hasn't finished handling the button-up).
    public static bool HoldsCapture(IntPtr hwnd) => ThreadInfo(hwnd) is { } i && i.hwndCapture != IntPtr.Zero;

    static GUITHREADINFO? ThreadInfo(IntPtr hwnd)
    {
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        var thread = GetWindowThreadProcessId(hwnd, out _);
        return thread != 0 && GetGUIThreadInfo(thread, ref info) ? info : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public Native.RECT rcCaret;
    }

    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
