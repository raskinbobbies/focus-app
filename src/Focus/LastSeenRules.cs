namespace FocusApp;

/// How one last-seen capture ended. Only Kept stored a picture. Every refusal before Go means no call that takes
/// the window's handle ran after that check.
public enum LastSeenEnd { NotLastSeen, OtherPid, HandsOff, NotVisible, Protected, Scaled, Go, Blank, Late, Kept }

/// The overview's last-seen pictures (fractal PR 8b): the gate before a capture, when to capture, which pictures to
/// keep, and the age label. Pure, so the tests can check the order of the gate's calls with fakes; LastSeen.cs is
/// the thin Win32 part.
public static class LastSeenRules
{
    public const int PeriodMs = 60_000, FailureCooldownMs = 2_000, Capacity = 48, MaxSide = 480;

    /// The gate, in this order (review section 2 items 2 and 3). A refusal stops at once: nothing after it runs.
    /// 1. OverviewRules.Preview on Focus's own records, asked as if the window were hidden: only LastSeen goes on
    ///    (never Hands off, an unreadable exe, admin, web, closed, released).
    /// 2. As HideRule does: the window's pid now is the one it was held with, and the list allows asking that pid.
    /// 3. Only then calls on the window: visible and not minimised, not protected from capture, not scaled by Windows.
    /// 4. The pid once more, just before the capture, as HideRule checks it again before the hide.
    public static LastSeenEnd Check(PreviewFacts facts, HandsOffList list, uint savedPid, Func<uint> pid,
        Func<uint, ZSeen?> seen, Func<bool> visible, Func<bool> isProtected, Func<bool> scaled, bool adoptPid = false)
    {
        if (OverviewRules.Preview(facts with { Shown = false, Protected = false }, list) != Preview.LastSeen) return LastSeenEnd.NotLastSeen;
        var now = pid();
        // adoptPid (the taskbar preview): with no saved pid, the window's pid now is the one gated and re-checked.
        // seen still gets no held pid for it, so a listed or unreadable name is refused.
        if (savedPid == 0 && adoptPid) savedPid = now;
        if (savedPid == 0 || now != savedPid) return LastSeenEnd.OtherPid;
        if (!AskRules.MayAsk(seen(now))) return LastSeenEnd.HandsOff;
        if (!visible()) return LastSeenEnd.NotVisible;
        if (isProtected()) return LastSeenEnd.Protected;
        if (scaled()) return LastSeenEnd.Scaled;
        if (pid() != savedPid) return LastSeenEnd.OtherPid;
        return LastSeenEnd.Go;
    }

    /// Why the taskbar preview shows a card for the gate's answer; null: a picture may be shown. A window the gate
    /// refused is asked nothing more. One not on screen (Focus minimised) passed the pid and Hands off steps, so
    /// it may still be asked whether its kept picture is allowed.
    public static string? TaskbarCard(LastSeenEnd end, Func<bool> isProtected, Func<bool> scaled) => end switch
    {
        LastSeenEnd.Go => null,
        LastSeenEnd.NotVisible => TaskbarCard(isProtected() ? LastSeenEnd.Protected : scaled() ? LastSeenEnd.Scaled : LastSeenEnd.Go, isProtected, scaled),
        LastSeenEnd.Protected => "Protected from screen capture: no preview",
        LastSeenEnd.Scaled => "Scaled by Windows: no preview",
        _ => "No preview",
    };

    /// What a capture that came back gives: nothing (Blank), a tab that has left since (Late), or a picture to keep.
    public static LastSeenEnd Finish(bool gotPicture, bool stillHere) =>
        !gotPicture ? LastSeenEnd.Blank : !stillHere ? LastSeenEnd.Late : LastSeenEnd.Kept;

    /// Whether the gate's answer means the window's stored picture must go: it is now Hands off, unreadable,
    /// another app's, admin, released or protected. A window that is only hidden or scaled keeps its last picture.
    public static bool Drops(LastSeenEnd end) =>
        end is LastSeenEnd.NotLastSeen or LastSeenEnd.OtherPid or LastSeenEnd.HandsOff or LastSeenEnd.Protected;

    /// A picture's size once scaled down to fit a MaxSide square, aspect kept (so 48 portrait pictures stay small too).
    public static (int W, int H) Scaled(int w, int h, int maxSide = MaxSide)
    {
        if (w <= 0 || h <= 0 || (w <= maxSide && h <= maxSide)) return (w, h);
        var s = Math.Min((double)maxSide / w, (double)maxSide / h);
        return (Math.Max(1, (int)Math.Round(w * s)), Math.Max(1, (int)Math.Round(h * s)));
    }

    /// The tile's line under a last-seen picture: "as seen just now", "as seen 3 min ago", "as seen 2 hours ago".
    public static string AgeLabel(long takenMs, long nowMs)
    {
        var min = Math.Max(0, nowMs - takenMs) / 60_000;
        if (min < 1) return "as seen just now";
        if (min < 60) return $"as seen {min} min ago";
        var hours = min / 60;
        if (hours < 24) return hours == 1 ? "as seen 1 hour ago" : $"as seen {hours} hours ago";
        var days = hours / 24;
        return days == 1 ? "as seen 1 day ago" : $"as seen {days} days ago";
    }
}

/// When to try a window again: at most once per period, only while its view is in front and Focus isn't dragging
/// or animating. Opening the overview tries every shown window at once. Failed/blank captures can drop back to a
/// short failure cooldown via RecordFailure so transient blanks retry quickly without spinning. Not thread-safe: the UI thread only.
public sealed class LastSeenThrottle<TKey>(long periodMs = LastSeenRules.PeriodMs, long failureCooldownMs = LastSeenRules.FailureCooldownMs) where TKey : notnull
{
    readonly Dictionary<TKey, long> _nextDue = [];

    public bool Due(TKey key, long nowMs, bool inFront, bool busy, bool overviewOpening = false)
    {
        if (!overviewOpening && (!inFront || busy)) return false;
        if (!overviewOpening && _nextDue.TryGetValue(key, out var dueAt) && nowMs < dueAt) return false;
        if (_nextDue.Count >= 256) foreach (var k in _nextDue.Where(p => nowMs >= p.Value).Select(p => p.Key).ToList()) _nextDue.Remove(k);
        _nextDue[key] = nowMs + periodMs;
        return true;
    }

    /// Replaces the full period wait with a short cooldown after a blank/failed capture so it retries soon without spinning.
    public void RecordFailure(TKey key, long nowMs)
    {
        if (_nextDue.ContainsKey(key)) _nextDue[key] = nowMs + failureCooldownMs;
    }

    public void Forget(TKey key) => _nextDue.Remove(key);
    public int Count => _nextDue.Count;
}

/// The last picture of each window, at most capacity of them: a new one drops the least recently used. Each
/// capture takes a version (Begin) and stores only with it (PutIf): a drop (Forget) or a newer capture since makes
/// it stale, so a capture still running can't bring back a picture of a window refused since. Not thread-safe: the
/// UI thread only.
public sealed class LastSeenStore<TKey, TPicture>(int capacity = LastSeenRules.Capacity) where TKey : notnull
{
    readonly Dictionary<TKey, LinkedListNode<(TKey Key, TPicture Picture, long TakenMs)>> _byKey = [];
    readonly LinkedList<(TKey Key, TPicture Picture, long TakenMs)> _order = new(); // most recently used first
    readonly Dictionary<TKey, long> _versions = []; // captures running; apart from the LRU, so eviction keeps them
    long _next;

    /// A capture of the window is starting: its version. An older capture still running is stale from now on.
    public long Begin(TKey key) => _versions[key] = ++_next;

    /// A capture of the window is running (Begin gave it a version that hasn't ended).
    public bool Capturing(TKey key) => _versions.ContainsKey(key);

    /// Stores the picture only if neither a drop nor a newer capture came since Begin gave this version.
    public bool PutIf(TKey key, long version, TPicture picture, long takenMs)
    {
        if (!_versions.TryGetValue(key, out var now) || now != version) return false;
        _versions.Remove(key);
        Put(key, picture, takenMs);
        return true;
    }

    /// A capture that stored nothing has ended: its version goes, unless a newer capture has one.
    public void End(TKey key, long version)
    {
        if (_versions.TryGetValue(key, out var now) && now == version) _versions.Remove(key);
    }

    public void Put(TKey key, TPicture picture, long takenMs)
    {
        Remove(key);
        _byKey[key] = _order.AddFirst((key, picture, takenMs));
        while (_order.Count > capacity) { _byKey.Remove(_order.Last!.Value.Key); _order.RemoveLast(); }
    }

    /// The picture and when it was taken; a hit counts as a use.
    public (TPicture Picture, long TakenMs)? Get(TKey key)
    {
        if (!_byKey.TryGetValue(key, out var node)) return null;
        _order.Remove(node);
        _order.AddFirst(node);
        return (node.Value.Picture, node.Value.TakenMs);
    }

    /// Drops the picture, and makes every capture still running stale.
    public void Forget(TKey key)
    {
        Remove(key);
        _versions.Remove(key);
    }

    void Remove(TKey key)
    {
        if (_byKey.Remove(key, out var node)) _order.Remove(node);
    }

    public int Count => _order.Count;
    public int Running => _versions.Count;
}
