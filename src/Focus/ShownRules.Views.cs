namespace FocusApp;

/// ShownRules on a view (app only: Workspace and IViewHost need WPF). One pane: each is today's expression.
public static partial class ShownRules
{
    /// The tree ws is shown with: its own with Split panes on, one pane with it off (PanePlacement.Effective).
    public static SplitNode LayoutOf(Workspace ws) =>
        PanePlacement.Effective(Settings.Current.SplitPanes, ws.Layout, ws.FocusedPane);

    /// tab is the shown tab of one of ws's panes (today: ws.ActiveTab == tab).
    public static bool Shows(Workspace ws, TabBase? tab) =>
        Shows(LayoutOf(ws), ws.FocusedPane, ws.ActiveTab, ws.PaneShown, tab);

    /// Each pane's shown tab (today: ws.ActiveTab, when set).
    public static IEnumerable<TabBase> ShownTabs(Workspace ws) => Shown(LayoutOf(ws), ws.FocusedPane, ws.ActiveTab, ws.PaneShown);

    /// tab is shown in a pane other than the focused one (never with one pane).
    public static bool ShowsInOtherPane(Workspace ws, TabBase? tab) => OtherPaneOf(ws, tab) != null;

    /// The pane other than the focused one that shows tab; null with one pane.
    public static Guid? OtherPaneOf(Workspace ws, TabBase? tab) => OtherPaneOf(LayoutOf(ws), ws.FocusedPane, ws.PaneShown, tab);

    /// host is showing ws and tab is the shown tab of one of its panes; the focused pane's is the host's own
    /// active tab (today: host.CurrentView == ws and host.ActiveTab == tab).
    public static bool HostShows(IViewHost? host, Workspace ws, TabBase? tab) =>
        host != null && host.CurrentView == ws && Shows(LayoutOf(ws), ws.FocusedPane, host.ActiveTab, ws.PaneShown, tab);

    /// Show tab, which host shows (HostShows), where it is: a tab of another pane is laid out in that pane and the
    /// focused pane keeps its tab (review-248 Medium); any other goes through ShowTab (today: always ShowTab).
    public static void ShowWhereShown(IViewHost host, Workspace ws, TabBase tab, string cause)
    {
        if (ShowsInOtherPane(ws, tab)) host.PlaceShown();
        else host.ShowTab(ws, tab, cause);
    }

    /// fresh takes old's place in ws: the same index, area and pane, and it is shown wherever old was
    /// (today: ws.Tabs[i] = fresh; if (ws.ActiveTab == old) ws.ActiveTab = fresh). False when old isn't in ws.
    public static bool Replace(Workspace ws, TabBase old, TabBase fresh)
    {
        if (ws.Tabs.IndexOf(old) is not (>= 0 and var at)) return false;
        fresh.Area = old.Area;
        fresh.PaneId = old.PaneId;
        var active = ReplaceShown(ws.ActiveTab, ws.PaneShown, old, fresh);
        ws.Tabs[at] = fresh;
        if (active != ws.ActiveTab) ws.ActiveTab = active;
        return true;
    }

    /// A tab moved in from another view goes to ws's focused pane (or its first): its old pane id names a pane of
    /// the view it left.
    public static void MovedIn(Workspace ws, TabBase tab) => tab.PaneId = PaneChoice.Focused(ws.Layout, ws.FocusedPane);

    /// A new window joining ws: its opener's pane when the opener is a tab of ws, else the focused pane.
    public static void JoinedFrom(Workspace ws, TabBase tab, TabBase? opener) =>
        tab.PaneId = PaneChoice.NewWindow(ws.Layout, ws.FocusedPane,
            opener != null && ws.Tabs.Contains(opener) ? PaneOf(ws.Layout, opener.PaneId) : null);

    /// Restore and pop back in: the saved pane when ws still has it, else its first.
    public static void Back(Workspace ws, TabBase tab, Guid saved) => tab.PaneId = PaneChoice.Back(ws.Layout, saved);

    /// An email picked in the email panel goes to ws's focused pane (review M2).
    public static void EmailPicked(Workspace ws, TabBase tab) =>
        tab.PaneId = PaneChoice.EmailPicked(ws.Layout, ws.FocusedPane, ws.PaneShown, tab);
}
