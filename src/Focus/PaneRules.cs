namespace FocusApp;

/// The pane strips' rules (fractal PR 4a): which pane is focused, what the ⋯ menu may do, and where a closed pane's
/// tabs go. Pure and generic. Only used with Split panes on and two or more panes (the view menu splits a one-pane
/// view); a one-pane view has no strips and no ⋯ menu.
public static class PaneRules
{
    /// A pane strip's height in DIPs; the pane's window goes below it.
    public const double StripDip = 36;

    /// Pane to becomes the focused pane. The pane left keeps showing its tab (as its PaneShown entry), and to's entry
    /// becomes the active tab (null: to shows nothing). The same pane, or one pane: nothing changes.
    public static (Guid Focused, T? Active) Focus<T>(SplitNode layout, Guid focused, T? active, IDictionary<Guid, T> paneShown,
        Guid to) where T : class
    {
        Guid from = ShownRules.PaneOf(layout, focused), next = ShownRules.PaneOf(layout, to);
        if (from == next) return (from, active);
        if (active != null) paneShown[from] = active;
        else paneShown.Remove(from);
        var shown = paneShown.TryGetValue(next, out var nextTab) ? nextTab : null;
        paneShown.Remove(next);
        return (next, shown);
    }

    /// What the ⋯ menu offers for pane, which is width by height DIPs: a split only where the tree may split
    /// (SplitTree.CanSplit) and both halves keep their minimum size; Close only when there is another pane.
    public static (bool Right, bool Down, bool Close) Menu(SplitNode layout, Guid pane, double width, double height)
    {
        var split = SplitTree.CanSplit(layout, pane);
        return (split && width >= 2 * SplitTree.MinPaneWidth + SplitTree.DividerDip,
            split && height >= 2 * SplitTree.MinPaneHeight + SplitTree.DividerDip,
            SplitTree.Contains(layout, pane) && SplitTree.Panes(layout).Skip(1).Any());
    }

    /// The tab menu's Split right / Split down with this tab: what Menu allows for pane, and only while a tab stays
    /// in pane (staying > 0). Moving every tab out would empty pane, and a pane the move empties closes: the split
    /// would undo itself.
    public static (bool Right, bool Down) SplitWith(SplitNode layout, Guid pane, double width, double height, int staying)
    {
        var (right, down, _) = Menu(layout, pane, width, height);
        return (right && staying > 0, down && staying > 0);
    }

    /// Closes pane: its tabs (the ones whose PaneOf is pane, given as tabs) move to the pane ClosePane names, which
    /// keeps showing its own tab, or the closed pane's when it showed nothing. A closed focused pane hands the focus
    /// to it. Null with the tree unchanged when pane is the last one or unknown.
    public static (SplitNode Layout, Guid Focused, T? Active)? Close<T>(SplitNode layout, Guid focused, T? active,
        IDictionary<Guid, T> paneShown, Guid pane, IEnumerable<T> tabs, Action<T, Guid> setPane) where T : class
    {
        if (SplitTree.ClosePane(layout, pane) is not (var tree, { } to)) return null;
        var focus = ShownRules.PaneOf(layout, focused);
        var gone = pane == focus ? active : (paneShown.TryGetValue(pane, out var paneTab) ? paneTab : null);
        paneShown.Remove(pane);
        foreach (var t in tabs.ToList()) setPane(t, to);
        if (pane == focus)
        {
            var kept = paneShown.TryGetValue(to, out var toTab) ? toTab : null;
            paneShown.Remove(to);
            return (tree, to, kept ?? gone);
        }
        if (to == focus) return (tree, focus, active ?? gone);
        if (gone != null) paneShown.TryAdd(to, gone);
        return (tree, focus, active);
    }

    /// What turning Split panes on or off does to a view window. Never anything while every window is out on the desktop
    /// (Show all windows), which would pull its windows back; the strips follow when it ends. Only a split view lays its
    /// windows out again (review-250 Low 1, review-250b O1).
    public static (bool Build, bool Resume) OnToggle(bool split, bool showingAll) => (!showingAll, split && !showingAll);
}
