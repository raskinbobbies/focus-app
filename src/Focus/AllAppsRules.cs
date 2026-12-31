namespace FocusApp;

/// Which set of tabs a mouse-first apps list shows.
public enum AppsScope
{
    ThisView,
    AllViews,
}

/// Empty-state mode for QuickSwitcher (typing always searches views, tabs, and settings together).
public enum SwitcherMode
{
    Views,
    AllApps,
}

/// Up to <see cref="AllAppsRules.MaxInlineBadges"/> visible icons plus the count of remaining tabs (+N).
public readonly record struct BadgeSlice<T>(IReadOnlyList<T> Visible, int Overflow);

/// One view's non-empty tab group for the All Apps view.
public readonly record struct ViewTabGroup<TView, TTab>(TView View, IReadOnlyList<TTab> Tabs);

/// Pure, testable rules for mouse-first All Open Apps lists, recent-tab strips, and inline view icon badges.
public static class AllAppsRules
{
    public const int MaxRecent = 5;
    public const int MaxInlineBadges = 4;

    /// Show the QuickSwitcher Views | All Apps toggle only in search mode with an empty query.
    public static bool ShowModeToggle(bool cycling, string? query) =>
        !cycling && string.IsNullOrWhiteSpace(query);

    /// Show the floating pill's This view | All views toggle whenever multiple views exist.
    public static bool ShowOverlayScopeToggle(int viewCount) => viewCount >= 2;

    /// Deduplicates recent entries by key (preserving most-recent order), optionally skipping matches, and caps at max.
    public static List<T> CapRecent<T, TKey>(
        IEnumerable<T> recent,
        Func<T, TKey> keyOf,
        int max = MaxRecent,
        Func<T, bool>? skip = null) where TKey : notnull
    {
        if (max <= 0) return [];
        var seen = new HashSet<TKey>();
        var result = new List<T>(Math.Min(max, 8));
        foreach (var item in recent)
        {
            if (skip?.Invoke(item) == true) continue;
            if (!seen.Add(keyOf(item))) continue;
            result.Add(item);
            if (result.Count >= max) break;
        }
        return result;
    }

    /// Groups tabs by view with the current view(s) first, preserving relative order and skipping empty views.
    public static List<ViewTabGroup<TView, TTab>> GroupAllApps<TView, TTab>(
        IEnumerable<TView> views,
        Func<TView, bool> isCurrentView,
        Func<TView, IEnumerable<TTab>> tabsOf)
    {
        var result = new List<ViewTabGroup<TView, TTab>>();
        foreach (var ws in views.OrderBy(v => isCurrentView(v) ? 0 : 1))
        {
            var tabs = tabsOf(ws).ToList();
            if (tabs.Count > 0) result.Add(new ViewTabGroup<TView, TTab>(ws, tabs));
        }
        return result;
    }

    /// Flat list of all tabs across views, current view first and empty views skipped.
    public static List<(TView View, TTab Tab)> FlattenAllApps<TView, TTab>(
        IEnumerable<TView> views,
        Func<TView, bool> isCurrentView,
        Func<TView, IEnumerable<TTab>> tabsOf)
    {
        var groups = GroupAllApps(views, isCurrentView, tabsOf);
        var result = new List<(TView, TTab)>();
        foreach (var g in groups)
            foreach (var t in g.Tabs)
                result.Add((g.View, t));
        return result;
    }

    /// Slices a view's tabs into at most <paramref name="max"/> inline badges plus an overflow count for "+N".
    public static BadgeSlice<T> SliceBadges<T>(IReadOnlyList<T> items, int max = MaxInlineBadges)
    {
        if (items.Count == 0 || max <= 0) return new BadgeSlice<T>([], items.Count);
        if (items.Count <= max) return new BadgeSlice<T>(items, 0);
        var visible = new T[max];
        for (var i = 0; i < max; i++) visible[i] = items[i];
        return new BadgeSlice<T>(visible, items.Count - max);
    }

    public static string OverflowText(int overflow) => overflow > 0 ? $"+{overflow}" : "";
}
