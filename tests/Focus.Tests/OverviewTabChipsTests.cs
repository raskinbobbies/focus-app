using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Clickable tab chips & tab-title filtering in All Views Overview (PR 5).
public class OverviewTabChipsTests
{
    [Fact]
    public void SplitTile_reserves_non_overlapping_bottom_chip_strip_when_tabs_present()
    {
        var tile = new OvRect(10, 20, 320, 180);
        var (preview, strip) = OverviewRules.SplitTile(tile, hasTabs: true);
        Assert.Equal(tile.X, preview.X);
        Assert.Equal(tile.Y, preview.Y);
        Assert.Equal(tile.W, preview.W);
        Assert.Equal(tile.H - OverviewRules.ChipStripHeight, preview.H);
        Assert.Equal(tile.X, strip.X);
        Assert.Equal(preview.Bottom, strip.Y);
        Assert.Equal(tile.W, strip.W);
        Assert.Equal(OverviewRules.ChipStripHeight, strip.H);
        Assert.Equal(tile.Bottom, strip.Bottom);
        Assert.True(preview.Bottom <= strip.Y);
    }

    [Fact]
    public void SplitTile_keeps_full_tile_for_empty_views_or_tiny_invalid_tiles()
    {
        var tile = new OvRect(10, 20, 320, 180);
        var (noTabsPreview, noTabsStrip) = OverviewRules.SplitTile(tile, hasTabs: false);
        Assert.Equal(tile, noTabsPreview);
        Assert.Equal(0, noTabsStrip.H);

        var tiny = new OvRect(0, 0, 100, 40); // shorter than ChipStripHeight + MinPreviewHeight
        var (tinyPreview, tinyStrip) = OverviewRules.SplitTile(tiny, hasTabs: true);
        Assert.Equal(tiny, tinyPreview);
        Assert.Equal(0, tinyStrip.H);

        var zero = new OvRect(0, 0, 0, 0);
        var (zeroPreview, zeroStrip) = OverviewRules.SplitTile(zero, hasTabs: true);
        Assert.Equal(zero, zeroPreview);
        Assert.Equal(0, zeroStrip.H);
    }

    [Fact]
    public void MatchesView_matches_view_name_or_any_tab_title_case_insensitively()
    {
        string?[] tabs = ["Budget.xlsx - Excel", "Slack - General", null];
        Assert.True(OverviewRules.MatchesView("Finance", tabs, ""));
        Assert.True(OverviewRules.MatchesView("Finance", tabs, null));
        Assert.True(OverviewRules.MatchesView("Finance", tabs, "fin"));
        Assert.True(OverviewRules.MatchesView("Finance", tabs, "BUDGET"));
        Assert.True(OverviewRules.MatchesView("Finance", tabs, "slack"));
        Assert.False(OverviewRules.MatchesView("Finance", tabs, "spotify"));
        Assert.False(OverviewRules.MatchesView("Finance", [], "slack"));
        Assert.True(OverviewRules.MatchesTab("Budget.xlsx - Excel", "excel"));
        Assert.False(OverviewRules.MatchesTab("Budget.xlsx - Excel", ""));
        Assert.False(OverviewRules.MatchesTab(null, "excel"));
    }

    [Fact]
    public void PlanChips_fits_all_tabs_without_overflow_when_width_allows()
    {
        var plan = OverviewRules.PlanChips(["Code", "Chrome", "Slack"], stripWidth: 300, filter: "", activeIndex: 1);
        Assert.Equal([0, 1, 2], plan.Visible);
        Assert.Empty(plan.Overflow);
        Assert.Empty(plan.Matching);
    }

    [Fact]
    public void PlanChips_calculates_overflow_and_keeps_active_tab_visible()
    {
        var titles = new[] { "Code", "Chrome", "Slack", "Spotify", "Notes" };
        // usable = 260 - 8 = 252; with overflow (32): floor((252 - 32) / 76) = 2 visible + 3 overflow.
        var firstActive = OverviewRules.PlanChips(titles, stripWidth: 260, filter: "", activeIndex: 0);
        Assert.Equal([0, 1], firstActive.Visible);
        Assert.Equal([2, 3, 4], firstActive.Overflow);

        // When active tab is in the overflow tail, it stays visible in the last visible slot.
        var tailActive = OverviewRules.PlanChips(titles, stripWidth: 260, filter: "", activeIndex: 4);
        Assert.Equal([0, 4], tailActive.Visible);
        Assert.Equal([1, 2, 3], tailActive.Overflow);
    }

    [Fact]
    public void PlanChips_prioritizes_matching_tabs_first_when_filtering()
    {
        var titles = new[] { "Alpha", "Slack", "Beta", "Spotify", "Notes" };
        var plan = OverviewRules.PlanChips(titles, stripWidth: 260, filter: "s", activeIndex: 0);
        // Matching tabs: Slack (1), Spotify (3), Notes (4) — pushed ahead of Alpha (0) and Beta (2).
        Assert.Equal([1, 3], plan.Visible);
        Assert.Equal([4, 0, 2], plan.Overflow);
        Assert.Equal(new HashSet<int> { 1, 3, 4 }, plan.Matching);
    }

    [Fact]
    public void PlanChips_handles_empty_or_narrow_strips_gracefully()
    {
        Assert.Empty(OverviewRules.PlanChips([], stripWidth: 300).Visible);
        Assert.Empty(OverviewRules.PlanChips(["A"], stripWidth: 0).Visible);
        Assert.Empty(OverviewRules.PlanChips(["A"], stripWidth: double.NaN).Visible);
        var singleNarrow = OverviewRules.PlanChips(["A"], stripWidth: 50);
        Assert.Equal([0], singleNarrow.Visible);
        Assert.Empty(singleNarrow.Overflow);
    }

    [Fact]
    public void Wiring_Overview_uses_previewRect_for_panes_and_wires_PickTab()
    {
        var vm = Read("ViewManager.Overview.cs");
        var toggle = Body(vm, "public void ToggleOverview(string how)");
        Assert.Contains("(ws, tab) => PickTab(ws, tab, \"overview\")", toggle);

        var ow = Read("OverviewWindow.cs");
        var draw = Body(ow, "void Draw()");
        Assert.Contains("OverviewRules.MatchesView(", draw);

        var drawView = Body(ow, "void DrawView(");
        Assert.Contains("var (previewRect, chipRect) = OverviewRules.SplitTile(tile, view.Tabs.Count > 0);", drawView);
        Assert.Contains("OverviewRules.PaneInTile(new OvRect(px.Left, px.Top, px.Width, px.Height), window, previewRect);", drawView);
        Assert.DoesNotContain("window, tile);", drawView);
        Assert.Contains("if (chipRect.H > 0) DrawChipStrip(view, chipRect);", drawView);

        var chip = Body(ow, "Button TabChip(");
        Assert.Contains("btn.MouseLeftButtonUp += (_, e) => e.Handled = true;", chip);
        Assert.Contains("btn.Click += (_, e) => { e.Handled = true; LandTab(view, tab); };", chip);

        var strip = Body(ow, "void DrawChipStrip(");
        Assert.DoesNotContain("HorizontalAlignment.Left", strip);
        Assert.Contains("Padding = new Thickness(OverviewRules.StripPadX, 1, OverviewRules.StripPadX, 1)", strip);

        var click = Body(ow, "void Click(Point p)");
        Assert.Contains("if (!_mouseDown) return;", click);
        Assert.Contains("CloseOverflowMenu();", draw);
        Assert.Contains("CloseOverflowMenu();", Body(ow, "protected override void OnClosed("));
        Assert.Contains("CloseOverflowMenu();", Body(ow, "void OpenOverflowMenu("));
        Assert.Contains("FlushDeferredDraw();", Body(ow, "void OpenOverflowMenu("));
        Assert.Contains("AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => { _mouseDown = false; FlushDeferredDraw(); }), handledEventsToo: true);", ow);
        Assert.Contains("t.PropertyChanged -= OnTab;", Body(ow, "void Watch()"));
        Assert.Contains("nameof(TabBase.Title) or nameof(TabBase.Icon)", Body(ow, "void OnTab("));
        Assert.Contains("if (ShouldDeferTabRedraw()) { _deferredDraw = true; return; }", Body(ow, "void OnTab("));
        Assert.Contains("if (ShouldDeferTabRedraw()) { _deferredDraw = true; return; }", Body(ow, "void DrawSoon()"));
        Assert.Contains("Mouse.LeftButton == MouseButtonState.Pressed", ow);
    }
}
