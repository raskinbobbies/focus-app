namespace FocusApp;

/// The Hands off list (Decision 18): apps Focus treats as if they don't exist, matched on the exe name of the
/// process ("MapleStory.exe", "BlackCipher64.aes"). Pure, so the tests can check it.
public sealed class HandsOffList : IEnumerable<string>
{
    /// What a new settings file starts with: games whose anti-cheat watches other programs, and the anti-cheat
    /// processes themselves. Only names known for sure; "*" matches any run of characters.
    public static readonly string[] Defaults =
    [
        "MapleStory.exe", "nexon_launcher.exe", "NexonLauncher.exe", "BlackCipher.aes", "BlackCipher64.aes",
        "VALORANT-Win64-Shipping.exe", "vgc.exe", "FortniteClient-Win64-Shipping.exe", "EasyAntiCheat*.exe",
        "BEService.exe", "nexon_client.exe",
    ];

    /// Defaults added after a settings file may have saved its own list, with the defaults version that added each
    /// (owner, 2026-12-07: nexon_client.exe). A saved list gets each once (AddNewDefaults); removed later, it stays out.
    static readonly (string Entry, int Version)[] Later = [("nexon_client.exe", 1)];
    public static int DefaultsVersion => Later.Max(l => l.Version);

    /// A saved list whose file had seen the defaults up to version seen: adds the later ones. Not a change of this
    /// run (Add): a late read takes the file's list, upgraded, as it is. Returns how many were added.
    public int AddNewDefaults(int seen)
    {
        var n = Later.Count(l => l.Version > seen && Put(l.Entry));
        _match = _entries.ToArray();
        return n;
    }

    readonly List<string> _entries = new();
    // What Matches reads: replaced whole on every change, so a check on another thread never sees one half-made.
    volatile string[] _match = [];
    // This run's changes, for a settings file read late (Merge).
    readonly HashSet<string> _added = new(StringComparer.OrdinalIgnoreCase), _removed = new(StringComparer.OrdinalIgnoreCase);

    public HandsOffList(IEnumerable<string>? entries = null)
    {
        foreach (var e in entries ?? Defaults) Put(e);
        _match = _entries.ToArray();
    }

    /// One entry per app, as shown and saved ("MapleStory.exe").
    public IReadOnlyList<string> Entries => _entries;

    public IEnumerator<string> GetEnumerator() => _entries.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    /// Raised after Add or Remove, on the thread that made the change.
    public event Action? Changed;

    int _version;
    /// Counts every change to the list (Add, Remove, Merge that changed something). Read after an Add, it tells
    /// RemoveIfUnchanged later whether anyone touched the list since.
    public int Version => Volatile.Read(ref _version);

    /// Undo of an Add: removes name only if the list is still as that Add left it (version is Version read right
    /// after it), so an entry typed or re-added in Settings meanwhile is never taken off by a stale Undo.
    public bool RemoveIfUnchanged(string name, int version) => Version == version && Remove(name);

    /// An exe name, typed or pasted as a path, as the entry it's kept as: the file name, with ".exe" added when
    /// it has no extension ("notepad" → "notepad.exe"; "BlackCipher64.aes" stays). "" if nothing is left.
    public static string Entry(string name)
    {
        var n = name.Trim().Trim('"').Trim();
        n = n[(n.LastIndexOfAny(['\\', '/']) + 1)..].Trim();
        if (n.Length == 0) return "";
        return n.Contains('.') ? n : n + ".exe";
    }

    /// Anything on the list (read without a lock, like Matches).
    public bool Any => _match.Length > 0;

    /// Whether an exe file name, as the process list gives it ("MapleStory.exe"), is on the list.
    public bool Matches(string? exe)
    {
        if (string.IsNullOrEmpty(exe)) return false;
        foreach (var entry in _match) if (Glob(entry, exe)) return true;
        return false;
    }

    /// As Matches, for work Focus can simply skip: with anything listed, a process whose name can't be read counts.
    public bool MatchesOrUnknown(string? exe) => Any && (string.IsNullOrEmpty(exe) || Matches(exe));

    /// False if it's empty or already there (whichever way it was written).
    public bool Add(string name)
    {
        if (!Put(name)) return false;
        var e = Entry(name);
        _removed.Remove(e);
        _added.Add(e);
        _match = _entries.ToArray();
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
        return true;
    }

    public bool Remove(string name)
    {
        var e = Entry(name);
        if (_entries.RemoveAll(x => string.Equals(x, e, StringComparison.OrdinalIgnoreCase)) == 0) return false;
        _added.Remove(e);
        _removed.Add(e);
        _match = _entries.ToArray();
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
        return true;
    }

    /// A settings file read late: the file's list, with this run's additions and removals applied on top
    /// (entry by entry, like the ignored apps). Returns how many entries changed.
    public int Merge(IEnumerable<string> file)
    {
        var before = _entries.ToList();
        _entries.Clear();
        foreach (var e in file) if (!_removed.Contains(Entry(e))) Put(e);
        foreach (var e in before) if (_added.Contains(e)) Put(e);
        var n = before.Count(e => !_entries.Contains(e, StringComparer.OrdinalIgnoreCase))
            + _entries.Count(e => !before.Contains(e, StringComparer.OrdinalIgnoreCase));
        _match = _entries.ToArray();
        if (n > 0) { Interlocked.Increment(ref _version); Changed?.Invoke(); }
        return n;
    }

    bool Put(string name)
    {
        var e = Entry(name);
        if (e.Length == 0 || _entries.Contains(e, StringComparer.OrdinalIgnoreCase)) return false;
        _entries.Add(e);
        return true;
    }

    /// Case-blind match where "*" stands for any run of characters.
    public static bool Glob(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] != '*' && char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

/// Exe names by pid from a snapshot of the process list (Toolhelp32, which names every process without opening
/// any), so Focus can tell a hands-off app's window without touching its process. The snapshot is taken again
/// once it's MaxAgeMs old, or at once when a pid isn't in it (a process newer than it; the same missing pid at most
/// once per MissGapMs).
/// A pid reused within MaxAgeMs could read the old name, so a new window's check asks for a younger snapshot.
public sealed class ExeNameCache(Func<IReadOnlyDictionary<uint, string>> snapshot, Func<long> nowMs)
{
    public const long MaxAgeMs = 1000, NewWindowAgeMs = 250, MissGapMs = 100;
    readonly object _lock = new();
    IReadOnlyDictionary<uint, string> _names = new Dictionary<uint, string>();
    long _takenAt;
    bool _taken;
    uint _missPid;
    long _missAt;

    /// How many snapshots were taken (for the tests and debug.log).
    public int Snapshots { get; private set; }

    /// The exe name ("MapleStory.exe") of a running process, or null if no process has that pid.
    public string? Of(uint pid, long maxAgeMs = MaxAgeMs)
    {
        if (pid == 0) return null;
        lock (_lock)
        {
            var now = nowMs();
            var age = _taken ? now - _takenAt : long.MaxValue;
            var miss = age < maxAgeMs && !_names.ContainsKey(pid) && !(pid == _missPid && now - _missAt < MissGapMs);
            if (miss) (_missPid, _missAt) = (pid, now);
            if (age >= maxAgeMs || miss)
            {
                _names = snapshot();
                _takenAt = now;
                _taken = true;
                Snapshots++;
            }
            return _names.TryGetValue(pid, out var n) ? n : null;
        }
    }
}
