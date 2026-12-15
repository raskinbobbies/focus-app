namespace FocusApp;

/// What Close pane changed, for its Undo toast: the tree before and after, the closed pane and the one its tabs went to,
/// which tab each showed, whether the closed pane had the focus, and the tabs that moved.
public sealed record PaneClose<T>(SplitNode Before, SplitNode After, Guid Pane, Guid To, bool WasFocused, T? Shown,
    T? ToShown, IReadOnlyList<T> Tabs) where T : class;

/// Close pane's Undo (fractal PR 4b), as the closed view's Undo toast. Pure and generic, like PaneRules.
public static class PaneUndo
{
    public const string Closed = "Pane closed. Its tabs moved to the pane next to it.";
    public const string Changed = "The panes changed since, so the closed pane can't come back.";
    public const string Away = "Its view isn't shown now, or Split panes is off, so the closed pane can't come back.";

    /// Taken just before PaneRules.Close, with the same arguments. Null when Close would do nothing.
    public static PaneClose<T>? Record<T>(SplitNode layout, Guid focused, T? active, IReadOnlyDictionary<Guid, T> paneShown,
        Guid pane, IEnumerable<T> tabs) where T : class
    {
        if (SplitTree.ClosePane(layout, pane) is not (var after, { } to)) return null;
        var focus = ShownRules.PaneOf(layout, focused);
        T? ShownIn(Guid p) => p == focus ? active : paneShown.TryGetValue(p, out var t) ? t : null;
        return new(layout, after, pane, to, pane == focus, ShownIn(pane), ShownIn(to), tabs.ToList());
    }

    /// Undo: the closed pane comes back where it was, with its tabs that are still in the view and still in the pane
    /// they moved to (tabs added or moved since stay put). It shows the tab it showed, or the one of its tabs the
    /// pane next to it shows now (picked after the close). That pane shows what it shows now when that is its own tab,
    /// else what it showed before. A closed focused pane gets the focus back. Null, and nothing changed, when the tree
    /// is no longer the one the close left (another split, close or divider drag since).
    public static (SplitNode Layout, Guid Focused, T? Active)? Undo<T>(PaneClose<T> c, SplitNode now, Guid focused, T? active,
        IDictionary<Guid, T> paneShown, ICollection<T> live, Func<T, Guid> paneOf, Action<T, Guid> setPane) where T : class
    {
        if (!Equals(now, c.After)) return null;
        var focus = ShownRules.PaneOf(now, focused);
        T? ShownIn(Guid p) => p == focus ? active : paneShown.TryGetValue(p, out var t) ? t : null;
        var shown = SplitTree.Panes(now).ToDictionary(p => p.Id, p => ShownIn(p.Id));
        var back = c.Tabs.Where(t => live.Contains(t) && ShownRules.PaneOf(now, paneOf(t)) == c.To).ToList();
        foreach (var t in back) setPane(t, c.Pane);
        var toNow = shown[c.To];
        shown[c.Pane] = toNow != null && back.Contains(toNow) ? toNow
            : c.Shown != null && back.Contains(c.Shown) ? c.Shown : null;
        shown[c.To] = toNow != null && !back.Contains(toNow) ? toNow
            : c.ToShown != null && live.Contains(c.ToShown) && ShownRules.PaneOf(c.Before, paneOf(c.ToShown)) == c.To ? c.ToShown : null;
        var nextFocus = c.WasFocused ? c.Pane : focus;
        paneShown.Clear();
        foreach (var (p, t) in shown)
            if (p != nextFocus && t != null) paneShown[p] = t;
        return (c.Before, nextFocus, shown[nextFocus]);
    }
}

/// Small pane strip rules: Narrator names, and which pane a click into an app window focuses.
public static class StripRules
{
    /// What Narrator calls a pane's strip or ⋯ button: by position (1 is the first pane), and which one is focused.
    public static string Name(int index, string what, bool focused) =>
        $"Pane {index + 1} {what}{(focused ? ", focused" : "")}";

    /// The pane a window coming to the front focuses: the unfocused pane that shows its tab, or the unfocused pane
    /// showing nothing that an admin window of the view sits in (PlaceShownAdminWindows lays it in its own pane's body,
    /// where it is what the user sees and clicks). Null: none (always with one pane), and when the window is no longer
    /// in front (stillInFront false): the event is handled later (BeginInvoke), and a stale one would focus a pane Focus
    /// just left. Two such events in flight focused each other's pane over and over (owner, fractal-j: Stremio and
    /// Brave flashing after a wheel switch between their panes).
    public static Guid? FrontPane<T>(SplitNode layout, Guid focused, IReadOnlyDictionary<Guid, T> paneShown, T? tab,
        Guid tabPane, bool admin, bool stillInFront = true) where T : class
    {
        if (tab == null || !stillInFront) return null;
        if (ShownRules.OtherPaneOf(layout, focused, paneShown, tab) is { } shownIn) return shownIn;
        var pane = ShownRules.PaneOf(layout, tabPane);
        return admin && layout is Split && pane != ShownRules.PaneOf(layout, focused) && !paneShown.ContainsKey(pane) ? pane : null;
    }

    /// A pane strip's list is out of step with its pane: it lists a tab its filter no longer takes, or misses one it
    /// takes (accepts: the strip's own filter, the tab's pane in the shown tree). Its list then lists again. A strip's
    /// filter reads the tree, which no tab property tells it about (owner, fractal-j: Stremio shown in a pane whose
    /// strip had no tab for it).
    public static bool Stale<T>(IEnumerable<T> listed, IEnumerable<T> tabs, Func<T, bool> accepts) where T : class =>
        !listed.ToHashSet().SetEquals(tabs.Where(accepts));

    /// The debug.log line for a strip listed again (Stale): the pane's short id and counts only, never a title.
    public static string StaleNote(Guid pane, int listed, int expected, int dropped) =>
        $"pane strip listed again: pane {pane.ToString()[..8]}, listed {listed}, expected {expected}"
        + (dropped > 0 ? $" ({dropped} lines before it left out)" : "");

    /// One listed tab's container in a pane strip, as WPF laid it out: made (ContainerFromItem), Visible, and wide.
    public readonly record struct Container(bool Made, bool Visible, double Width);

    /// How many of a strip's listed tabs have a container on screen, and why the first that hasn't (null: all have).
    /// stripWidth: the strip's own width (one under 1 DIP shows no tab). A strip that lists tabs and draws none is the
    /// owner's empty band (fractal-k: Stremio listed in its pane's strip, no tab seen).
    public static (int Realised, string? Reason) Realised(IReadOnlyCollection<Container> listed, double stripWidth)
    {
        if (listed.Count > 0 && stripWidth < 1) return (0, "strip zero width");
        string? reason = null;
        var realised = 0;
        foreach (var c in listed)
        {
            var why = !c.Made ? "no container" : !c.Visible ? "not visible" : c.Width < 1 ? "zero width" : null;
            if (why == null) realised++;
            else reason ??= why;
        }
        return (realised, reason);
    }

    /// The debug.log line for a strip that lists tabs and draws fewer (Realised): the pane's short id, counts and the
    /// reason only, never a title; after: how many it drew once laid out again.
    public static string UnrealisedNote(Guid pane, int expected, int realised, string reason, int after, int dropped) =>
        $"pane strip tab not drawn: pane {pane.ToString()[..8]}, expected {expected}, realised {realised}, {reason}; after layout {after}"
        + (dropped > 0 ? $" ({dropped} lines before it left out)" : "");
}
