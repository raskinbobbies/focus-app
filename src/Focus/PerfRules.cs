namespace FocusApp;

/// Pure rules of the code sweep's performance fixes (2026-12-07), unit tested.
static class PerfRules
{
    /// EdgeBlockers: a window's probe is final once a read got an answer, or after maxReads reads. A first read of an
    /// unchanged frame counts too: re-reading it ProbeSettleMs later found the same values almost every time
    /// (sweep-perf 1). settling: Focus just changed the window's frame, crop or DPI (its key), so the app may not have
    /// caught up yet and an answer is read once more (review-291 S3).
    public static bool ProbeFinal(bool answered, int reads, int maxReads, bool settling = false) =>
        answered && !settling || reads >= maxReads;

    /// How often the Hands off snapshot count goes to debug.log (sweep-perf 3: measured before anything changes).
    public const long SnapshotLogEveryMs = 10 * 60 * 1000;

    public static bool SnapshotLogDue(long lastAt, long now) => now - lastAt >= SnapshotLogEveryMs;

    /// Efficiency: how old (from when it was asked) a sound-session answer may be for a process about to be throttled.
    /// Above the 1 s tick, so a process waiting for an answer is decided at the next tick once it's in (sweep-perf 4).
    public const long AudioFreshMs = 2500;

    public static bool AudioFresh(long askedAt, long now) => now - askedAt <= AudioFreshMs;

    /// A sound-session ask's pids, unless every endpoint failed (sweep 2 #1): then it throws, since the answer is
    /// unknown, not empty, and Efficiency keeps its last one. One bad endpoint among working ones (a virtual or
    /// Bluetooth hands-free device) is skipped as before #293, so it can't turn efficiency mode off for good (sweep 3, 2).
    public static HashSet<uint> AudioAnswer(HashSet<uint> pids, int failedDevices, int devices) =>
        failedDevices == 0 || failedDevices < devices ? pids
            : throw new AudioAskFailed($"{failedDevices} audio endpoint(s) couldn't be asked");

    /// An answer with any endpoint missing may lack a process playing there (a Bluetooth headset in a bad state): it
    /// lifts what it shows playing, but nothing new is put in efficiency mode on it (review-296 S1, owner: safety).
    public static bool AudioMayThrottle(int failedDevices) => failedDevices == 0;

    /// After a failed (or timed-out, or partial) sound-session ask, the next waits this long (sweep 3, 2): no Core Audio ask and
    /// no window walk every 1 s tick while it keeps failing.
    public const long AudioRetryMs = 30_000;

    /// A sound-session ask still out after this long is treated as failed: every throttled process is let go, since
    /// one may be playing (sweep 3, 2). No second ask starts until it returns.
    public const long AudioAskTimeoutMs = 10_000;

    public static bool AudioAskTimedOut(long askedAt, long now) => now - askedAt >= AudioAskTimeoutMs;
}

public sealed class AudioAskFailed(string message) : Exception(message);

/// The view window resized from its left or top edge (sweep-perf 2): Windows moves it first, so a layout on the move
/// placed the app with the old width, pushed past Focus's right edge, and the size change shrank it again. While the
/// user sizes the window only its size change lays out (with the final rect), and one layout follows the end of the
/// sizing when a move was skipped. A plain move (the title bar dragged) isn't sizing and lays out as before.
sealed class SizingGuard
{
    bool _sizing, _skipped;

    /// WM_SIZING: the user is sizing the window from an edge.
    public void Sizing() => _sizing = true;

    /// A move: true when it lays out now.
    public bool LayoutOnMove()
    {
        if (_sizing) _skipped = true;
        return !_sizing;
    }

    /// WM_EXITSIZEMOVE: true when a move was skipped, so one layout is due now.
    public bool Exit()
    {
        var due = _skipped;
        _sizing = _skipped = false;
        return due;
    }
}

/// workspaces.json is written DelayMs after the last ask (sweep-app 6: each write flushes to disk on the UI thread),
/// but never later than MaxWaitMs after the first one still waiting. Quit, logoff, Park and exit write at once; a
/// crash doesn't (it may have struck mid-change: the file keeps the last finished state).
sealed class SaveDebounce
{
    public const int DelayMs = 500, MaxWaitMs = 3000;
    long? _since;

    public bool Pending => _since != null;

    /// A save is asked at now: true when it's written at once (one has waited MaxWaitMs), false when it waits.
    public bool Ask(long now)
    {
        _since ??= now;
        return now - _since.Value >= MaxWaitMs;
    }

    /// Written: nothing waits.
    public void Done() => _since = null;
}
