using System.Runtime.InteropServices;

namespace FocusApp;

/// The Hands off gate (Decision 18). Every place Focus would open, hook, ask, draw or hold another app's window
/// or process asks first, and does nothing for an app on the list. The check opens nothing: window → pid
/// (GetWindowThreadProcessId) → exe name from a cached Toolhelp32 snapshot (ExeNameCache).
public static class HandsOff
{
    const uint TH32CS_SNAPPROCESS = 0x2;
    static readonly IntPtr Invalid = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static readonly ExeNameCache Names = new(TimedSnapshot, () => Environment.TickCount64);

    // For the count of snapshots logged every PerfRules.SnapshotLogEveryMs (sweep-perf 3: measured before any check
    // moves). Touched only inside ExeNameCache's lock.
    static long _snapTicks, _snapLoggedAt = Environment.TickCount64;
    static int _snapLogged;

    /// Snapshot, timed. The line is written off this thread: the cache's lock is held here.
    static IReadOnlyDictionary<uint, string> TimedSnapshot()
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var names = Snapshot();
        _snapTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
        var now = Environment.TickCount64;
        if (!PerfRules.SnapshotLogDue(_snapLoggedAt, now)) return names;
        var count = Names.Snapshots + 1 - _snapLogged; // this one is counted once it returns
        var line = $"hands off: {count} process snapshots in {(now - _snapLoggedAt) / 60000} min, "
            + $"{_snapTicks * 1000 / System.Diagnostics.Stopwatch.Frequency} ms in all";
        (_snapLogged, _snapLoggedAt, _snapTicks) = (Names.Snapshots + 1, now, 0);
        ThreadPool.QueueUserWorkItem(_ => Store.Log(line));
        return names;
    }

    /// Every process's exe name by pid, read now, without a lock. Empty if the process list can't be read.
    internal static IReadOnlyDictionary<uint, string> Snapshot()
    {
        var names = new Dictionary<uint, string>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == Invalid) return names;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                names[e.th32ProcessID] = e.szExeFile;
        }
        finally { CloseHandle(snap); }
        return names;
    }

    /// The exe file name of a running process ("notepad.exe"), or null. Opens no process.
    public static string? ExeName(uint pid, long maxAgeMs = ExeNameCache.MaxAgeMs) => Names.Of(pid, maxAgeMs);

    static HandsOffList List => Settings.Current.HandsOffApps;

    /// The process is on the Hands off list. Focus's own process never is.
    public static bool Pid(uint pid, long maxAgeMs = ExeNameCache.MaxAgeMs) =>
        pid != 0 && pid != Environment.ProcessId && List.Any && List.Matches(Names.Of(pid, maxAgeMs));

    /// As Pid, but a process whose exe name can't be read counts too (fail-closed) while anything is on the list.
    /// Focus's own process never counts.
    public static bool PidOrUnknown(uint pid, long maxAgeMs = ExeNameCache.MaxAgeMs) =>
        pid != 0 && pid != Environment.ProcessId && List.Any && List.MatchesOrUnknown(Names.Of(pid, maxAgeMs));

    /// The window's process is on the Hands off list.
    public static bool Window(IntPtr hwnd) => hwnd != IntPtr.Zero && Pid(Native.GetPid(hwnd));

    /// As Window, but a window whose exe name can't be read counts too: only for work Focus can skip (the pill's
    /// taskbar and full-screen checks, log lines).
    public static bool WindowOrUnknown(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && List.Any && Native.GetPid(hwnd) is var pid and not 0 /* gone */
        && pid != Environment.ProcessId && List.MatchesOrUnknown(Names.Of(pid));

    /// As WindowOrUnknown, with why (ZSeen), and null once it's gone: only its pid and exe name are looked up.
    /// heldPid: the pid it was held with, 0 if it isn't held. maxAgeMs: how old its name may be (ExeNameCache): less
    /// for a window that just appeared, so a pid reused since the last snapshot reads its new name.
    public static ZSeen? Look(IntPtr hwnd, uint heldPid, long maxAgeMs = ExeNameCache.MaxAgeMs) =>
        List.Any ? LookPid(Native.GetPid(hwnd), heldPid, maxAgeMs) : ZSeen.Fine;

    /// As Look, for a caller that already has the window's pid (0: the window is gone).
    public static ZSeen? LookPid(uint pid, uint heldPid, long maxAgeMs = ExeNameCache.MaxAgeMs)
    {
        if (!List.Any) return ZSeen.Fine;
        return pid == 0 ? null : pid == Environment.ProcessId ? ZSeen.Fine : ZRules.Seen(List, Names.Of(pid, maxAgeMs), pid, heldPid);
    }

    /// ZRules.DownTo of one EnumWindows list, with Look's answer for each window. heldPids: as Look's, by window.
    public static List<ZWindow> TopDown(IntPtr a, IntPtr b, IReadOnlyDictionary<IntPtr, uint> heldPids) =>
        ZRules.DownTo(Native.TopDown(), a, b, h => Look(h, heldPids.GetValueOrDefault(h)));

    /// The window's app's name for a message ("MapleStory"), without asking the process.
    public static string AppName(IntPtr hwnd) =>
        ExeName(Native.GetPid(hwnd)) is { } exe ? System.IO.Path.GetFileNameWithoutExtension(exe) : "This app";
}
