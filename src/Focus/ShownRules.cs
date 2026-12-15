namespace FocusApp;

/// Which tabs are on screen (fractal PR 3a, review H4). Every pane of a shown view shows one tab: the focused pane
/// shows the view's active tab, every other pane its PaneShown entry. Callers that mean "on screen" ask here, never
/// "== ActiveTab". Pure and generic, so the tests check it without WPF; ShownRules.Views.cs has the Workspace forms.
/// With one pane every rule is today's expression: Shows is "== active", Replace moves only the active tab, and every
/// tab is in the same pane.
public static partial class ShownRules
{
    /// The pane a tab is in: its own when the tree has it, else the first pane.
    public static Guid PaneOf(SplitNode layout, Guid paneId) => SplitSave.PaneIn(layout, paneId);

    /// Whether two tabs are in the same pane (Neighbor stays inside the pane).
    public static bool SamePane(SplitNode layout, Guid a, Guid b) => PaneOf(layout, a) == PaneOf(layout, b);

    /// Each pane's shown tab, in pane order: the focused pane's is active, any other pane's is its PaneShown entry.
    /// A pane showing nothing gives nothing. An entry for a pane the tree no longer has is ignored.
    public static IEnumerable<T> Shown<T>(SplitNode layout, Guid focused, T? active, IReadOnlyDictionary<Guid, T> paneShown)
        where T : class
    {
        var focus = PaneOf(layout, focused);
        foreach (var p in SplitTree.Panes(layout))
            if ((p.Id == focus ? active : paneShown.GetValueOrDefault(p.Id)) is { } t) yield return t;
    }

    /// Each pane's shown tab with the focused pane's (active) last and once: the order the windows are laid out and
    /// raised in. One pane: active alone.
    public static IEnumerable<T> ShownFocusedLast<T>(SplitNode layout, Guid focused, T? active, IReadOnlyDictionary<Guid, T> paneShown)
        where T : class
    {
        foreach (var t in Shown(layout, focused, active, paneShown).Where(t => t != active).Distinct()) yield return t;
        if (active != null) yield return active;
    }

    /// The tab is the shown tab of some pane.
    public static bool Shows<T>(SplitNode layout, Guid focused, T? active, IReadOnlyDictionary<Guid, T> paneShown, T? tab)
        where T : class => tab != null && Shown(layout, focused, active, paneShown).Contains(tab);

    /// The pane other than the focused one that shows tab (its PaneShown entry); null when none, and always with one pane.
    public static Guid? OtherPaneOf<T>(SplitNode layout, Guid focused, IReadOnlyDictionary<Guid, T> paneShown, T? tab)
        where T : class
    {
        var focus = PaneOf(layout, focused);
        foreach (var p in SplitTree.Panes(layout))
            if (tab != null && p.Id != focus && paneShown.GetValueOrDefault(p.Id) == tab) return p.Id;
        return null;
    }

    /// fresh takes old's place: whichever pane showed old shows fresh. Returns the new active tab.
    public static T? ReplaceShown<T>(T? active, IDictionary<Guid, T> paneShown, T old, T fresh) where T : class
    {
        foreach (var p in paneShown.Where(kv => kv.Value == old).Select(kv => kv.Key).ToList()) paneShown[p] = fresh;
        return active == old ? fresh : active;
    }

    /// Each pane other than the focused one that has no entry shows its first tab that can show (canShow), if it has
    /// one; an entry kept stays. PaneShown is memory only: after a restart every pane comes back with a tab (sweep2 1).
    public static void FillUnshown<T>(SplitNode layout, Guid focused, IDictionary<Guid, T> paneShown, IEnumerable<T> tabs,
        Func<T, Guid> paneOf, Func<T, bool> canShow) where T : class
    {
        var focus = PaneOf(layout, focused);
        var list = tabs.Where(canShow).ToList();
        foreach (var p in SplitTree.Panes(layout).Select(p => p.Id).Where(p => p != focus && !paneShown.ContainsKey(p)).ToList())
            if (list.FirstOrDefault(t => PaneOf(layout, paneOf(t)) == p) is { } first) paneShown[p] = first;
    }

    /// The tab a view switch shows when the view has no active tab (after a restart it isn't saved): the first of
    /// ordered in the focused pane, else the first. Never another pane's while the focused one has tabs: that would
    /// move the focus there and leave the saved focused pane empty (review-292 M1).
    public static T? FocusedFirst<T>(SplitNode layout, Guid focused, IEnumerable<T> ordered, Func<T, Guid> paneOf) where T : class
    {
        var focus = PaneOf(layout, focused);
        var list = ordered.ToList();
        return list.FirstOrDefault(t => PaneOf(layout, paneOf(t)) == focus) ?? list.FirstOrDefault();
    }

    /// The panes whose shown tab is among leaving, each with that tab and where it was (at), taken before the tabs
    /// leave: a tab moved to another view has that view's pane id by the time a neighbour is picked (sweep2 2).
    public static List<(Guid Pane, T Tab, int At)> Leaving<T>(IReadOnlyDictionary<Guid, T> paneShown, IReadOnlyCollection<T> leaving,
        Func<T, int> at) where T : class =>
        paneShown.Where(kv => leaving.Contains(kv.Value)).Select(kv => (kv.Key, kv.Value, at(kv.Value))).ToList();

    /// After tabs left: each pane of left (Leaving) still with no entry shows neighbor(pane, the tab it showed, where it
    /// was), picked from that pane; none leaves it empty. True if any pane got a tab.
    public static bool Refill<T>(IDictionary<Guid, T> paneShown, IEnumerable<(Guid Pane, T Tab, int At)> left,
        Func<Guid, T, int, T?> neighbor) where T : class
    {
        var any = false;
        foreach (var (p, gone, at) in left)
            if (!paneShown.ContainsKey(p) && neighbor(p, gone, at) is { } n && n != gone) { paneShown[p] = n; any = true; }
        return any;
    }

    /// Entries for tabs that left the view go (as a removal clears the active tab).
    public static void Forget<T>(IDictionary<Guid, T> paneShown, Func<T, bool> stillIn) where T : class
    {
        foreach (var p in paneShown.Where(kv => !stillIn(kv.Value)).Select(kv => kv.Key).ToList()) paneShown.Remove(p);
    }
}
