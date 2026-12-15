namespace FocusApp;

/// Which pane a tab joining a view goes to (fractal PR 6, review M2). It sets the tab's pane only: where the tab
/// shows is placement (3b). Pure and generic; ShownRules.Views.cs has the Workspace forms. With one pane every
/// choice is that pane, so nothing changes until a view is split.
public static class PaneChoice
{
    /// A new window: its opener's pane when the opener is a tab of the view it joins (openerPane, else null) and
    /// that pane is still there, else the focused pane. A sort rule wins over this join, and uses Focused.
    public static Guid NewWindow(SplitNode layout, Guid focused, Guid? openerPane) =>
        openerPane is { } p && SplitTree.Contains(layout, p) ? p : Focused(layout, focused);

    /// The opener of a new window: the shown tab of the app that made it, the focused pane's (active) first, else
    /// another pane's (shown, in pane order). Null when no shown tab is that app's.
    public static T? Opener<T>(T? active, IEnumerable<T> shown, Func<T, bool> ofApp) where T : class =>
        active != null && ofApp(active) ? active : shown.FirstOrDefault(ofApp);

    /// A sort rule, the Brave extension, Move to view, a new web tab nothing opened: the focused pane (the first,
    /// when the focused one is gone).
    public static Guid Focused(SplitNode layout, Guid focused) => ShownRules.PaneOf(layout, focused);

    /// Restore and pop back in: the tab's own saved pane when the view still has it, else the first pane.
    public static Guid Back(SplitNode layout, Guid saved) => ShownRules.PaneOf(layout, saved);

    /// An email picked in the email panel shows in the focused pane, which becomes its pane (review M2). Another
    /// pane that showed it no longer does: a tab is shown in one pane at most.
    public static Guid EmailPicked<T>(SplitNode layout, Guid focused, IDictionary<Guid, T> paneShown, T tab) where T : class
    {
        var to = Focused(layout, focused);
        foreach (var p in paneShown.Where(kv => kv.Value == tab && kv.Key != to).Select(kv => kv.Key).ToList()) paneShown.Remove(p);
        return to;
    }
}
