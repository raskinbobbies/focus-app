namespace FocusApp;

/// The quick switcher's tab search (docs/PLAN.md Keyboard table; added 2026-11-28, owner):
/// typed text also finds tabs in every view, by title and by the tab's other names (a file's name, a page's
/// address). Pure, so the tests can run it without WPF.
public static class TabSearch
{
    /// At most this many tab rows: past that, typing more narrows it down.
    public const int MaxRows = 30;

    public const int NoMatch = -1, TitleStarts = 0, TitleContains = 1, OtherContains = 2,
        AllTokens = 3, CompactMatch = 4;

    static readonly Dictionary<string, string> FriendlyApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WINWORD"] = "Word",
        ["EXCEL"] = "Excel",
        ["POWERPNT"] = "PowerPoint",
        ["OUTLOOK"] = "Outlook",
        ["olk"] = "Outlook",
        ["ONENOTE"] = "OneNote",
        ["msedge"] = "Edge",
        ["Code"] = "VS Code",
        ["Code - Insiders"] = "VS Code",
        ["brave"] = "Brave",
        ["chrome"] = "Chrome",
        ["firefox"] = "Firefox",
        ["WindowsTerminal"] = "Terminal",
        ["wt"] = "Terminal",
        ["explorer"] = "File Explorer",
        ["ms-teams"] = "Teams",
        ["Teams"] = "Teams",
        ["Slack"] = "Slack",
        ["Discord"] = "Discord",
        ["Notion"] = "Notion",
        ["Obsidian"] = "Obsidian",
        ["Spotify"] = "Spotify",
        ["notepad"] = "Notepad",
        ["devenv"] = "Visual Studio",
    };

    /// Friendly display name for common executable or process names (e.g. "WINWORD.EXE" → "Word", "Code" → "VS Code");
    /// null if unknown or blank. Pure, so tests can run it without Win32.
    public static string? FriendlyAppName(string? exeOrProcess)
    {
        if (string.IsNullOrWhiteSpace(exeOrProcess)) return null;
        var s = exeOrProcess.Trim();
        var slash = s.LastIndexOfAny(['\\', '/']);
        if (slash >= 0) s = s[(slash + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s.Length > 0 && FriendlyApps.TryGetValue(s, out var name) ? name : null;
    }

    /// How well a tab matches q (lower is better): its title starts with q, its title contains q, one of its
    /// other names contains q, every whitespace-separated word appears in title/other names, or a compact
    /// (separator-stripped) match hits; NoMatch otherwise, or for an empty q. Case-insensitive, like the view filter.
    public static int Rank(string? title, IEnumerable<string?> others, string q)
    {
        q = q.Trim();
        if (q.Length == 0) return NoMatch;
        const StringComparison Ci = StringComparison.CurrentCultureIgnoreCase;
        var t = title?.Trim() ?? "";
        if (t.StartsWith(q, Ci)) return TitleStarts;
        if (t.Contains(q, Ci)) return TitleContains;
        List<string>? nonEmpty = null;
        foreach (var o in others)
        {
            if (string.IsNullOrEmpty(o)) continue;
            if (o.Contains(q, Ci)) return OtherContains;
            (nonEmpty ??= []).Add(o);
        }
        var tokens = q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length >= 2 && AllMatch(tokens, tok => MatchesAny(t, nonEmpty, tok, Ci)))
            return AllTokens;
        var compactQ = Compact(q);
        if (compactQ.Length < 2) return NoMatch;
        var compactT = Compact(t);
        List<string>? compactOthers = nonEmpty?.Select(Compact).ToList();
        if (AllMatch(tokens, tok => Compact(tok).Length > 0) && MatchesAny(compactT, compactOthers, compactQ, Ci))
            return CompactMatch;
        if (tokens.Length >= 2 && AllMatch(tokens, tok =>
        {
            var ct = Compact(tok);
            return ct.Length >= 2 ? MatchesAny(compactT, compactOthers, ct, Ci) : MatchesAny(t, nonEmpty, tok, Ci);
        })) return CompactMatch;
        return NoMatch;
    }

    static bool MatchesAny(string title, List<string>? others, string needle, StringComparison ci) =>
        title.Contains(needle, ci) || (others != null && others.Any(o => o.Contains(needle, ci)));

    static bool AllMatch(string[] tokens, Func<string, bool> predicate)
    {
        foreach (var tok in tokens) if (!predicate(tok)) return false;
        return true;
    }

    static string Compact(string s)
    {
        Span<char> buf = s.Length <= 256 ? stackalloc char[s.Length] : new char[s.Length];
        var n = 0;
        foreach (var c in s)
            if (!char.IsWhiteSpace(c) && c is not ('-' or '_')) buf[n++] = c;
        return n == s.Length ? s : new string(buf[..n]);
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
