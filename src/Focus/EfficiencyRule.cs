namespace FocusApp;

/// Efficiency's timing rules (pure, unit-tested): when a hidden process is due to be throttled, when the
/// costly checks (EnumWindows, the audio sessions) run, and whether the once-a-second check runs at all.
public static class EfficiencyRule
{
    /// How long a process must stay unseen before it's throttled, so quick view switching doesn't flap.
    public const long DelayMs = 5000;
    /// The same, for a view that is its window's current view while that window is minimised or in the tray.
    public const long SlowDelayMs = 60_000;
    /// After a lift, not again for this long: a passing popup mustn't make it flap (and rewrite the file).
    public const long AfterLiftMs = 30_000;
    /// While a process is throttled: how often to look for a sound it plays or a window it shows that
    /// Focus doesn't hold (a showing window lifts it at once too, through EVENT_OBJECT_SHOW).
    public const long ThrottledCheckMs = 5000;

    /// A process whose held windows have all been hidden since `since`: long enough to throttle now?
    /// liftedAt: when it was last lifted, if it was.
    /// busy: how many checks in a row found it still in use (another window on screen, sound): each one
    /// waits longer (BusyDelayMs), so an app that can't be throttled isn't looked at every 5 s forever.
    public static bool IsDue(long now, long since, bool slow, long? liftedAt, int busy = 0) =>
        now - since >= Math.Max(slow ? SlowDelayMs : DelayMs, BusyDelayMs(busy))
        && (liftedAt is not { } lifted || now - lifted >= AfterLiftMs);

    /// The wait before the next check of a process the last `busy` checks found still in use:
    /// 5 s, then 30 s, then 60 s.
    public static long BusyDelayMs(int busy) => busy switch { <= 0 => DelayMs, 1 => 30_000, _ => 60_000 };

    /// The throttled processes' periodic check (their sound, their other windows) is due.
    public static bool ThrottledCheckDue(int throttled, long now, long checkedAt) =>
        throttled > 0 && now - checkedAt >= ThrottledCheckMs;

    /// Whether the once-a-second check keeps running: while Focus holds a window to look at, and while any
    /// process is still throttled (a failed restore is retried by the checks, setting on or off).
    public static bool KeepChecking(bool settingOn, int heldProcesses, int throttled) =>
        throttled > 0 || (settingOn && heldProcesses > 0);

    // ── What it may ask (Decision 18). The lookups are passed in, so the tests can fail one that gets a
    // Hands off window or process. pidOf and exeOf are the basic lookups, for any window. ──

    public enum HeldLook
    {
        /// None of its held windows is on screen.
        Hidden,
        Shown,
        /// On the Hands off list: never asked, and it counts as in use.
        HandsOff,
        /// No held window has the saved pid any more (each is gone, or its handle is another app's now). The pid
        /// can be another process's too, so it's never opened.
        Gone,
    }

    static ZSeen Seen(HandsOffList list, uint pid, uint heldPid, Func<uint, string?> exeOf) =>
        list.Any ? ZRules.Seen(list, exeOf(pid), pid, heldPid) : ZSeen.Fine;

    /// The windows held with pid. Each one's pid and the list are checked just before it's asked.
    public static HeldLook Held(HandsOffList list, uint pid, IEnumerable<IntPtr> windows,
        Func<IntPtr, uint> pidOf, Func<uint, string?> exeOf, Func<IntPtr, bool> visible)
    {
        var look = HeldLook.Gone;
        foreach (var h in windows)
        {
            if (pid == 0 || pidOf(h) != pid) continue;
            if (!AskRules.MayAsk(Seen(list, pid, pid, exeOf))) return HeldLook.HandsOff;
            if (visible(h)) return HeldLook.Shown;
            look = HeldLook.Hidden;
        }
        return look;
    }

    /// Which of the wanted processes have any window on screen. windows: one EnumWindows list; if it's empty it
    /// says nothing, so each counts as in use. No other process's window is asked anything or has its name looked
    /// up. held: pid to its held windows, the only ones that may be asked without a name. A wanted process with
    /// a window that can't be asked is in use, and the others aren't affected.
    public static HashSet<uint> InUse(IReadOnlyCollection<IntPtr> windows, IReadOnlySet<uint> wanted,
        IReadOnlyDictionary<uint, List<IntPtr>> held, HandsOffList list,
        Func<IntPtr, uint> pidOf, Func<uint, string?> exeOf, Func<IntPtr, bool> visible)
    {
        if (windows.Count == 0) return [.. wanted];
        var used = new HashSet<uint>();
        foreach (var h in windows)
        {
            var pid = pidOf(h);
            if (pid == 0 || !wanted.Contains(pid) || used.Contains(pid)) continue;
            var heldPid = held.TryGetValue(pid, out var own) && own.Contains(h) ? pid : 0;
            if (!AskRules.MayAsk(Seen(list, pid, heldPid, exeOf)) || visible(h)) used.Add(pid);
        }
        return used;
    }

    /// A held process may be opened, to slow it down: a held window still has its pid, and its name is known and
    /// not listed. Never without a name: the apps left alone are known by theirs, and so is one put back later.
    public static bool MaySlow(HandsOffList list, uint pid, IEnumerable<IntPtr> windows,
        Func<IntPtr, uint> pidOf, Func<uint, string?> exeOf) =>
        pid != 0 && windows.Any(h => pidOf(h) == pid) && exeOf(pid) is { Length: > 0 } exe && !list.Matches(exe);

    /// A watched process showed a window: is it in use? seen: null once the window is gone. One that may not be
    /// asked whether it's top-level counts.
    public static bool ShownCounts(ZSeen? seen, Func<bool> topLevel) =>
        seen != null && (!AskRules.MayAsk(seen) || topLevel());

    public enum Reopen { Open, Gone, Wait }

    /// A process to put back that Focus has no handle to (the last run slowed it down). names: the process list,
    /// read just now, or empty if it couldn't be. name: as recorded, without ".exe" ("?" if it wasn't known).
    /// Another name there means the pid was reused. Wait: never opened while it's listed or has no name.
    public static Reopen MayReopen(HandsOffList list, IReadOnlyDictionary<uint, string> names, uint pid, string name)
    {
        if (names.Count == 0) return Reopen.Wait;
        if (!names.TryGetValue(pid, out var exe)) return Reopen.Gone;
        if (exe.Length == 0) return Reopen.Wait;
        if (name is not ("" or "?") && !string.Equals(AppName(exe), name, StringComparison.OrdinalIgnoreCase)) return Reopen.Gone;
        return list.Matches(exe) ? Reopen.Wait : Reopen.Open;
    }

    public static string AppName(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
}
