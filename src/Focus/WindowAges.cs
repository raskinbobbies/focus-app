namespace FocusApp;

/// What restore may go by for each window (Decision 18), by handle alone: whether Focus knows it, and when Focus
/// saw it made. Known: it was open when Focus started, or its create event passed EventRules. A known window may
/// have no time, and a time never makes a window known. Pure, so the tests can check what each event does, in
/// order. If a window's destroy event and the create event of the next one with its handle are both missed, the
/// next one looks known, with the old one's time if it had one. Focus gets no destroy events for its own windows.
public sealed class WindowAges
{
    public const int MaxKnown = 10_000, MaxTimes = 1000;
    readonly HashSet<IntPtr> _known = new();
    readonly Dictionary<IntPtr, long> _made = new(); // UTC FILETIME
    bool _hooked, _mayList = true;

    public bool Known(IntPtr hwnd) => _known.Contains(hwnd);
    public long? MadeAt(IntPtr hwnd) => _made.TryGetValue(hwnd, out var t) ? t : null;

    /// Whether the create/destroy hook could be installed. If not, nothing is known: a window that reused a handle
    /// would look like the old one.
    public void Hooked(bool ok)
    {
        _hooked = ok;
        if (!ok) _known.Clear();
    }

    /// The windows open as Focus starts: once, straight after the hooks are installed and before any message is
    /// handled, so the event of a window made or closed in between is handled after this.
    public void ListOpen(Func<IEnumerable<IntPtr>> windows)
    {
        if (_hooked && _mayList) _known.UnionWith(windows());
        _mayList = false;
    }

    /// The hooks were off for a while (a cancelled logoff), so any handle may be another window's by now. Called
    /// before they're installed again, and nothing is listed again after it.
    public void Missed()
    {
        _known.Clear();
        _made.Clear();
        _mayList = false;
    }

    /// Every window event (EventRules.OfWindow), before anything can skip it: a create event's handle is a new
    /// window's, even if the old one's destroy event was missed and the new one may not be asked anything.
    public void Arrived(uint evt, IntPtr hwnd)
    {
        if (evt == EventRules.Create) Forget(hwnd);
    }

    /// What EventRules said of it, before anything else is done. This doesn't depend on whether new windows are
    /// being timed: after a hidden start they aren't, and the first open still matches them by title.
    public void Decided(uint evt, IntPtr hwnd, EventGo go)
    {
        if (evt != EventRules.Create || go != EventGo.Ask || !_hooked) return;
        if (_known.Count >= MaxKnown && !_known.Contains(hwnd)) _known.Clear();
        _known.Add(hwnd);
    }

    /// A create event that passed EventRules. timing: new windows are being timed. Only windows a closed tab could
    /// want are (class first, it's cheap), so the list stays short. If its exe can't be read, it may be one of
    /// them, so it's forgotten: known with no time, it could match by its process's start time alone.
    public void Created(IntPtr hwnd, bool timing, IReadOnlySet<string> classes, IReadOnlySet<string> exes,
        Func<IntPtr, bool> child, Func<IntPtr, string> cls, Func<IntPtr, string?> exeOf, Func<long> now)
    {
        if (!timing || child(hwnd) || !classes.Contains(cls(hwnd))) return;
        if (exeOf(hwnd) is not { } exe) { Forget(hwnd); return; }
        if (!exes.Contains(exe)) return;
        if (_made.Count > MaxTimes)
        {
            _known.ExceptWith(_made.Keys); // known with no time, they could match as above
            _made.Clear();
        }
        _made[hwnd] = now();
    }

    /// A destroy event, even if its window is still open (and as above).
    public void Forget(IntPtr hwnd)
    {
        _known.Remove(hwnd);
        _made.Remove(hwnd);
    }

    /// Nothing uses the times for now. What's known stays known.
    public void ForgetTimes() => _made.Clear();
}
