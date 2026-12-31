using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Mouse-first All Open Apps rules and wiring across QuickSwitcher, ViewOverlay, and Pill_Click.
public class AllAppsSwitcherTests
{
    sealed record FakeView(string Name, bool Current, string[] Tabs);

    [Fact]
    public void GroupAllApps_OrdersCurrentViewFirst_PreservesRelativeOrder_AndSkipsEmptyViews()
    {
        var views = new[]
        {
            new FakeView("Work", false, ["Docs", "Mail"]),
            new FakeView("Empty", false, []),
            new FakeView("Code", true, ["IDE", "Terminal"]),
            new FakeView("EmptyCurrent", true, []),
            new FakeView("Chat", false, ["Slack"]),
        };

        var groups = AllAppsRules.GroupAllApps(views, v => v.Current, v => v.Tabs);
        Assert.Equal(["Code", "Work", "Chat"], groups.Select(g => g.View.Name).ToArray());
        Assert.Equal(["IDE", "Terminal"], groups[0].Tabs);
        Assert.Equal(["Docs", "Mail"], groups[1].Tabs);
        Assert.Equal(["Slack"], groups[2].Tabs);

        var flat = AllAppsRules.FlattenAllApps(views, v => v.Current, v => v.Tabs);
        Assert.Equal(["Code:IDE", "Code:Terminal", "Work:Docs", "Work:Mail", "Chat:Slack"],
            flat.Select(x => $"{x.View.Name}:{x.Tab}").ToArray());
    }

    [Fact]
    public void CapRecent_DeduplicatesPreservingFirst_RespectsCapAndSkip()
    {
        var items = new[] { "a", "b", "a", "c", "d", "b", "e", "f", "g" };

        Assert.Equal(["a", "b", "c", "d", "e"], AllAppsRules.CapRecent(items, x => x));
        Assert.Equal(["a", "b", "c"], AllAppsRules.CapRecent(items, x => x, max: 3));
        Assert.Equal(["b", "c", "d", "e", "f"], AllAppsRules.CapRecent(items, x => x, max: 5, skip: x => x == "a"));
        Assert.Empty(AllAppsRules.CapRecent(items, x => x, max: 0));
    }

    [Theory]
    [InlineData(0, 0, 0, "")]
    [InlineData(1, 1, 0, "")]
    [InlineData(3, 3, 0, "")]
    [InlineData(4, 4, 0, "")]
    [InlineData(5, 4, 1, "+1")]
    [InlineData(7, 4, 3, "+3")]
    [InlineData(10, 4, 6, "+6")]
    public void SliceBadges_CapsAtFourAndFormatsOverflow(int total, int expectedVisible, int expectedOverflow, string expectedText)
    {
        var tabs = Enumerable.Range(1, total).Select(i => $"Tab {i}").ToArray();
        var slice = AllAppsRules.SliceBadges(tabs);
        Assert.Equal(expectedVisible, slice.Visible.Count);
        Assert.Equal(expectedOverflow, slice.Overflow);
        Assert.Equal(expectedText, AllAppsRules.OverflowText(slice.Overflow));
        Assert.Equal(tabs.Take(expectedVisible), slice.Visible);
    }

    [Fact]
    public void ToggleVisibilityRules_HideDuringCycleOrQuery_AndRequireTwoViewsInOverlay()
    {
        Assert.True(AllAppsRules.ShowModeToggle(cycling: false, query: ""));
        Assert.True(AllAppsRules.ShowModeToggle(cycling: false, query: "   "));
        Assert.False(AllAppsRules.ShowModeToggle(cycling: true, query: ""));
        Assert.False(AllAppsRules.ShowModeToggle(cycling: false, query: "a"));

        Assert.False(AllAppsRules.ShowOverlayScopeToggle(0));
        Assert.False(AllAppsRules.ShowOverlayScopeToggle(1));
        Assert.True(AllAppsRules.ShowOverlayScopeToggle(2));
        Assert.True(AllAppsRules.ShowOverlayScopeToggle(5));
    }

    [Fact]
    public void QuickSwitcher_WiresViewsAllAppsToggle_FocusableFalse_AndRecentTabs()
    {
        var xaml = Read("QuickSwitcher.xaml");
        Assert.Contains("x:Name=\"ModeRow\"", xaml);
        Assert.Contains("x:Name=\"ViewsModeBtn\"", xaml);
        Assert.Contains("x:Name=\"AllAppsModeBtn\"", xaml);
        Assert.Contains("Content=\"Views\"", xaml);
        Assert.Contains("Content=\"All Apps\"", xaml);
        Assert.Contains("Focusable=\"False\"", xaml);

        var cs = Read("QuickSwitcher.xaml.cs");
        var rebuild = Body(cs, "void Rebuild()");
        Assert.Contains("if (_s.Closing || _s.InPick) return;", rebuild);
        Assert.Contains("AllAppsRules.ShowModeToggle(Cycling, q)", rebuild);
        Assert.Contains("RebuildAllApps()", rebuild);
        Assert.Contains("AddRecentSection(items)", rebuild);
        Assert.Contains("_lastQuery = q;", rebuild);
        Assert.Contains("sameQuery || q.Length == 0", rebuild);
        Assert.Contains("if (at < 0 && q.Length > 0) at = best;", rebuild);
        Assert.Contains("items.FindIndex(it => !it.Header && SelectionKey(it) == keep)", rebuild);

        var allApps = Body(cs, "void RebuildAllApps()");
        Assert.Contains("_lastQuery = \"\";", allApps);
        Assert.Contains("AddRecentSection(items)", allApps);
        Assert.Contains("AllAppsRules.GroupAllApps(", allApps);
        Assert.Contains("_views.OrderedViewTabs(ws)", allApps);
        Assert.Contains("SelectionKey(it) == keep", allApps);
        Assert.DoesNotContain("DetailColour = ws.Colour", allApps);

        var recent = Body(cs, "void AddRecentSection(");
        Assert.Contains("_views.RecentTabsExcludingCurrent(AllAppsRules.MaxRecent)", recent);
        Assert.Contains("new SwitcherItem(\"Recent\"", recent);
        Assert.Contains("Header = true", recent);

        var tabItem = Body(cs, "SwitcherItem TabItem(");
        Assert.Contains("_views.PickTab(ws, tab, \"quick switcher\")", tabItem);
        Assert.Contains("KeyId =", tabItem);
        Assert.Contains("DetailColour = ws.Colour", tabItem);
    }

    [Fact]
    public void ViewOverlay_WiresThisViewAllViewsScopeToggle_NoActivateSafeAndReanchored()
    {
        var cs = Read("ViewOverlay.xaml.cs");

        var toggleList = Body(cs, "void ToggleList(bool apps)");
        Assert.Contains("AllAppsRules.ShowOverlayScopeToggle(_views.Views.Count)", toggleList);
        Assert.Contains("_appsScope = AppsScope.ThisView;", toggleList);

        var tabRows = Body(cs, "List<SwitcherItem> TabRows()");
        Assert.Contains("_views.OrderedViewTabs(ws)", tabRows);
        Assert.Contains("_views.PillTabs(ws)", Body(cs, "void StepTabs("));

        var allTabRows = Body(cs, "List<SwitcherItem> AllTabRows()");
        Assert.Contains("AllAppsRules.FlattenAllApps(", allTabRows);
        Assert.Contains("_views.OrderedViewTabs(ws)", allTabRows);
        Assert.Contains("DetailColour = m.View.Colour", allTabRows);
        Assert.Contains("Picked(m.View, m.Tab, \"list\")", allTabRows);

        var scopeBar = Body(cs, "Sync) MakeScopeBar(");
        Assert.Contains("Content = \"This view\"", scopeBar);
        Assert.Contains("Content = \"All views\"", scopeBar);
        Assert.Contains("Focusable = false", scopeBar);
        Assert.Contains("opensUp ? new Thickness(0, 6, 0, 0) : new Thickness(0, 0, 0, 6)", scopeBar);

        var refreshApps = Body(cs, "void RefreshApps()");
        Assert.Contains("SetScopeToggle(showScope, _appsScope)", refreshApps);

        var listClass = Body(cs, "sealed class ViewOverlayList : Window");
        Assert.Contains("DockPanel.SetDock(_scopeBar, up ? Dock.Bottom : Dock.Top);", listClass);
        Assert.Contains("AnchorHook", listClass);
        Assert.Contains("OverlayPlace.ListAt(_pill, pos.cx, pos.cy, _work, _gap, _pillInset, _cardInset)", listClass);
    }

    [Fact]
    public void PillClick_WiresCachedInlineBadges_TabSubmenu_AndParentRowOpen_PreservingSubmenuInvariants()
    {
        var vw = Read("ViewWindow.xaml.cs");
        var pillClick = Body(vw, "void Pill_Click(");
        Assert.Contains("AddViewTabSubmenu(item, v)", pillClick);
        Assert.Contains("OpenViewFromParentRow(item, v, menu, me)", pillClick);
        Assert.Contains("ke.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None", pillClick);
        Assert.Contains("IsInSubmenu(we.OriginalSource as DependencyObject, menu)", pillClick);
        Assert.DoesNotContain("Header = \"This view\"", pillClick);
        Assert.DoesNotContain("AddViewOptions", pillClick);
        Assert.DoesNotContain("AddViewSplitRows", pillClick);

        var viewRow = Body(vw, "Grid ViewRow(Workspace v, ContextMenu menu)");
        Assert.Contains("SharedSizeGroup = \"ViewBadges\"", viewRow);

        var badges = Body(vw, "StackPanel? ViewIconBadges(Workspace v)");
        Assert.Contains("_views.OrderedViewTabs(v)", badges);
        Assert.Contains("AllAppsRules.SliceBadges(tabs)", badges);
        Assert.Contains("tab.Icon", badges);
        Assert.Contains("tab.FallbackGlyph", badges);
        Assert.Contains("AllAppsRules.OverflowText(slice.Overflow)", badges);
        Assert.DoesNotContain("Native.", badges);

        var submenu = Body(vw, "void AddViewTabSubmenu(MenuItem parent, Workspace v)");
        Assert.Contains("_views.OrderedViewTabs(v)", submenu);
        Assert.Contains("_views.PickTab(v, tab, \"view menu\")", submenu);
        Assert.Contains("ce.Handled = true;", submenu);

        var parentOpen = Body(vw, "void OpenViewFromParentRow(");
        Assert.Contains("cur is Button or MenuItem or Popup", parentOpen);
        Assert.Contains("_views.Open(v);", parentOpen);
    }
}
