namespace FocusApp;

public enum AppMatch { Same, Title, NewWindow }

/// A greyed app tab, as restore matches it. ByTitle: it may match by title (its title isn't a generic one). Only
/// the title pass asks, as answering can read the app's exe file.
public sealed record RestoreTab(string Class, string? Exe, string? Title, long? Hwnd, uint? Pid, long? Start, Func<bool> ByTitle);

public sealed record AppCandidate(IntPtr Hwnd, string Title, uint Pid, string Exe, string Class);

/// Start was pressed: the top-level windows that existed then, the process it started, and the first new
/// window of the app seen since (the only one that may take the tab).
public sealed class Started(IReadOnlySet<IntPtr> before, uint pid)
{
    public IReadOnlySet<IntPtr> Before { get; } = before;
    public uint Pid { get; } = pid;
    public IntPtr First { get; set; }
    public HashSet<(IntPtr Hwnd, uint Pid)> Fresh { get; } = new(); // every new one seen before First, even if it has gone
}

/// What a restore scan asks (Decision 18). Only Pid, Skip, SeenFirst, SeenNow, ProcessName, Known and MadeAt may be
/// asked about a window (or its pid) that hasn't passed the Hands off check: they read its pid, the process list or
/// Focus's lists.
public interface IRestoreAsk
{
    uint Pid(IntPtr h); // 0: gone
    bool Skip(IntPtr h, uint pid); // Focus's own pid, held, in a tab or kept for a browser tab's move: only compares
    ZSeen? SeenFirst(uint pid); // from the scan's one process list
    ZSeen? SeenNow(uint pid); // for a later check: that list and the shared one, with the Hands off list read now
    string? ProcessName(uint pid); // its exe file name from the scan's process list, else the shared one; null: unknown
    bool Visible(IntPtr h);
    string Class(IntPtr h);
    bool Cloaked(IntPtr h);
    string? Exe(IntPtr h); // opens its process
    string Name(IntPtr h); // its process's name
    bool CanJoin(IntPtr h, uint pid, string name);
    string Title(IntPtr h);
    long Start(uint pid); // opens its process; 0 if it can't be read
    long? MadeAt(IntPtr h); // Focus's own note
    bool Known(IntPtr h); // also its own (WindowAges)
}

/// Hands off (D-d): a greyed app tab whose app is on the list now is never matched, and its Start never runs.
/// The list is read live: an entry added after the tab was saved counts.
public static class RestoreListed
{
    /// The tab's saved exe file name, or its app ("Brave", or "Brave.exe"), is listed.
    public static bool Tab(HandsOffList list, string? exe, string app) =>
        list.Matches(System.IO.Path.GetFileName(exe)) || list.Matches(app) || list.Matches(app + ".exe");

    /// Start, just before it runs exe: null if it may, else what the owner is told. The tab's own names or the
    /// exact file name of exe listed, or a check that throws, means no start. The message names the tab's app or
    /// exe's file name, never its file description (ClosedTab.AppName reads the exe file).
    public static string? StartRefusal(Func<HandsOffList> list, string? savedExe, string app, string exe)
    {
        var name = app is "" or "?" ? System.IO.Path.GetFileName(exe) : app;
        try
        {
            var l = list();
            if (!Tab(l, savedExe, app) && !l.Matches(System.IO.Path.GetFileName(exe))) return null;
        }
        catch (Exception) { return $"Focus couldn't check the Hands off list, so it didn't start {name}."; }
        return $"{name} is on the Hands off list, so Focus can't start it.";
    }
}

/// The names a restore scan checks against the Hands off list: one process list per scan, taken at its first
/// check, so after the window list (a window whose process started after the list has no name: it's skipped as
/// unnamed). A later check also reads the shared cache, and the Hands off list again: both must pass.
public sealed class ScanNames(Func<HandsOffList> list, Func<IReadOnlyDictionary<uint, string>> snapshot, Func<uint, ZSeen?> cache)
{
    IReadOnlyDictionary<uint, string>? _names;

    /// Process lists this scan took: at most one.
    public int Snapshots { get; private set; }

    IReadOnlyDictionary<uint, string> Names()
    {
        if (_names == null) { _names = snapshot(); Snapshots++; }
        return _names;
    }

    public ZSeen? SeenFirst(uint pid)
    {
        var l = list();
        if (!l.Any) return ZSeen.Fine;
        return ZRules.Seen(l, Names().GetValueOrDefault(pid), pid, 0);
    }

    public ZSeen? SeenNow(uint pid) => SeenFirst(pid) is not ZSeen.Fine and var first ? first : cache(pid);

    /// pid's exe file name: from this scan's list, else from shared (a process started since). Null: unknown.
    public string? Name(uint pid, Func<uint, string?> shared) => Names().GetValueOrDefault(pid) ?? shared(pid);
}

/// What a Start's wait or a series of retries cost (Q3), for one debug.log line.
public sealed class RestoreCost
{
    public int Scans, Snapshots, Lists;
    public long Ticks; // Stopwatch ticks

    public void Add(int snapshots, int lists, long ticks) { Scans++; Snapshots += snapshots; Lists += lists; Ticks += ticks; }

    public override string ToString() =>
        $"{Scans} scans, {Snapshots} process lists, {Lists} window lists, {Ticks * 1000 / System.Diagnostics.Stopwatch.Frequency} ms";
}

/// When restore scans run again by themselves (D-e). After an automatic scan (no click, no Start) that an unnamed or
/// new window kept from matching, a series of up to Max retries follows, GapMs apart. Only a scan can start a series
/// or end it; no other scan resets or extends one, and no window event runs a retry.
public sealed class RestoreRetry
{
    public const int Max = 5, GapMs = 2000;
    int _left;

    public enum Go { Stop, Scan, Wait }

    /// A series is on: new windows are timed and times are kept meanwhile (TimingNew).
    public bool On { get; private set; }

    /// After an automatic scan; retry: it was one. useful: a later scan may match what this one couldn't
    /// (MayMatchLater). True: the next retry is due GapMs after the last.
    public bool After(bool retry, bool useful)
    {
        if (!useful) _left = 0;
        else if (!On && !retry) _left = Max;
        return On = _left > 0;
    }

    /// The retry timer fired. Each one counts, also one that can't scan (Show all windows): Wait for the next.
    /// waiting: a view with a window has a greyed app tab.
    public Go Due(bool quitting, bool showingAll, bool waiting)
    {
        if (!On || quitting || !waiting || _left == 0) { _left = 0; On = false; return Go.Stop; }
        _left--;
        if (!showingAll) return Go.Scan;
        return (On = _left > 0) ? Go.Wait : Go.Stop;
    }

    /// Whether new windows are timed (WindowAges): while watching late, while a Start waits or during a series.
    public static bool Timing(long lateUntil, int startsWaiting, bool retrying) => lateUntil != 0 || startsWaiting != 0 || retrying;
}

/// A new window's app may be one a greyed tab waits for (ViewManager.RestoreWants), so nothing else takes it.
public static class RestoreWait
{
    /// tabs: each greyed tab's app, its window class (null: not an app tab), whether Start is running it, and
    /// whether it's listed (never matched by class, CanMatch). Only names are compared until the class is needed;
    /// then a window whose app is listed or unnamed (handsOff) isn't asked it, and waits: Focus leaves it alone.
    public static bool Wants(IEnumerable<(string App, string? Class, bool Opening, bool Listed)> tabs, string process,
        bool watching, Func<bool> handsOff, Func<string> cls)
    {
        var mine = tabs.Where(t => string.Equals(t.App, process, StringComparison.OrdinalIgnoreCase)).ToList();
        if (Starting(mine, process)) return true;
        mine.RemoveAll(t => t.Listed || t.Class == null);
        if (!watching || mine.Count == 0) return false;
        if (handsOff()) return true;
        var c = cls();
        return mine.Any(t => t.Class == c);
    }

    /// Start is running a greyed tab of this app (Opening): its new window is that tab's, whatever its class, so
    /// the same-app new-window path leaves it to Start (sweep 2 #2). Only names are compared.
    public static bool Starting(IEnumerable<(string App, string? Class, bool Opening, bool Listed)> tabs, string process) =>
        tabs.Any(t => t.Opening && string.Equals(t.App, process, StringComparison.OrdinalIgnoreCase));

    /// Start on a greyed app tab (Class set) is running: only that blocks the same-app new-window path. An email or
    /// file tab waiting on Outlook, Word or Excel takes its own window by handle, so a compose or reply window the
    /// user opens meanwhile still joins (sweep 3, 4).
    public static bool AppStarting(IEnumerable<(string App, string? Class, bool Opening, bool Listed)> tabs, string process) =>
        Starting(tabs.Where(t => t.Class != null), process);
}

/// One restore scan: which windows may take a tab, and which tab takes which. Pure, so the tests can check what
/// is asked, and in what order. Each window's Hands off check comes before anything else is asked of it, and again
/// before each call that opens its process or asks it more. listNow lists the windows again (NewSince; null: never).
public sealed class RestoreScan(IRestoreAsk ask, long? quit, long selfStart, Func<IReadOnlySet<IntPtr>>? listNow = null)
{
    const long SessionWindowTicks = 60 * 10_000_000L; // FILETIME ticks: a minute
    const long BootTicks = 3 * 60 * 10_000_000L; // three minutes

    /// Windows whose app's name couldn't be read in this scan, with their pids. Any of them could be the one a
    /// title match or Start's first choice wants, so they block both (this scan only).
    public Dictionary<IntPtr, uint> Unnamed { get; } = new();

    /// A window made after the scan's list kept a match from being returned (NewSince).
    public bool BlockedByNew { get; private set; }

    /// Window lists taken after the scan's first one: one per match that would be returned.
    public int Lists { get; private set; }

    readonly HashSet<IntPtr> _first = new(); // the scan's own list

    /// Just before a title match or Start's first choice is returned: a window made since the scan's list, of the
    /// tab's app or of one with no name, may be the one wanted, so that match waits. Only its pid, Focus's own lists
    /// and the process list are read: never its class, title or visibility. Focus's own windows and those it holds
    /// (Skip) and other apps' windows don't count.
    bool NewSince(RestoreTab tab)
    {
        if (listNow == null) return false;
        Lists++;
        var exe = System.IO.Path.GetFileName(tab.Exe);
        foreach (var h in listNow())
        {
            if (_first.Contains(h)) continue;
            var pid = ask.Pid(h);
            if (pid == 0 || ask.Skip(h, pid)) continue;
            if (ask.ProcessName(pid) is { } name && !string.Equals(name, exe, StringComparison.OrdinalIgnoreCase)) continue;
            return BlockedByNew = true;
        }
        return false;
    }

    /// tab stayed greyed, and a retry may match it: an unnamed window kept it from matching by title, or has its
    /// saved handle and pid, or a new window kept it from matching. titleMayMatch: its title isn't a generic one,
    /// without reading its app's file description (D-c: ClosedTab.AppName reads the exe file).
    public bool MayMatchLater(RestoreTab tab, Func<bool> titleMayMatch) => (Unnamed.Count > 0 || BlockedByNew)
        && (tab.Start is not (null or 0) && Unnamed.Any(u => tab.Hwnd == u.Key.ToInt64() && tab.Pid == u.Value)
            || quit != null && tab.Exe != null && tab.Title is { Length: > 0 } && titleMayMatch());

    bool MayAsk(IntPtr h, uint pid, ZSeen? seen)
    {
        if (seen == ZSeen.Unknown) Unnamed[h] = pid;
        return AskRules.MayAsk(seen);
    }

    /// Checked again before each later use: still that process's window, with a known, unlisted name.
    public bool StillMay(IntPtr h, uint pid) =>
        ask.Pid(h) is var now and not 0 && MayAsk(h, now, ask.SeenNow(now)) && now == pid;

    /// Adopt's checks before Attach, in order: Focus's own lists, the check, RefusalFor (which lets unknown names
    /// through), the check again.
    public bool MayAdopt(AppCandidate c, Func<bool> own, Func<IntPtr, bool> refused) =>
        !own() && StillMay(c.Hwnd, c.Pid) && !refused(c.Hwnd) && StillMay(c.Hwnd, c.Pid);

    /// Windows a closed app tab may take: visible, unowned, titled, not cloaked, not in a view, not a
    /// console, of a wanted class and a wanted exe (or a saved handle), and accepted by CanJoin. Exe and
    /// process name are read once per process; CanJoin only runs for windows that passed the rest.
    public List<AppCandidate> Candidates(IEnumerable<IntPtr> windows, IReadOnlyCollection<RestoreTab> wanted)
    {
        var classes = wanted.Select(w => w.Class).ToHashSet(StringComparer.Ordinal);
        var exes = wanted.Select(w => w.Exe).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var handles = wanted.Select(w => w.Hwnd).OfType<long>().ToHashSet();
        var exeOf = new Dictionary<uint, string?>();
        var nameOf = new Dictionary<uint, string>();
        var list = new List<AppCandidate>();
        foreach (var h in windows)
        {
            _first.Add(h);
            var pid = ask.Pid(h);
            if (pid == 0 || ask.Skip(h, pid) || !MayAsk(h, pid, ask.SeenFirst(pid)) || !ask.Visible(h)) continue;
            var cls = ask.Class(h);
            if (!classes.Contains(cls) || cls == "ConsoleWindowClass" || ask.Cloaked(h)) continue;
            if (!exeOf.TryGetValue(pid, out var exe))
            {
                if (!StillMay(h, pid)) continue;
                exeOf[pid] = exe = ask.Exe(h);
            }
            if (exe == null || !exes.Contains(exe) && !handles.Contains(h.ToInt64()) || !StillMay(h, pid)) continue;
            if (!nameOf.TryGetValue(pid, out var name)) nameOf[pid] = name = ask.Name(h);
            if (!ask.CanJoin(h, pid, name) || !StillMay(h, pid)) continue;
            list.Add(new(h, ask.Title(h), pid, exe, cls));
        }
        return list;
    }

    /// The window for tab in this pass, or null. waiting: how many tabs wait for its exe, class and title.
    public AppCandidate? Pick(RestoreTab tab, AppMatch pass, IReadOnlyList<AppCandidate> candidates, IReadOnlySet<IntPtr> taken,
        Func<int> waiting, Started? started = null)
    {
        var free = candidates.Where(c => !taken.Contains(c.Hwnd) && c.Class == tab.Class);
        switch (pass)
        {
            case AppMatch.Same:
                return free.FirstOrDefault(c => tab.Hwnd == c.Hwnd.ToInt64() && tab.Pid == c.Pid && tab.Start is { } start
                    && start != 0 && StartOf(c) == start);
            case AppMatch.Title:
                if (Unnamed.Count > 0 || !tab.ByTitle()) return null; // pass 1 only
                var same = free.Where(c => SameExe(tab, c) && c.Title == tab.Title).ToList();
                // More such windows than tabs waiting for this title: one may be yours, not the view's.
                var tabs = waiting();
                // One Focus doesn't know can't match, but counts here too: it may be yours.
                var pick = same.Count > 0 && same.Count <= tabs ? same.FirstOrDefault(c => ask.Known(c.Hwnd) && IsSessionWindow(c)) : null;
                if (pick != null && NewSince(tab)) return null; // one more such window may have opened since
                return Unnamed.Count > 0 ? null : pick; // one of them may have lost its name meanwhile
            default:
                if (started == null) return null;
                if (started.First == IntPtr.Zero)
                {
                    // The first new window of the app since Start (by when Focus saw it made; the started
                    // process's first on a tie). Only that one may take the tab.
                    // While any has no time, even the only one, that's a guess: Start waits, and takes none if it lasts.
                    started.Fresh.UnionWith(candidates.Where(c => !started.Before.Contains(c.Hwnd) && c.Class == tab.Class && SameExe(tab, c)).Select(c => (c.Hwnd, c.Pid)));
                    // A new window with no name in this scan could be the app's first: wait (it has its name next time).
                    if (Unnamed.Keys.Any(h => !started.Before.Contains(h))) return null;
                    var fresh = started.Fresh.Select(w => (w.Hwnd, w.Pid, Made: ask.MadeAt(w.Hwnd))).ToList();
                    if (fresh.Count == 0 || fresh.Any(f => f.Made == null)) return null;
                    var first = fresh.OrderBy(f => f.Made).ThenBy(f => f.Pid == started.Pid ? 0 : 1).First().Hwnd;
                    if (NewSince(tab)) return null; // one made since the scan's list may be earlier: look again
                    started.First = first;
                }
                return free.FirstOrDefault(c => c.Hwnd == started.First && Ending(tab.Title) is { } e && Ending(c.Title) == e);
        }
    }

    /// An app restoring its last session: its process started after the last run quit, and the window was
    /// made within a minute of the process. A window Focus didn't see made counts only if its process
    /// started around Focus's own start (BootTicks either side: a reboot or a sign-in restoring both);
    /// otherwise it gets the same-window match only. A kept time before its process's start rules a title match out.
    bool IsSessionWindow(AppCandidate c)
    {
        if (quit == null) return false; // a crash, a kill or an older file: same window only
        var start = StartOf(c);
        if (start == 0 || start <= quit) return false; // running before Quit: its windows match by pass 1
        if (ask.MadeAt(c.Hwnd) is { } made) return made >= start && made - start <= SessionWindowTicks;
        return selfStart != 0 && Math.Abs(start - selfStart) <= BootTicks;
    }

    /// Its process's start time, read only straight after a fresh check; 0 if that fails.
    long StartOf(AppCandidate c) => StillMay(c.Hwnd, c.Pid) ? ask.Start(c.Pid) : 0;

    static bool SameExe(RestoreTab s, AppCandidate c) =>
        s.Exe != null && string.Equals(c.Exe, s.Exe, StringComparison.OrdinalIgnoreCase);

    /// "Page - Brave" → " - Brave": the part apps keep the same in every window's title. Null without one.
    public static string? Ending(string? title)
    {
        if (string.IsNullOrEmpty(title)) return null;
        var i = Math.Max(title.LastIndexOf(" - ", StringComparison.Ordinal), title.LastIndexOf(" — ", StringComparison.Ordinal));
        return i > 0 && title.Length - i > 3 ? title[i..] : null;
    }
}
