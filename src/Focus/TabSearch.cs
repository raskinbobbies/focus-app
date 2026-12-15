namespace FocusApp;

/// The quick switcher's tab search (docs/PLAN.md Keyboard table; added 2026-11-28, owner):
/// typed text also finds tabs in every view, by title and by the tab's other names (a file's name, a page's
/// address). Pure, so the tests can run it without WPF.
public static class TabSearch
{
    /// At most this many tab rows: past that, typing more narrows it down.
    public const int MaxRows = 30;

    public const int NoMatch = -1, TitleStarts = 0, TitleContains = 1, OtherContains = 2;

    /// How well a tab matches q (lower is better): its title starts with q, its title contains q, or one of its
    /// other names contains q; NoMatch otherwise, or for an empty q. Case-insensitive, like the view filter.
    public static int Rank(string? title, IEnumerable<string?> others, string q)
    {
        q = q.Trim();
        if (q.Length == 0) return NoMatch;
        const StringComparison Ci = StringComparison.CurrentCultureIgnoreCase;
        var t = title?.Trim() ?? "";
        if (t.StartsWith(q, Ci)) return TitleStarts;
        if (t.Contains(q, Ci)) return TitleContains;
        return others.Any(o => !string.IsNullOrEmpty(o) && o.Contains(q, Ci)) ? OtherContains : NoMatch;
    }

    /// The tabs matching q, best first: by Rank, then the current view's tabs, then in the order given (views
    /// in order, each view's tabs in order). At most max.
    public static List<T> Find<T>(IEnumerable<T> tabs, Func<T, string?> title, Func<T, IEnumerable<string?>> others,
        Func<T, bool> inCurrentView, string q, int max = MaxRows) =>
        tabs.Select(t => (Tab: t, Rank: Rank(title(t), others(t), q)))
            .Where(m => m.Rank != NoMatch)
            .OrderBy(m => m.Rank)                      // OrderBy is stable: equal ranks keep the given order
            .ThenBy(m => inCurrentView(m.Tab) ? 0 : 1)
            .Take(Math.Max(0, max))
            .Select(m => m.Tab)
            .ToList();

    /// ↑/↓ in a list with rows that can't be picked (the "Tabs" heading): the next pickable row after from in
    /// direction dir (+1 down, -1 up), wrapping round; from -1 starts before the first row. -1 when none can be
    /// picked.
    public static int Step(int from, int dir, IReadOnlyList<bool> pickable)
    {
        var n = pickable.Count;
        if (n == 0) return -1;
        dir = dir < 0 ? -1 : 1;
        var at = from < 0 || from >= n ? (dir > 0 ? -1 : n) : from;
        for (var i = 0; i < n; i++)
        {
            at = ((at + dir) % n + n) % n;
            if (pickable[at]) return at;
        }
        return -1;
    }
}
