namespace FocusApp;

/// When Focus stops asking a hung Excel or Word (pure, unit-tested; OfficeDocs holds one under its lock).
/// A call that hits the time limit gives up its COM thread, which stays blocked inside the app until it
/// answers. Without this, every later ask of that app (a title change, a restore, Park) would start another
/// thread that blocks the same way. Times are Environment.TickCount64 milliseconds.
public sealed class OfficeHangRule
{
    /// How long an app that timed out is left alone.
    public const long CooldownMs = 60_000;
    /// Given-up threads still stuck in an app: at this many, nothing more is asked until one ends.
    public const int MaxAbandoned = 2;

    readonly Dictionary<uint, long> _hungAt = [];

    public int Abandoned { get; private set; }

    /// False while this process timed out less than CooldownMs ago, or while MaxAbandoned threads are stuck.
    public bool MayAsk(uint pid, long now)
    {
        foreach (var gone in _hungAt.Where(kv => now - kv.Value >= CooldownMs).Select(kv => kv.Key).ToList())
            _hungAt.Remove(gone);
        return Abandoned < MaxAbandoned && !_hungAt.ContainsKey(pid);
    }

    /// The call running in pid hit the limit: that app is left alone for CooldownMs.
    public void Hung(uint pid, long now) => _hungAt[pid] = now;

    /// A stuck COM thread was given up (once per thread, however many calls were waiting on it).
    public void GaveUpThread() => Abandoned++;

    /// A given-up thread got its answer at last and ended.
    public void AbandonedEnded() => Abandoned = Math.Max(0, Abandoned - 1);
}
