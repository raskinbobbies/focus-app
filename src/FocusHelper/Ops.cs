using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using static FocusHelper.Native;

namespace FocusHelper;

/// The op list (docs/ELEVATED_APPS.md, "What the helper does") and its rules. Anything not here is
/// refused. Ops act only on adopted windows, and every op re-checks that the HWND is still the window
/// adopted (same pid and process start).
///
/// Locking: Gate guards the records only. No call that can wait on an app (SetWindowLongPtr on its
/// owner, SetWindowRgn, SetWindowPlacement, the Responsive probe) ever runs under Gate: ops decide under
/// Gate, act after it, and commit the result under Gate again. Give-backs, owner changes and region calls
/// always run on threads of their own; the pipe thread waits for an owner change at most OwnerWaitMs and
/// for a region call at most RgnWaitMs. So ReleaseAll, Stop, the hooks and the watcher never wait on a hung
/// app, and a hung app can stall the pipe thread's current op for that long at most. Messages to Focus are queued
/// under Gate and sent after it (Flush). The held record's disk writes never run under Gate (Records).
static class Ops
{
    sealed class Adopted
    {
        public IntPtr Hwnd, OriginalOwner, Host;
        public uint Pid, Thread;
        public long Start;
        public WINDOWPLACEMENT Placement;
        public bool HasPlacement, CanCrop;
        public bool Released; // given back (or destroyed): late results must undo, not commit
        // Crop state. Gen changes with every region call; one that finishes after a newer one started
        // can't know which landed last, so it marks the region Unknown and Give removes it anyway.
        public int CropTop, Gen, RgnPending;
        public bool RgnUnknown;
        public int MeasuredTop;
        public long MeasuredAt;
        public RECT MeasuredRect;
        public string? Exe; // from the process list when adopted (Native.ExeName), for the Hands off check
    }

    static readonly object Gate = new(), SlowLock = new();
    static readonly Dictionary<IntPtr, Adopted> Windows = [];
    static readonly Dictionary<IntPtr, long> Dropped = []; // hwnd -> tick the user dropped it on the helper's strip
    // The held record an earlier helper left (Records): windows it held that this one doesn't. Kept in the
    // record until this helper holds the window, shows it (ShowOrphan) or it is gone.
    static readonly Dictionary<IntPtr, Records.Entry> Carried = [];
    // Windows whose give-back thread is still running: they stay in the record until it ends (a hung app's may not).
    // Each give-back has its own token, so one that ends never removes a later one's (no Adopt or Reclaim of a window
    // still in here, so there should be none).
    static readonly Dictionary<IntPtr, GiveToken> Giving = [];
    sealed class GiveToken(Records.Entry entry) { public readonly Records.Entry Entry = entry; }
    static readonly HashSet<IntPtr> Rechecks = []; // DESTROY seen while the HWND still lived (Forget)
    // While the held record is unread (Records.Unread): windows this helper gave back, kept out of a late Carry.
    static readonly Dictionary<IntPtr, Records.Entry> GivenBack = [];
    // HWNDs with an owner change's thread still running, whichever record started it (a fresh Adopt given up on
    // is no longer in Windows): no other owner change starts for them until it ends. One at a time per window.
    static readonly HashSet<IntPtr> OwnerBusy = [];
    // The newest host a Rehost asked for while its window was busy: applied when the busy change ends.
    static readonly Dictionary<IntPtr, IntPtr> NextHost = [];
    static readonly List<Thread> SlowReleases = [];
    static readonly List<byte[]> Outbox = [];
    static volatile IntPtr[] _hosts = []; // read by the watcher without Gate
    static long _lastMeasure;
    const int DropValidMs = 5000, MeasureGapMs = 250, MeasureFreshMs = 1000;
    const int OwnerWaitMs = 1000; // under Focus's 2 s call timeout, with the 200 ms Responsive probe before it
    const int RgnWaitMs = 1000; // the same budget for a region call (Crop, Uncrop)
    const uint PlaceFlags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOMOVE | SWP_SHOWWINDOW | SWP_HIDEWINDOW | SWP_ASYNCWINDOWPOS;
    static readonly HashSet<string> ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "#32770"];
    // Admin shells stay out: wrong focus there turns into wrong keystrokes. Best effort: a terminal
    // not listed here (by window class or process name) isn't caught.
    static readonly HashSet<string> ConsoleClasses = ["ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "PseudoConsoleWindow",
        "mintty", "VirtualConsoleClass", "org.wezfurlong.wezterm"];
    static readonly HashSet<string> ConsoleHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "conhost.exe", "OpenConsole.exe", "WindowsTerminal.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "powershell_ise.exe",
        "mintty.exe", "ConEmu.exe", "ConEmu64.exe", "ConEmuC.exe", "ConEmuC64.exe", "wezterm-gui.exe", "alacritty.exe",
        "Tabby.exe", "Hyper.exe", "Code.exe", "Code - Insiders.exe", "code-insiders.exe", "bash.exe", "wsl.exe", "wt.exe",
        // IDEs with a built-in terminal
        "devenv.exe", "idea64.exe", "rider64.exe", "pycharm64.exe", "webstorm64.exe", "clion64.exe", "goland64.exe",
        "datagrip64.exe", "phpstorm64.exe", "rubymine64.exe", "Cursor.exe", "Windsurf.exe", "studio64.exe",
    };

#if HELPER_TEST
    const bool Test = true; // the smoke-test build (-p:HelperTest=true): never published or pinned
    static volatile bool _testInLoop; // TestLoop: stands in for the move loop (GUI_INMOVESIZE)
    static Status SetTestLoop(bool on) { _testInLoop = on; return Status.Ok; }
#else
    const bool Test = false;
#endif

    static volatile bool _closing;
    static int _inFlight;

    public static byte[]? Run(Request r, ReadOnlySpan<byte> m)
    {
        Interlocked.Increment(ref _inFlight);
        try { return _closing ? null : RunOne(r, m); } // stopping: the window is being given back
        finally { Interlocked.Decrement(ref _inFlight); }
    }

    /// Stop: no new op starts from here on.
    public static void Close() => _closing = true;

    /// Ops already running (a Crop or SetOwner still waiting on an app) get up to ms to finish, so any
    /// undo thread they start is in the list Stop then waits on.
    public static void WaitForOps(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref _inFlight) > 0 && sw.ElapsedMilliseconds < ms) Thread.Sleep(10);
    }

    static byte[]? RunOne(Request r, ReadOnlySpan<byte> m)
    {
        var (s, value) = r.Op switch
        {
            Op.Hello => (Status.Ok, Protocol.Version),
            Op.StripSetup => (Setup(r, m), 0),
#if HELPER_TEST
            Op.TestCursor => (Strip.SetTestCursor(r.A != 0, r.C, r.D), 0),
            Op.TestLoop => (SetTestLoop(r.A != 0), 0),
#endif
            Op.Adopt => (Adopt(r.Hwnd, (IntPtr)r.Arg), 0),
            Op.Rehost => (Rehost(r), 0),
            Op.Reclaim => (Locked(() => Reclaim(r)), 0),
            Op.ShowOrphan => (Locked(() => ShowOrphan(r.Hwnd)), 0),
            Op.Place or Op.Show => (Layout(r), 0),
            Op.TitleBarBottom => TitleBarBottom(r),
            Op.Crop => (Crop(r), 0),
            Op.Uncrop => (Uncrop(r), 0),
            Op.Release or Op.ReleaseHidden => (Locked(() => Find(r, out var w) ?? Give(w!, hidden: r.Op == Op.ReleaseHidden)), 0),
            Op.ReleaseAll => (Locked(() => ReleaseAllLocked(null)), 0),
            _ => (Locked(() => Refuse($"unknown op {(int)r.Op}")), 0),
        };
        Flush();
        // Layout calls are fire-and-forget; a failure there is only logged.
        return r.Op is Op.Place or Op.Show ? null : Protocol.Reply(r.Seq, s, value);
    }

    static T Locked<T>(Func<T> f)
    {
        lock (Gate) { var x = f(); NoteHosts(); return x; }
    }

    /// Under Gate: the adopted record for r.Hwnd, or why there is none.
    static Status? Find(Request r, out Adopted? w)
    {
        if (!Windows.TryGetValue(r.Hwnd, out w)) return Fail(r, Status.NotAdopted);
        // Only the give-backs for an app on the Hands off list, checked before StillSame opens its process. Until
        // Focus has sent its list, only the give-backs at all: a Reclaimed window may be on it.
        if (r.Op is not (Op.Release or Op.ReleaseHidden) && HandsOff.WhyHeld(w.Exe) is { } handsOff)
            return Refuse($"{r.Op} {r.Hwnd:x}: {handsOff}");
        if (!StillSame(w)) { Drop(w); return Fail(r, Status.Gone); }
        return null;
    }

    static Status Layout(Request r)
    {
        // Both calls are async (they never wait on the app), so they run under Gate: a give-back can't
        // slip in between the check and the call, and a hide can't land after the window was shown back.
        lock (Gate)
        {
            if (Find(r, out var w) is { } bad) return bad;
            var h = w!.Hwnd;
            if (r.Op == Op.Place && ((uint)r.Arg & ~PlaceFlags) != 0) return Refuse($"Place flags {r.Arg:x}");
            // No SW_RESTORE: it activates. A minimized window comes back with SW_SHOWNOACTIVATE.
            if (r.Op == Op.Show && r.A is not (SW_HIDE or SW_SHOWNA or SW_SHOWNOACTIVATE)) return Refuse($"Show {r.A}");
            if (r.Op == Op.Show) { ShowWindowAsync(h, r.A); return Status.Ok; }
            // Always NOACTIVATE, whatever Focus asked: activating an admin window is how keystrokes meant for
            // Focus would land in the admin app (the reason there is no Activate op). Without NOZORDER it still
            // goes to HWND_TOP of its z-order band (Focus's Raise), which needs no activation.
            return SetWindowPos(h, IntPtr.Zero, r.A, r.B, r.C, r.D, (uint)r.Arg | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS) ? Status.Ok : Fail(r, Status.Failed);
        }
    }

    /// What the helper's strip shows (labels are display text only); it applies from the next drag.
    static Status Setup(Request r, ReadOnlySpan<byte> m)
    {
        var s = StripSetup.Parse(r, m, out var why);
        if (s == null) return Locked(() => Refuse($"strip setup: {why}"));
        if (s.Targets.Length > 0)
        {
            HandsOff.Set(s.HandsOff); // before the strip it comes with can follow a drag
            Program.ListArrived(); // the drag hook goes in now, not before (NoteDragStart)
        }
        Strip.Configure(s.Targets.Length == 0 ? null : s);
        return Status.Ok;
    }

    /// A real drag: the window's thread is in its move/size loop for it, with a mouse button physically
    /// down. If the helper may adopt the window, its strip follows the drag (Strip.Track).
    /// Before Focus's Hands off list arrives no drag is followed at all (the hook isn't even in yet): with no list,
    /// HandsOffPid can't tell a listed app, and WhyNot would open its process.
    public static void NoteDragStart(IntPtr hwnd, uint thread)
    {
        if (!HandsOff.Received) return;
        if (GetAncestor(hwnd, GA_ROOT) != hwnd || ThreadOf(hwnd) != thread) return;
        if (!Test && (GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0 && (GetAsyncKeyState(VK_RBUTTON) & 0x8000) == 0) return;
        if (!InMoveSize(hwnd, thread)) return; // a forged START: no move loop
        lock (Gate) if (Windows.ContainsKey(hwnd) || Giving.ContainsKey(hwnd)) return; // held already, or its give-back still runs
        if (HandsOffPid(PidOf(hwnd)) is { } handsOff)
        {
            lock (Gate) Outbox.Add(Protocol.Log($"FocusHelper: drag of {hwnd:x} not followed: {handsOff}"));
            Flush();
            return;
        }
        if (WhyNot(hwnd, handsOffChecked: true) == null) Strip.Track(hwnd, thread);
    }

    /// Why the process is left alone (HandsOff.Why), or null. Opens no process: the name comes from a Toolhelp32
    /// snapshot, taken only while the list isn't empty.
    static string? HandsOffPid(uint pid) => HandsOff.Any ? HandsOff.Why(ExeName(pid)) : null;

    /// MOVESIZEEND: only noted, never waited on here (a flood of forged ENDs must not stall the pump).
    /// Strip decides whether it was the real end and a drop on one of its own targets.
    public static void NoteDrop(IntPtr hwnd, uint thread)
    {
        if (GetAncestor(hwnd, GA_ROOT) == hwnd && ThreadOf(hwnd) == thread) Strip.NoteEnd(hwnd);
    }

    public static void NoteStripShown(IntPtr hwnd)
    {
        lock (Gate) Outbox.Add(Protocol.Evt(Event.StripShown, hwnd));
        Flush();
    }

    /// The user dropped hwnd on target `target` of the helper's own strip: Adopt may follow within 5 s.
    public static void NoteDropped(IntPtr hwnd, int target)
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            foreach (var k in new List<IntPtr>(Dropped.Keys))
                if (now - Dropped[k] > DropValidMs) Dropped.Remove(k);
            Dropped[hwnd] = now;
            Outbox.Add(Protocol.Evt(Event.Dropped, hwnd, target));
        }
        Flush();
    }

    /// Is the window's thread in its move/size loop for it? Only a real drag puts it there. Any process
    /// can raise MOVESIZESTART/END for any window, and Windows then reports the window's own thread as
    /// the event's thread (seen in the 1c smoke test), so the event alone proves nothing.
    public static bool InMoveSize(IntPtr hwnd, uint thread)
    {
#if HELPER_TEST
        return _testInLoop;
#else
        var gi = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(thread, ref gi) && (gi.flags & GUI_INMOVESIZE) != 0 && gi.hwndMoveSize == hwnd;
#endif
    }

    /// Under Gate: why Adopt refuses (null: it may go ahead). take: use up the drop.
    static string? AdoptCheck(IntPtr h, IntPtr host, bool take)
    {
        if (HostOk(host) is { } hostWhy) return hostWhy;
        if (OwnerBusy.Contains(h)) return BusyWhy;
        // A give-back thread still runs for it (a slow SetWindowPlacement): adopting now would race it.
        if (Giving.ContainsKey(h)) return "its give-back is still waiting on the app";
        if (Windows.TryGetValue(h, out var known))
        {
            // Held already, so WhyNot below is skipped: re-owning moves it, so the Hands off check goes first here
            // too (before StillSame opens its process).
            if (HandsOff.WhyHeld(known.Exe) is { } handsOff) return handsOff;
            if (StillSame(known)) return null; // adopted already: re-own
        }
        // Both before WhyNot, which opens the window's process: no list, or no drop the helper saw (one it followed
        // after the list came), and nothing is opened.
        if (!HandsOff.Received) return "no Hands off list yet";
        // No exception for the session's first drop, which happens before the helper starts (the
        // UAC prompt comes after it): Focus asks the user to drop the window again.
        if (!Dropped.TryGetValue(h, out var at) || Environment.TickCount64 - at > DropValidMs)
            return "the helper didn't see it dropped on its strip";
        if (WhyNot(h) is { } why) return why;
        if (take) Dropped.Remove(h);
        return null;
    }

    static Status Adopt(IntPtr h, IntPtr host)
    {
        // Checked first, so the app is asked nothing about a window that is refused anyway. The probe runs off
        // Gate (a hung app takes its full 200 ms), and everything is checked again under Gate after it.
        lock (Gate) if (AdoptCheck(h, host, take: false) is { } early) return Refuse(early);
        if (!Responsive(h)) lock (Gate) return Refuse("the app isn't responding");
        Adopted w;
        var fresh = false;
        lock (Gate)
        {
            if (AdoptCheck(h, host, take: true) is { } why) return Refuse(why);
            if (Windows.TryGetValue(h, out var known) && StillSame(known)) w = known; // adopted already: re-own
            else
            {
                var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
                var pid = PidOf(h);
                w = new Adopted
                {
                    Hwnd = h, Pid = pid, Thread = ThreadOf(h), Start = StartTime(pid), Exe = ExeName(pid), OriginalOwner = GetWindowLongPtrW(h, GWLP_HWNDPARENT),
                    HasPlacement = GetWindowPlacement(h, ref wp) && wp.rcNormal.Width > 0 && wp.rcNormal.Height > 0,
                    CanCrop = GetWindowRgnBox(h, out _) == RGN_ERROR, // the app has no region of its own
                };
                w.Placement = wp;
                if (w.Start == 0) return Refuse("can't read its process");
                Windows[h] = w;
                fresh = true;
            }
        }
        var s = SetOwner(w, host, undoLate: fresh);
        if (s != Status.Ok && fresh)
            lock (Gate) if (Windows.TryGetValue(h, out var x) && x == w && w.Host == IntPtr.Zero) { Windows.Remove(h); w.Released = true; }
        // Held now (SetOwnerNow saved it under Gate): on disk before Focus hears Ok, off Gate, one try (FocusHelper-9).
        // This narrows the gap, not closes it: a kill between the owner change and this write still loses the entry,
        // and while an earlier helper's record is unread WriteNow writes nothing (the writer does, once it is read).
        if (s == Status.Ok && fresh) Records.WriteNow(tries: 1);
        return s;
    }

    static Status Rehost(Request r)
    {
        Adopted? w;
        lock (Gate)
        {
            if (Find(r, out w) is { } bad) return bad;
            if (HostOk((IntPtr)r.Arg) is { } why) return Refuse(why);
            // An owner change for it still waits on the app: the newest host asked for is applied when it ends
            // (SetOwner), so two quick moves during a hang end on the second. The reply can't wait for that.
            if (OwnerBusy.Contains(w!.Hwnd))
            {
                NextHost[w.Hwnd] = (IntPtr)r.Arg;
                Outbox.Add(Protocol.Log($"FocusHelper: Rehost {w.Hwnd:x}: an owner change is still waiting on the app; this host follows it"));
                return Status.Failed;
            }
        }
        if (!Responsive(w.Hwnd)) lock (Gate) return Refuse("the app isn't responding"); // off Gate, as in Adopt
        return SetOwner(w, (IntPtr)r.Arg);
    }

    /// Under Gate. A restarted helper holds nothing, but a window the one before adopted is still owned by
    /// Focus, and Focus can't give it back itself (UIPI). It is re-adopted without a drag only if its owner
    /// now is a top-level window of the Focus process this helper serves, which only a helper (or the app
    /// itself) can have set. The give-back placement comes from Focus's record of the first adoption: no
    /// more than Place already allows on a held window. Its original owner isn't known any more, so it goes
    /// back unowned, as it was when the user dropped it (Adopt takes only unowned windows).
    static Status Reclaim(Request r)
    {
        var h = r.Hwnd;
        // No app's process is opened before Focus's Hands off list is in (Focus sends it before any Reclaim).
        if (!HandsOff.Received) return Refuse("reclaim: no Hands off list yet");
        if (Windows.TryGetValue(h, out var known) && StillSame(known)) return Status.Ok;
        if (OwnerBusy.Contains(h)) return Refuse(BusyWhy); // a given-up Adopt's late write or undo may still land
        // Its give-back still waits on the app (a hung one): held again now, each Release would start one more.
        if (Giving.ContainsKey(h)) return Refuse("its give-back is still waiting on the app");
        // A listed app (put on the list since it was held) is taken back only to be given back: none of the checks
        // that open its process. The start time read below is the one open it gets: StillSame trusts it after.
        var exe = ExeName(PidOf(h));
        if (WhyNot(h, reclaim: true, noOpen: HandsOff.Why(exe) != null) is { } why) return Refuse(why);
        var owner = GetWindow(h, GW_OWNER);
        if (HostOk(owner) is { } hostWhy) return Refuse($"not owned by Focus: {hostWhy}");
        if (r.A is < -32768 or > 32767 || r.B is < -32768 or > 32767 || r.C is <= 0 or > 32767 || r.D is <= 0 or > 32767 || r.Arg is < 0 or > 2)
            return Refuse("placement out of range");
        var pid = PidOf(h);
        var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        var has = GetWindowPlacement(h, ref wp);
        wp.rcNormal = new RECT { Left = r.A, Top = r.B, Right = r.A + r.C, Bottom = r.B + r.D };
        wp.showCmd = r.Arg switch { 1 => SW_SHOWMINIMIZED, 2 => SW_SHOWMAXIMIZED, _ => SW_SHOWNOACTIVATE };
        // CanCrop false: a region on it now may be the app's or a dead helper's, and nobody can tell.
        // TODO(title-bar cover step): a dead helper's crop survives here (no RgnUnknown, so Give never removes it).
        var w = new Adopted { Hwnd = h, Pid = pid, Thread = ThreadOf(h), Start = StartTime(pid), Exe = exe, Host = owner, HasPlacement = has, Placement = wp };
        if (w.Start == 0) return Refuse("can't read its process");
        Windows[h] = w;
        return Status.Ok;
    }

    /// Under Gate. Focus died with a held window hidden (its host minimized): Windows set the owner to 0 and
    /// left it hidden, and Focus can't show it (UIPI). Its next start asks the user to start the helper for
    /// that, in orphan mode (the start argument `orphans`, only from that offer). Only SW_SHOWNA, only on a
    /// hidden window an earlier helper held (the held record: same HWND, pid and process start), that passes
    /// the drop filter bar visibility, only in orphan mode, in the first 60 s after the helper started and at
    /// most 32 times: a window its app hid on purpose, or a helper started for a drop, never shows one.
    static Status ShowOrphan(IntPtr h)
    {
        if (!Program.Orphans) return Refuse("show orphan: not started for orphans");
        if (!HandsOff.Received) return Refuse("show orphan: no Hands off list yet");
        if (Born == 0 || Environment.TickCount64 - Born > 60_000 || _orphansShown >= 32) return Refuse("show orphan: too late");
        if (Windows.ContainsKey(h)) return Refuse("show orphan: adopted");
        if (!Carried.TryGetValue(h, out var e) || PidOf(h) != e.Pid) return Refuse("show orphan: no helper held it");
        // A listed app: only the start-time check opens its process (the give-back exception), none of WhyNot's.
        var listed = HandsOff.Why(ExeName(e.Pid)) != null;
        if (StartTime(e.Pid) != e.Start) return Refuse("show orphan: no helper held it");
        if (WhyNot(h, hidden: true, noOpen: listed) is { } why) return Refuse(why);
        if (IsWindowVisible(h)) return Refuse("show orphan: not hidden");
        _orphansShown++;
        Carried.Remove(h); // shown: no longer an orphan
        ShowWindowAsync(h, SW_SHOWNA);
        return Status.Ok;
    }

    /// After the client check: the record an earlier helper left, without the windows that are gone.
    public static void LoadRecords()
    {
        var list = Records.Open(out var why);
        if (why != null) Program.Log($"held record: {why}");
        if (list != null) Carry(list); // null: unread for now, the writer reads it before its first write
    }

    /// What an earlier helper left (at load, or read late by Records' writer), without the windows that are
    /// gone or held by this helper now. NoteHosts then saves a record that keeps them.
    public static void Carry(List<Records.Entry> list)
    {
        lock (Gate)
        {
            // Not those held now, nor those this helper held and gave back (a late read finds them in an earlier
            // helper's record, but they are no orphans now). By HWND and pid only: this runs before Focus's Hands off
            // list is in, so it opens no process (no start time). ShowOrphan checks the start time before it shows one;
            // an entry whose pid was reused for the same HWND stays until a later load finds the window gone.
            foreach (var e in list)
                if (!Windows.ContainsKey(e.Hwnd) && !(GivenBack.TryGetValue(e.Hwnd, out var g) && g == e)
                    && IsWindow(e.Hwnd) && PidOf(e.Hwnd) == e.Pid) Carried[e.Hwnd] = e;
            GivenBack.Clear(); // needed only until the record is read
            Records.MarkRead();
            NoteHosts();
        }
    }

    /// Stop: the record once more, now. Windows given back are out of it; what is still held, still being given
    /// back (a hung app) or carried from an earlier helper stays, so no orphan's entry is lost.
    public static void SaveRecordsNow()
    {
        // The list is handed over under Gate, so a give-back that ends after it (Save) replaces it, never the other
        // way round; the disk write runs off Gate.
        lock (Gate) Records.Final(RecordList());
        Records.WriteNow();
    }
    static long Born; // set at start (NoteStart), not by a lazy static initializer
    static int _orphansShown;
    public static void NoteStart() => Born = Environment.TickCount64;

    /// Why this window may not be adopted; null if it may. hidden: it may be hidden (ShowOrphan). reclaim:
    /// it may also be owned and untitled (Reclaim checks its owner itself).
    /// handsOffChecked: the caller ran the Hands off check just now (NoteDragStart), so no second snapshot.
    /// noOpen: a listed app's Reclaim: only the checks that open no process.
    static string? WhyNot(IntPtr h, bool hidden = false, bool reclaim = false, bool handsOffChecked = false, bool noOpen = false)
    {
        if (!IsWindow(h)) return "not a window";
        if (GetAncestor(h, GA_ROOT) != h || (GetWindowLongPtrW(h, GWL_STYLE) & WS_CHILD) != 0) return "not top-level";
        if ((!hidden && !reclaim && !IsWindowVisible(h)) || (GetWindowLongPtrW(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0
            || (!reclaim && GetWindowTextLengthW(h) == 0))
            return "not an app window";
        if (!reclaim && GetWindow(h, GW_OWNER) != IntPtr.Zero) return "owned";
        var pid = PidOf(h);
        if (pid == GetCurrentProcessId() || pid == Program.FocusPid) return "a Focus window";
        // Before anything below opens its process. Not for the crash give-backs (ShowOrphan, Reclaim), as in Focus.
        if (!hidden && !reclaim && !handsOffChecked && HandsOffPid(pid) is { } handsOff) return handsOff;
        var cls = ClassName(h);
        if (ShellClasses.Contains(cls)) return $"shell or dialog ({cls})";
        if (noOpen) return null;
        if (ConsoleClasses.Contains(cls) || ConsoleHosts.Contains(System.IO.Path.GetFileName(ImageOf(pid)))) return "admin console or terminal";
        var il = Integrity(pid);
        if (il < 0x3000 && !Test) return "not elevated"; // Focus holds those itself
        if (il >= 0x4000) return "system-level";
        return null;
    }

    static string ImageOf(uint pid)
    {
        var p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if (p == IntPtr.Zero) return "";
        try { return ImagePath(p); } finally { CloseHandle(p); }
    }

    /// The owner must be a top-level window of the Focus process we serve.
    static string? HostOk(IntPtr host) =>
        IsWindow(host) && PidOf(host) == Program.FocusPid && GetAncestor(host, GA_ROOT) == host ? null : "host is not a Focus window";

    /// Off Gate: setting the owner can wait on the app (one that hangs after the Responsive probe), so it runs
    /// on a thread of its own, one per window at a time, and the pipe thread waits at most OwnerWaitMs. A write
    /// that lands later is undone if undoLate (a fresh Adopt, which Focus was told failed and which Adopt then
    /// drops); otherwise it commits, since the window is owned by host then (Rehost).
    static Status SetOwner(Adopted w, IntPtr host, bool undoLate = false)
    {
        lock (Gate)
        {
            if (w.Released) return Status.Failed;
            if (!OwnerBusy.Add(w.Hwnd)) return Refuse(BusyWhy);
            NextHost.Remove(w.Hwnd);
        }
        var call = new OwnerCall();
        Background(() =>
        {
            var (c, target, undo) = (call, host, undoLate);
            try
            {
                while (true)
                {
                    SetOwnerNow(w, target, c, undo);
                    c.Ended.Set();
                    lock (Gate)
                    {
                        // A Rehost that came while this waited: its host now, unless the window went meanwhile.
                        if (!NextHost.Remove(w.Hwnd, out var next) || w.Released || !Windows.TryGetValue(w.Hwnd, out var cur) || cur != w
                            || next == w.Host || HostOk(next) != null)
                            return;
                        (c, target, undo) = (new OwnerCall(), next, false);
                    }
                }
            }
            finally
            {
                lock (Gate) { OwnerBusy.Remove(w.Hwnd); NextHost.Remove(w.Hwnd); }
                call.Ended.Set();
            }
        });
        call.Ended.Wait(OwnerWaitMs);
        lock (Gate)
        {
            if (call.Done) return call.Result;
            call.Abandoned = true;
            Outbox.Add(Protocol.Log($"FocusHelper: owner change {w.Hwnd:x}: the app hasn't answered; it ends on its own"));
            return Status.Failed;
        }
    }

    const string BusyWhy = "an owner change for it is still waiting on the app";

    /// One SetOwner: Done, Result and Abandoned under Gate.
    sealed class OwnerCall
    {
        public readonly ManualResetEventSlim Ended = new(false);
        public bool Done, Abandoned;
        public Status Result = Status.Failed;
    }

    /// On SetOwner's thread. If the window was given back meanwhile (or SetOwner gave up on a fresh Adopt),
    /// the owner goes back again, so a late write never leaves it owned by Focus.
    static void SetOwnerNow(Adopted w, IntPtr host, OwnerCall call, bool undoLate)
    {
        SetWindowLongPtrW(w.Hwnd, GWLP_HWNDPARENT, host);
        var ok = GetWindowLongPtrW(w.Hwnd, GWLP_HWNDPARENT) == host;
        bool undo;
        lock (Gate)
        {
            undo = w.Released || (undoLate && call.Abandoned);
            if (ok && !undo) { w.Host = host; NoteHosts(); }
            call.Done = true;
            call.Result = ok && !undo ? Status.Ok : Status.Failed;
        }
        if (undo) SetWindowLongPtrW(w.Hwnd, GWLP_HWNDPARENT, OwnerToRestore(w)); // on this thread already
    }

    static IntPtr OwnerToRestore(Adopted w)
    {
        var o = w.OriginalOwner;
        return o != IntPtr.Zero && IsWindow(o) && PidOf(o) == w.Pid ? o : IntPtr.Zero;
    }

    static (Status, int) TitleBarBottom(Request r)
    {
        lock (Gate) // Measure is bounded (SendMessageTimeout, 150 ms budget, rate-limited)
        {
            if (Find(r, out var w) is { } bad) return (bad, 0);
            return Measure(w!) is { } top ? (Status.Ok, top) : (Status.Failed, 0);
        }
    }

    /// Under Gate. The title-bar probe, at most once per MeasureGapMs across all windows. The result
    /// is kept for Crop.
    static int? Measure(Adopted w)
    {
        var now = Environment.TickCount64;
        if (now - _lastMeasure < MeasureGapMs) { Outbox.Add(Protocol.Log("FocusHelper: TitleBarBottom: too soon, try again")); return null; }
        _lastMeasure = now;
        if (TitleBar.Measure(w.Hwnd) is not { } top || !GetWindowRect(w.Hwnd, out var r)) return null;
        (w.MeasuredTop, w.MeasuredAt, w.MeasuredRect) = (top, Environment.TickCount64, r);
        return top;
    }

    /// Cut off the top rows only, and only the number the helper measured itself (just now, on this
    /// window at this size): an arbitrary region could leave one button showing under a Medium overlay.
    static Status Crop(Request r)
    {
        var top = r.A;
        Adopted? w;
        int gen;
        lock (Gate)
        {
            if (Find(r, out w) is { } bad) return bad;
            if (!w!.CanCrop) return Refuse("the app has its own region");
            var fresh = Environment.TickCount64 - w.MeasuredAt <= MeasureFreshMs && GetWindowRect(w.Hwnd, out var wr)
                && wr.Width == w.MeasuredRect.Width && wr.Height == w.MeasuredRect.Height;
            var measured = fresh ? w.MeasuredTop : Measure(w);
            if (top <= 0 || measured != top) return Refuse($"crop {top} is not the measured title bar");
            if (w.CropTop == top && w.RgnPending == 0 && !w.RgnUnknown) return Status.Ok;
            if (RegionBusy(w)) return Status.Refused;
            if (w.CropTop == 0 && w.RgnPending == 0 && !w.RgnUnknown && GetWindowRgnBox(w.Hwnd, out _) != RGN_ERROR)
            { w.CanCrop = false; return Refuse("the app set its own region"); }
            gen = ++w.Gen;
            w.RgnPending++;
        }
        return RegionCall(w, gen, top);
    }

    static Status Uncrop(Request r)
    {
        Adopted? w;
        int gen;
        lock (Gate)
        {
            if (Find(r, out w) is { } bad) return bad;
            if (w!.CropTop == 0 && w.RgnPending == 0 && !w.RgnUnknown) return Status.Ok;
            if (RegionBusy(w)) return Status.Refused;
            gen = ++w.Gen;
            w.RgnPending++;
        }
        return RegionCall(w, gen, 0);
    }

    /// Under Gate: one region call per window at a time. One the app hasn't answered (RegionCall gave up
    /// on it) holds the next off until it ends, so a hung app ties up one thread, not one per request.
    static bool RegionBusy(Adopted w)
    {
        if (w.RgnPending == 0) return false;
        Refuse("a region call for it is still waiting on the app");
        return true;
    }

    /// Off Gate, after the op took its gen. SetWindowRgn waits on the app's thread, so it runs only if the
    /// app answers the Responsive probe, and then on a thread of its own: the pipe thread waits at most
    /// RgnWaitMs, so one app that hangs mid-call can't stall every other op. A call that ends later still
    /// commits (or undoes, if the window was given back meanwhile) through EndRegionCall.
    static Status RegionCall(Adopted w, int gen, int cropTop)
    {
        if (!Responsive(w.Hwnd))
        {
            EndRegionCall(w, gen, ok: false, 0); // nothing was called: just ends the pending count
            lock (Gate) return Refuse("the app isn't responding");
        }
        var done = new ManualResetEventSlim(false);
        var result = false;
        Background(() =>
        {
            try
            {
                var rgn = cropTop == 0 ? IntPtr.Zero : CreateRectRgn(0, cropTop, 32767, 32767); // to any size: only the top is cut
                var ok = (cropTop == 0 || rgn != IntPtr.Zero) && SetWindowRgn(w.Hwnd, rgn, 1) != 0; // the system owns rgn once set
                if (!ok && rgn != IntPtr.Zero) DeleteObject(rgn);
                result = EndRegionCall(w, gen, ok, ok ? cropTop : 0);
            }
            finally { done.Set(); }
        });
        if (done.Wait(RgnWaitMs)) return result ? Status.Ok : Status.Failed;
        lock (Gate) Outbox.Add(Protocol.Log($"FocusHelper: region {w.Hwnd:x}: the app hasn't answered; it ends on its own"));
        return Status.Failed;
    }

    /// Commit a region call under Gate. Only the newest call sets CropTop; an older one that finishes
    /// late marks the region Unknown. If the window was given back meanwhile, remove the region again.
    static bool EndRegionCall(Adopted w, int gen, bool ok, int cropTop)
    {
        bool undo;
        lock (Gate)
        {
            w.RgnPending--;
            undo = w.Released && ok && cropTop != 0;
            if (w.Gen != gen) w.RgnUnknown = true;
            else if (ok) { w.CropTop = cropTop; w.RgnUnknown = false; }
        }
        if (undo) Background(() => SetWindowRgn(w.Hwnd, IntPtr.Zero, 1));
        return ok && !undo;
    }

    /// Under Gate: Focus's give-back, done on a thread of its own: crop off, original owner (if it still
    /// exists and belongs to the same app), saved placement, shown without activating (or left hidden).
    static Status Give(Adopted w, bool hidden)
    {
        Windows.Remove(w.Hwnd);
        w.Released = true;
        var uncrop = w.CropTop != 0 || w.RgnPending > 0 || w.RgnUnknown;
        var entry = new Records.Entry(w.Hwnd, w.Pid, w.Start);
        var token = new GiveToken(entry);
        if (w.Host != IntPtr.Zero) Giving[w.Hwnd] = token;
        if (Records.Unread && GivenBack.Count < 256) GivenBack[w.Hwnd] = entry; // for a late read (Carry)
        Background(() =>
        {
            try { GiveBack(w, hidden, uncrop); }
            finally
            {
                lock (Gate) if (Giving.TryGetValue(w.Hwnd, out var g) && ReferenceEquals(g, token)) { Giving.Remove(w.Hwnd); NoteHosts(); }
            }
        });
        return Status.Ok;
    }

    /// Off Gate, on a thread of its own: the give-back's calls, which may wait on the app.
    static void GiveBack(Adopted w, bool hidden, bool uncrop)
    {
        if (uncrop) SetWindowRgn(w.Hwnd, IntPtr.Zero, 1);
        SetWindowLongPtrW(w.Hwnd, GWLP_HWNDPARENT, OwnerToRestore(w));
        if (!w.HasPlacement) { if (!hidden) ShowWindowAsync(w.Hwnd, SW_SHOWNA); return; }
        var wp = w.Placement;
        wp.showCmd = hidden ? SW_HIDE : wp.showCmd switch
        {
            SW_SHOWMINIMIZED or SW_MINIMIZE or SW_SHOWMINNOACTIVE => SW_SHOWMINNOACTIVE,
            // SW_SHOWMAXIMIZED activates. A window that is still maximized shows as it is (SW_SHOWNA);
            // one that isn't comes back restored, since no ShowWindow command maximizes without activating.
            SW_SHOWMAXIMIZED => IsZoomed(w.Hwnd) ? SW_SHOWNA : SW_SHOWNOACTIVATE,
            _ => SW_SHOWNOACTIVATE,
        };
        if (!SetWindowPlacement(w.Hwnd, in wp) && !hidden) ShowWindowAsync(w.Hwnd, SW_SHOWNA);
    }

    /// Calls that may wait on an app, on a thread of their own. Stop waits for them, bounded.
    static void Background(Action a)
    {
        var t = new Thread(() => { try { a(); } catch { } }) { IsBackground = true };
        lock (SlowLock)
        {
            SlowReleases.RemoveAll(x => !x.IsAlive);
            SlowReleases.Add(t);
        }
        t.Start();
    }

    public static void WaitForSlowReleases(int ms)
    {
        Thread[] ts;
        lock (SlowLock) ts = [.. SlowReleases];
        var sw = Stopwatch.StartNew();
        foreach (var t in ts) t.Join(Math.Max(0, ms - (int)sw.ElapsedMilliseconds));
    }

    public static void ReleaseAll(Event? why)
    {
        Locked(() => ReleaseAllLocked(why));
        Flush();
    }

    static Status ReleaseAllLocked(Event? why)
    {
        foreach (var w in new List<Adopted>(Windows.Values))
        {
            if (StillSame(w)) Give(w, hidden: false);
            else { Windows.Remove(w.Hwnd); w.Released = true; }
            if (why is { } e) Outbox.Add(Protocol.Evt(e, w.Hwnd));
        }
        return Status.Ok;
    }

    /// The watcher's check, without Gate.
    public static bool AnyHostHung()
    {
        foreach (var h in _hosts)
            if (IsWindow(h) && IsHungAppWindow(h)) return true;
        return false;
    }

    /// Under Gate, after any change to the records: the hosts for the watcher, and the held record (Records),
    /// which lists every window held (owner set) and what is left of an earlier helper's.
    static void NoteHosts()
    {
        var hosts = new HashSet<IntPtr>();
        foreach (var w in Windows.Values) if (w.Host != IntPtr.Zero) hosts.Add(w.Host);
        _hosts = [.. hosts];
        Records.Save(RecordList());
    }

    /// Under Gate: held windows (owner set), then those still being given back, then the carried ones.
    static List<Records.Entry> RecordList()
    {
        var record = new List<Records.Entry>();
        void Add(Records.Entry e) { if (record.Count < Records.MaxEntries && !record.Exists(x => x.Hwnd == e.Hwnd)) record.Add(e); }
        foreach (var w in Windows.Values)
        {
            Carried.Remove(w.Hwnd); // held by this helper now
            if (w.Host != IntPtr.Zero) Add(new(w.Hwnd, w.Pid, w.Start));
        }
        foreach (var g in Giving.Values) Add(g.Entry);
        foreach (var e in Carried.Values) Add(e);
        return record;
    }

    /// EVENT_OBJECT_DESTROY for an adopted HWND, with the thread recorded at Adopt: the window is gone, so
    /// is its record. Anyone can raise the event, with the window's own thread (InMoveSize), so it counts
    /// only once the HWND is really gone or reused: a forged one must not make the helper forget a window
    /// without giving it back. A real one can come just before the HWND dies: a live one is looked at
    /// again for up to 2 s, off the pump.
    public static void Forget(IntPtr h, uint thread, bool waited = false)
    {
        if (IsWindow(h) && ThreadOf(h) == thread)
        {
            lock (Gate)
            {
                if (waited) { Rechecks.Remove(h); return; } // still there after 2 s: forged
                // Only windows the helper knows, one look at a time (a forged flood starts no threads).
                if ((!Windows.ContainsKey(h) && !Dropped.ContainsKey(h)) || !Rechecks.Add(h)) return;
            }
            Background(() => { for (var i = 0; i < 20 && IsWindow(h); i++) Thread.Sleep(100); Forget(h, thread, true); });
            return;
        }
        lock (Gate)
        {
            Rechecks.Remove(h);
            Dropped.Remove(h);
            if (Windows.TryGetValue(h, out var w) && w.Thread == thread) { Drop(w); NoteHosts(); }
        }
        Flush();
    }

    static void Drop(Adopted w)
    {
        Windows.Remove(w.Hwnd);
        w.Released = true;
        Outbox.Add(Protocol.Evt(Event.Gone, w.Hwnd));
    }

    /// The window is still the one held: HWND, pid and process start. For a Hands off app (HandsOff.OpenAtGiveBack
    /// false) the start time read when it was taken (Reclaim, or Adopt before it was listed) stands, so giving it back
    /// opens its process no more (FocusHelper-9, owner 2026-12-07): HWND and pid only, which open nothing.
    static bool StillSame(Adopted w) =>
        IsWindow(w.Hwnd) && PidOf(w.Hwnd) == w.Pid && (!HandsOff.OpenAtGiveBack(w.Exe) || StartTime(w.Pid) == w.Start);

    static Status Refuse(string why)
    {
        Outbox.Add(Protocol.Log($"FocusHelper: refused: {why}"));
        return Status.Refused;
    }

    static Status Fail(Request r, Status s)
    {
        Outbox.Add(Protocol.Log($"FocusHelper: {r.Op} {r.Hwnd:x}: {s}"));
        return s;
    }

    /// Send what was queued under Gate, now that it is released (a write may wait up to 500 ms).
    static void Flush()
    {
        byte[][] out_;
        lock (Gate) { out_ = [.. Outbox]; Outbox.Clear(); }
        foreach (var m in out_) Program.Send(m);
    }
}
