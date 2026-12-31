using System.Xml.Linq;
using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

public class TabHistoryTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XName Tab = XName.Get("KeyboardNavigation.TabIndex");
    static readonly Func<TabVisit, bool> AllExist = _ => true;
    static TabVisit Visit() => new(Guid.NewGuid(), Guid.NewGuid());
    static XElement Named(XElement root, string name) => root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void Record_dedupes_consecutive_and_ignores_empty_ids()
    {
        var h = new TabHistory();
        var (a, b) = (Visit(), Visit());
        Assert.False(h.CanGoBack || h.CanGoForward || h.Current != null);
        Assert.False(h.Record(Guid.Empty, a.TabId));
        Assert.False(h.Record(a.WorkspaceId, Guid.Empty));
        Assert.True(h.Record(a.WorkspaceId, a.TabId));
        Assert.False(h.Record(a.WorkspaceId, a.TabId));
        Assert.Equal((1, (TabVisit?)a, false), (h.Count, h.Current, h.CanGoBack));
        Assert.True(h.Record(b.WorkspaceId, b.TabId));
        Assert.Equal((2, (TabVisit?)b, true, false), (h.Count, h.Current, h.CanGoBack, h.CanGoForward));
    }

    [Fact]
    public void Record_enforces_cap_at_50_and_truncates_forward_on_new_visit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TabHistory(0));
        var h = new TabHistory();
        var visits = Enumerable.Range(0, 65).Select(_ => Visit()).ToList();
        foreach (var v in visits) h.Record(v.WorkspaceId, v.TabId);
        Assert.Equal((50, (TabVisit?)visits[^1]), (h.Count, h.Current));

        var walked = new List<TabVisit> { h.Current!.Value };
        while (h.GoBack(AllExist) is { } back) walked.Add(back);
        walked.Reverse();
        Assert.Equal(visits.Skip(15).ToList(), walked);

        // Forward truncation on new visit after stepping back.
        var h2 = new TabHistory();
        var (a, b, c, d) = (Visit(), Visit(), Visit(), Visit());
        foreach (var v in new[] { a, b, c }) h2.Record(v.WorkspaceId, v.TabId);
        Assert.Equal(b, h2.GoBack(AllExist));
        Assert.Equal(c, h2.PeekForward(AllExist));
        Assert.True(h2.Record(d.WorkspaceId, d.TabId));
        Assert.False(h2.CanGoForward);
        Assert.Null(h2.PeekForward(AllExist));
        Assert.Equal(b, h2.GoBack(AllExist));
        Assert.Equal(a, h2.GoBack(AllExist));
        Assert.Null(h2.GoBack(AllExist));
    }

    [Fact]
    public void BeginNavigating_suppresses_recording_with_nested_and_idempotent_dispose()
    {
        var h = new TabHistory();
        var (a, b, c) = (Visit(), Visit(), Visit());
        h.Record(a.WorkspaceId, a.TabId);
        var outer = h.BeginNavigating();
        Assert.True(h.IsNavigating);
        using (h.BeginNavigating()) Assert.False(h.Record(b.WorkspaceId, b.TabId));
        Assert.True(h.IsNavigating);
        Assert.False(h.Record(b.WorkspaceId, b.TabId));
        outer.Dispose();
        outer.Dispose();
        Assert.False(h.IsNavigating);
        Assert.True(h.Record(c.WorkspaceId, c.TabId));
        Assert.Equal((2, (TabVisit?)a), (h.Count, h.PeekBack(AllExist)));
    }

    [Fact]
    public void GoBack_and_GoForward_skip_missing_and_same_as_current_without_corrupting_cursor()
    {
        var h = new TabHistory();
        var (a, b, c, d) = (Visit(), Visit(), Visit(), Visit());
        foreach (var v in new[] { a, b, c, d }) h.Record(v.WorkspaceId, v.TabId);

        var alive = new HashSet<TabVisit> { a, d };
        Assert.Equal(a, h.PeekBack(alive.Contains));
        Assert.Equal(a, h.GoBack(alive.Contains));
        Assert.Null(h.GoBack(alive.Contains));
        Assert.Equal(a, h.Current);
        Assert.Equal(d, h.PeekForward(alive.Contains));
        Assert.Equal(d, h.GoForward(alive.Contains));
        alive.Remove(a);
        Assert.Null(h.GoBack(alive.Contains));
        Assert.Equal(d, h.Current); // unchanged when no valid back target

        // Skipping same-as-current when an intervening tab closed: [x, a, b, a] with b closed -> x.
        var h2 = new TabHistory();
        var x = Visit();
        foreach (var v in new[] { x, a, b, a }) h2.Record(v.WorkspaceId, v.TabId);
        var alive2 = new HashSet<TabVisit> { x, a };
        Assert.Equal(x, h2.PeekBack(alive2.Contains));
        Assert.Equal(x, h2.GoBack(alive2.Contains));
    }

    [Fact]
    public void RecentDistinct_and_Prune_handle_ordering_dedupe_exclusion_and_cursor()
    {
        var h = new TabHistory();
        var (a, b, c, d) = (Visit(), Visit(), Visit(), Visit());
        foreach (var v in new[] { a, b, c, b, d }) h.Record(v.WorkspaceId, v.TabId);
        var alive = new HashSet<TabVisit> { a, b, d }; // c closed
        Assert.Equal([b, a], h.RecentDistinct(8, alive.Contains, exclude: d));
        Assert.Equal([d, b], h.RecentDistinct(2, alive.Contains));
        Assert.Empty(h.RecentDistinct(0, AllExist));
        Assert.Equal(b, h.GoBack(alive.Contains));
        Assert.Equal([a, d], h.RecentDistinct(8, alive.Contains, exclude: b));

        var p = new TabHistory();
        foreach (var v in new[] { a, b, a, c }) p.Record(v.WorkspaceId, v.TabId);
        Assert.Equal(a, p.GoBack(AllExist));
        Assert.False(p.Prune(AllExist));
        var kept = new HashSet<TabVisit> { a, c };
        Assert.True(p.Prune(kept.Contains));
        Assert.Equal((2, (TabVisit?)a, false, true), (p.Count, p.Current, p.CanGoBack, p.CanGoForward));
        kept.Remove(a);
        Assert.True(p.Prune(kept.Contains));
        Assert.Equal((1, (TabVisit?)c), (p.Count, p.Current));
        kept.Clear();
        Assert.True(p.Prune(kept.Contains));
        Assert.Equal((0, (TabVisit?)null), (p.Count, p.Current));
    }

    [Fact]
    public void BackTooltip_and_ShouldRecordCause_cover_all_cases()
    {
        Assert.Equal("No recent tab", TabHistory.BackTooltip(null, null));
        Assert.Equal("No recent tab", TabHistory.BackTooltip("  ", ""));
        Assert.Equal("Back to Budget.xlsx · Finance", TabHistory.BackTooltip("Budget.xlsx", "Finance"));
        Assert.Equal("Back to (untitled) · Work", TabHistory.BackTooltip("", "Work"));
        Assert.Equal("Back to Docs", TabHistory.BackTooltip("Docs", null));
        Assert.True(TabHistory.ShouldRecordCause(null) && TabHistory.ShouldRecordCause("view switch") && TabHistory.ShouldRecordCause("key"));
        Assert.False(TabHistory.ShouldRecordCause("restore") || TabHistory.ShouldRecordCause(StrayRule.BehindCause)
            || TabHistory.ShouldRecordCause("re-attached after a cancelled logoff") || TabHistory.ShouldRecordCause("parked")
            || TabHistory.ShouldRecordCause("reopened"));
    }

    [Fact]
    public void ViewWindow_xaml_and_wiring_match_chrome_tab_order_and_xbutton_contract()
    {
        var vw = XDocument.Parse(Read("ViewWindow.xaml")).Root!;
        var tb = XDocument.Parse(Read("TabBar.xaml")).Root!;
        var back = Named(vw, "BackButton");
        var search = Named(vw, "SearchButton");
        Assert.Equal(("\uE72B", "{StaticResource IconBtn}", "False", "True", "True", "BackButton_Click", "BackButton_ToolTipOpening", "BackButton_ContextMenuOpening"),
            ((string?)back.Attribute("Content"), (string?)back.Attribute("Style"), (string?)back.Attribute("IsEnabled"),
             (string?)back.Attribute("ToolTipService.ShowOnDisabled"), (string?)back.Attribute("ContextMenuService.ShowOnDisabled"),
             (string?)back.Attribute("Click"), (string?)back.Attribute("ToolTipOpening"), (string?)back.Attribute("ContextMenuOpening")));
        Assert.Equal(("\uE721", "{StaticResource IconBtn}", "SearchButton_PreviewMouseLeftButtonDown", "SearchButton_Click", "Search views and tabs"),
            ((string?)search.Attribute("Content"), (string?)search.Attribute("Style"), (string?)search.Attribute("PreviewMouseLeftButtonDown"),
             (string?)search.Attribute("Click"), (string?)search.Attribute("ToolTip")));

        var stops = vw.Descendants().Select(e => (Name: (string?)e.Attribute(X + "Name"), Index: (string?)e.Attribute(Tab)))
            .Where(s => s.Index != null && s.Name != "RenameBox").Select(s => s.Index!).ToList();
        Assert.Equal(stops.Count, stops.Distinct().Count());
        int TabOf(XElement root, string name) => int.Parse((string)Named(root, name).Attribute(Tab)!);
        int[] order = [TabOf(vw, "Pill"), TabOf(vw, "BackButton"), TabOf(vw, "SearchButton"), TabOf(tb, "Strip"),
            TabOf(vw, "AddButton"), TabOf(vw, "LaunchpadButton"), TabOf(vw, "EmailTabs"), TabOf(vw, "TaskActionsButton"),
            TabOf(vw, "UpdatePillButton"), TabOf(vw, "PopButton"), TabOf(vw, "OverviewButton"), TabOf(vw, "MaxButton"), TabOf(vw, "AddressBar")];
        for (var i = 1; i < order.Length; i++) Assert.True(order[i - 1] < order[i]);

        var vwCs = Read("ViewWindow.xaml.cs");
        Assert.Contains("_views.HistoryChanged += SyncBackButton;", vwCs);
        Assert.Contains("_views.HistoryChanged -= SyncBackButton;", vwCs);
        Assert.Contains("_views.RecentTabsExcludingCurrent(8, _active)", vwCs);
        Assert.Contains("_views.PickTab(ws, tab, \"recent menu\")", vwCs);
        Assert.Contains("_views.Focused(_ws, recordVisit: !SuppressVisitOnActivate())", vwCs);
        Assert.Contains("_views.SwitcherJustClosed()", vwCs);
        Assert.Contains("_views.ToggleSwitcher();", vwCs);
        Assert.Contains("TopRow.PreviewMouseDown += Chrome_PreviewMouseDown;", vwCs);
        Assert.Contains("ViewStripRow.PreviewMouseDown += Chrome_PreviewMouseDown;", vwCs);
        Assert.DoesNotContain("PreviewMouseDown += Chrome_PreviewMouseDown;", vwCs
            .Replace("TopRow.PreviewMouseDown += Chrome_PreviewMouseDown;", "")
            .Replace("ViewStripRow.PreviewMouseDown += Chrome_PreviewMouseDown;", ""));

        var tabBar = Read("TabBar.xaml.cs");
        Assert.Contains("MouseButton.XButton1", tabBar);
        Assert.Contains("MouseButton.XButton2", tabBar);
        var overlay = Read("ViewOverlay.xaml.cs");
        Assert.Contains("Pill.PreviewMouseDown +=", overlay);
        Assert.Contains("MouseButton.XButton1", overlay);
        Assert.Contains("MouseButton.XButton2", overlay);
        var caption = Read("ViewWindow.Caption.cs");
        Assert.Contains("WM_NCXBUTTONDOWN or WM_NCXBUTTONDBLCLK", caption);
        Assert.Contains("HTCAPTION", caption);
        Assert.Contains("if (Contains(BackButton, x, y) || Contains(SearchButton, x, y)) return false;", Body(caption, "bool IsCaption("));
        var vm = Read("ViewManager.cs");
        Assert.Contains("_restoringStartup = true;", vm);
        Assert.Contains("PruneTabHistory();", vm);
        Assert.Contains("using (_tabHistory.BeginNavigating()) main.SwitchTo(next);", vm);
        Assert.Contains("if (onScreen && Native.GetForegroundWindow() == hwnd) RecordTabVisit(fgTab.Ws, fgTab.Tab);", vm);
        var pickTab = Body(Read("ViewManager.Overlay.cs"), "public void PickTab(");
        Assert.Contains("var tabId = tab.TabId;", pickTab);
        Assert.Contains("ws.Tabs.FirstOrDefault(t => t.TabId == tabId)", pickTab);
        var restore = Read("ViewManager.Restore.cs");
        Assert.Contains("if (was == null) f.Tab.TabId = tab.TabId;", restore);
        var ga = Read("ViewManager.GettingAround.cs");
        Assert.Contains("RecentTabsExcludingCurrent(", ga);
        Assert.Contains("_tabHistory.BeginNavigating()", ga);
        Assert.Contains("PickTab(ws, tab, forward ? \"forward\" : \"back\")", ga);
    }
}
