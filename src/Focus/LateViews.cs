namespace FocusApp;

/// A saved app tab, as far as telling two of them apart goes: the same window (handle, pid and process start), or
/// the same exe, class and title (the restore's match, ViewManager.RestoreApps).
public readonly record struct AppWindowKey(string? Exe, string? Class, string? Title, long? Hwnd, uint? Pid, long? Start)
{
    public bool Same(AppWindowKey o) => SameWindow(o) || SameKey(o);

    /// The very same window: handle, pid and process start.
    public bool SameWindow(AppWindowKey o) => Hwnd != null && Hwnd == o.Hwnd && Pid == o.Pid && Start == o.Start;

    /// The same exe, class and title (maybe another window that looks the same, like two "Untitled - Notepad").
    public bool SameKey(AppWindowKey o) =>
        !string.IsNullOrEmpty(Exe) && !string.IsNullOrEmpty(Class) && string.Equals(Exe, o.Exe, StringComparison.OrdinalIgnoreCase)
        && Class == o.Class && Title == o.Title;
}

/// Pure rules for saving the views of a workspaces.json read late (it couldn't be read at start, Store.Save):
/// they are saved with this run's, so they come back at the next start, without doubling anything up.
public static class LateViews
{
    /// mine: this run's views; late: the file's. A late view with the id of one of mine is mine now (left out).
    /// One of mine still the untouched default ("General", made because the file couldn't be read) is left out.
    /// The same window in one of mine and in a kept late view is left out of mine: it comes back in that view, once.
    /// A late tab whose window is gone (alive false) and that looks like one of mine (exe+class+title) is left out
    /// of the late view instead: my tab holds the live window, and the next start can only match a dead handle's
    /// tab to a window by title if the app restored its session (RestoreApps' IsSessionWindow), so dropping mine
    /// would leave the window in no view. Matching is one to one, the same window first, then look-alikes: two
    /// gone "Untitled - Notepad" late tabs against one of mine drop one of them. While the late tab's own window
    /// is still there, it comes back to that window, and my look-alike is another window: both stay.
    public static List<TView> Merge<TView, TTab>(IReadOnlyList<TView> mine, IReadOnlyList<TView> late,
        Func<TView, Guid?> id, Func<TView, bool> untouchedDefault,
        Func<TView, IReadOnlyList<TTab>> tabs, Func<TView, List<TTab>, TView> withTabs, Func<TTab, AppWindowKey?> key,
        Func<AppWindowKey, bool> alive)
    {
        if (late.Count == 0) return [.. mine];
        var mineIds = mine.Select(id).OfType<Guid>().ToHashSet();
        var kept = late.Where(v => id(v) is not { } i || !mineIds.Contains(i)).ToList();
        if (kept.Count == 0) return [.. mine];
        // Every app tab of the kept late views, in order: (view index, tab index, key).
        var lateApps = kept.SelectMany((v, vi) => tabs(v).Select((t, i) => (v: vi, i, k: key(t))))
            .Where(x => x.k != null).Select(x => (x.v, x.i, k: x.k!.Value)).ToList();
        var lateUsed = new bool[lateApps.Count];
        var lateGone = lateApps.Select(x => !alive(x.k)).ToArray();
        var views = mine.Where(v => !untouchedDefault(v)).ToList();
        // Every app tab of mine, in order: (view index, tab index, key).
        var myApps = views.SelectMany((v, vi) => tabs(v).Select((t, i) => (v: vi, i, k: key(t))))
            .Where(x => x.k != null).Select(x => (x.v, x.i, k: x.k!.Value)).ToList();
        var dropped = new HashSet<(int, int)>(); // mine
        var lateDropped = new HashSet<(int, int)>();
        var matched = new HashSet<(int, int)>(); // mine, matched to a late tab either way
        foreach (var sameWindow in new[] { true, false })
            foreach (var (v, i, k) in myApps)
            {
                if (matched.Contains((v, i))) continue;
                for (var j = 0; j < lateApps.Count; j++)
                {
                    var l = lateApps[j];
                    if (lateUsed[j] || !(sameWindow ? k.SameWindow(l.k) : lateGone[j] && k.SameKey(l.k))) continue;
                    lateUsed[j] = true;
                    matched.Add((v, i));
                    if (sameWindow) dropped.Add((v, i));
                    else lateDropped.Add((l.v, l.i));
                    break;
                }
            }
        var result = new List<TView>();
        foreach (var (v, vi) in views.Select((v, vi) => (v, vi))) result.Add(Without(v, vi, dropped));
        // A late view left with no tabs goes (it would come back empty, and nothing removes it); one empty in
        // the file already stays.
        foreach (var (v, vi) in kept.Select((v, vi) => (v, vi)))
            if (Without(v, vi, lateDropped) is var left && (tabs(left).Count > 0 || tabs(v).Count == 0)) result.Add(left);
        return result;

        TView Without(TView v, int vi, HashSet<(int, int)> gone)
        {
            var all = tabs(v);
            var left = all.Where((_, i) => !gone.Contains((vi, i))).ToList();
            return left.Count == all.Count ? v : withTabs(v, left);
        }
    }
}
