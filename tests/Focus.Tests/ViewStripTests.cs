using System.Text.Json;
using System.Xml.Linq;
using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

public class ViewStripTests
{
    [Theory]
    [InlineData(double.NaN, 0, false, 3), InlineData(0, 0, false, 3), InlineData(-100, 0, false, 3)]
    [InlineData(980, 0, false, 2), InlineData(980, 150, false, 1), InlineData(980, 350, false, 1)]
    [InlineData(1280, 0, false, 5), InlineData(1280, 96, false, 4), InlineData(1280, 180, false, 3), InlineData(1280, 260, false, 3)]
    [InlineData(1280, 0, true, 5), InlineData(1280, 96, true, 4), InlineData(1280, 260, true, 2)]
    [InlineData(1500, 0, false, 5), InlineData(1500, 260, false, 5), InlineData(1920, 400, false, 5)]
    public void MaxInlinePills_AdaptsToWindowWidthExtraChromeAndShowingAll(double width, double extraChrome, bool showingAll, int expected)
    {
        Assert.Equal((385, 220, 52, 96, 115),
            (ViewStripRules.BaseChromeWidth, ViewStripRules.MinTopSlotWidth, ViewStripRules.MenuPillReserve,
                ViewStripRules.ShowingAllMenuReserve, ViewStripRules.PillSlotWidth));
        Assert.Equal(expected, ViewStripRules.MaxInlinePills(width, extraChrome, showingAll));
    }

    [Fact]
    public void SelectVisibleViews_RespectsWidthBudget_OverflowCount_AndAlwaysKeepsActiveViewVisible()
    {
        var views = new[] { "v0", "v1", "v2", "v3", "v4", "v5" };

        var (empty, emptyOverflow) = ViewStripRules.SelectVisibleViews(1280, Array.Empty<string>(), null);
        Assert.Empty(empty);
        Assert.Equal(0, emptyOverflow);

        // Fits within budget (4 at 1280px with 96px extra chrome).
        var (allFour, zeroOverflow) = ViewStripRules.SelectVisibleViews(1280, views[..4], views[2], extraChromeWidth: 96);
        Assert.Equal(views[..4], allFour);
        Assert.Equal(0, zeroOverflow);

        // Exceeds budget, active view already in first 4.
        var (activeInHead, overHead) = ViewStripRules.SelectVisibleViews(1280, views, views[1], extraChromeWidth: 96);
        Assert.Equal(["v0", "v1", "v2", "v3"], activeInHead);
        Assert.Equal(2, overHead);

        // Exceeds budget, active view past slot 4 -> swaps into last slot so active is always shown.
        var (activeInTail, overTail) = ViewStripRules.SelectVisibleViews(1280, views, views[5], extraChromeWidth: 96);
        Assert.Equal(["v0", "v1", "v2", "v5"], activeInTail);
        Assert.Equal(2, overTail);

        // Narrow window (980px + heavy chrome -> 1 slot) still keeps active view visible.
        var (narrow, overNarrow) = ViewStripRules.SelectVisibleViews(980, views, views[4], extraChromeWidth: 260);
        Assert.Equal(["v4"], narrow);
        Assert.Equal(5, overNarrow);

        // ShowingAll uses ShowingAllMenuReserve (96px -> 2 slots at 1280px + 260px chrome) and does not pull an unfocused view forward.
        var (showingAll, overAll) = ViewStripRules.SelectVisibleViews(1280, views, views[5], showingAll: true, extraChromeWidth: 260);
        Assert.Equal(["v0", "v1"], showingAll);
        Assert.Equal(4, overAll);
    }

    [Fact]
    public void ShouldBeginActivePillRename_OnlyTriggersWhenClick1PressedSameActivePill()
    {
        var (a, b) = (new object(), new object());
        Assert.True(ViewStripRules.ShouldBeginActivePillRename(2, a, a, a, showingAll: false));
        Assert.False(ViewStripRules.ShouldBeginActivePillRename(1, a, a, a, showingAll: false));
        // Double-clicking an inactive pill switches on click 1 (firstPressView is null), so click 2 must not rename.
        Assert.False(ViewStripRules.ShouldBeginActivePillRename(2, b, b, null, showingAll: false));
        Assert.False(ViewStripRules.ShouldBeginActivePillRename(2, b, b, a, showingAll: false));
        Assert.False(ViewStripRules.ShouldBeginActivePillRename(2, a, b, a, showingAll: false));
        Assert.False(ViewStripRules.ShouldBeginActivePillRename(2, a, a, a, showingAll: true));
    }

    [Fact]
    public void OverflowLabel_Peek_MiddleClick_DropTarget_And_Help_Rules()
    {
        Assert.Equal((250, 220, 250), (ViewStripRules.HoverOpenMs, ViewStripRules.HoverCloseMs, ViewStripRules.HoverWatchMs));
        Assert.Equal("Not focused", ViewStripRules.OverflowLabel(showingAll: true, viewCount: 3, overflowCount: 2));
        Assert.Equal("No views", ViewStripRules.OverflowLabel(showingAll: false, viewCount: 0, overflowCount: 0));
        Assert.Equal("+3", ViewStripRules.OverflowLabel(showingAll: false, viewCount: 7, overflowCount: 3));
        Assert.Equal("", ViewStripRules.OverflowLabel(showingAll: false, viewCount: 3, overflowCount: 0));

        Assert.True(ViewStripRules.ShouldOpenPeek(true, false, false));
        Assert.False(ViewStripRules.ShouldOpenPeek(false, false, false));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, true, false));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, true));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, false, pillExposedUnderCursor: false));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, false, overviewOpen: true));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, false, switcherOpen: true));
        Assert.True(ViewStripRules.ShouldOpenPeek(true, false, false, pillExposedUnderCursor: true, overviewOpen: false, switcherOpen: false));

        Assert.True(ViewStripRules.ShouldKeepPeekOpen(true, false, false, false, false));
        Assert.False(ViewStripRules.ShouldKeepPeekOpen(false, false, false, false, false));
        Assert.False(ViewStripRules.ShouldKeepPeekOpen(true, true, false, false, false));
        Assert.False(ViewStripRules.ShouldKeepPeekOpen(true, false, true, false, false));
        Assert.False(ViewStripRules.ShouldKeepPeekOpen(true, false, false, true, false));
        Assert.False(ViewStripRules.ShouldKeepPeekOpen(true, false, false, false, true));

        Assert.Equal(PeekWatchAction.HideNow, ViewStripRules.DecidePeekWatch(canStayOpen: false, cursorExposed: true, cursorInBounds: true));
        Assert.Equal(PeekWatchAction.HideNow, ViewStripRules.DecidePeekWatch(canStayOpen: false, cursorExposed: false, cursorInBounds: false));
        Assert.Equal(PeekWatchAction.Keep, ViewStripRules.DecidePeekWatch(canStayOpen: true, cursorExposed: true, cursorInBounds: true));
        Assert.Equal(PeekWatchAction.HideNow, ViewStripRules.DecidePeekWatch(canStayOpen: true, cursorExposed: false, cursorInBounds: true));
        Assert.Equal(PeekWatchAction.StartClose, ViewStripRules.DecidePeekWatch(canStayOpen: true, cursorExposed: false, cursorInBounds: false));

        Assert.False(ViewStripRules.CanMiddleClickClose(0));
        Assert.True(ViewStripRules.CanMiddleClickClose(1));

        var (a, b) = (new object(), new object());
        Assert.Null(ViewStripRules.ResolveDropTarget<object>(a, null));
        Assert.Null(ViewStripRules.ResolveDropTarget(a, a));
        Assert.Same(b, ViewStripRules.ResolveDropTarget(a, b));
        Assert.False(ViewStripRules.CanDropTabs(a, a, 1));
        Assert.False(ViewStripRules.CanDropTabs(a, b, 0));
        Assert.True(ViewStripRules.CanDropTabs(a, b, 2));

        Assert.Contains("1 tab", ViewStripRules.AccessibleHelp("Work", 1, parked: false));
        Assert.Contains("3 tabs", ViewStripRules.AccessibleHelp("Work", 3, parked: false));
        Assert.Contains("parked", ViewStripRules.AccessibleHelp("Old", 2, parked: true));
    }

    [Fact]
    public void Settings_ShowViewStrip_RemainsBackwardsCompatibleForJsonParsing()
    {
        Assert.True(new Settings().ShowViewStrip);
        Assert.True(Settings.Parse("{}").ShowViewStrip);
        Assert.False(Settings.Parse("""{"ShowViewStrip": false}""").ShowViewStrip);
        Assert.True(Settings.Parse("""{"ShowViewStrip": "not-a-bool"}""").ShowViewStrip);
        Assert.False(Settings.Parse(JsonSerializer.Serialize(new Settings { ShowViewStrip = false })).ShowViewStrip);
    }

    [Fact]
    public void ViewWindow_SingleRowLayout_Caption_Drag_And_InlinePills_WiringAreIntact()
    {
        var doc = XDocument.Parse(Read("ViewWindow.xaml"));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "ViewStripRow");
        Assert.Equal(3, doc.Descendants(p + "RowDefinition").Count());
        var topRow = doc.Descendants(p + "DockPanel").Single(e => (string?)e.Attribute(x + "Name") == "TopRow");
        Assert.Equal("0", (string?)topRow.Attribute("Grid.Row"));
        Assert.NotNull(topRow.Descendants(p + "StackPanel").Single(e => (string?)e.Attribute(x + "Name") == "ViewStripPanel"));
        Assert.Equal("2", (string?)doc.Descendants(p + "Border").Single(e => (string?)e.Attribute(x + "Name") == "BottomRow").Attribute("Grid.Row"));

        var caption = Read("ViewWindow.Caption.cs");
        Assert.DoesNotContain("ViewStripRow", caption);
        Assert.Contains("_stripPills.Any(p => p.View != _ws && Contains(p.Pill, mp.X, mp.Y))", Body(caption, "bool CaptionMessage("));
        Assert.Contains("if (Contains(ViewPillsArea, x, y)) return false;", Body(caption, "bool IsCaption("));

        var drag = Read("ViewWindow.TabDrag.cs");
        Assert.Contains("ViewStripDropAt(tabs, at)", Body(drag, "bool ITabDragHost.DragOver("));
        Assert.Contains("DropOnViewStrip(tabs)", Body(drag, "void ITabDragHost.Drop("));
        Assert.Contains("HideViewStripDropHighlight();", Body(drag, "void ITabDragHost.DragZones("));

        var strip = Read("ViewWindow.ViewStrip.cs");
        Assert.DoesNotContain("WindowIcon(", strip);
        Assert.DoesNotContain("Hide view strip", strip);
        var extraChrome = Body(strip, "double ExtraViewStripChromeWidth()");
        Assert.DoesNotContain("_emailTabs", extraChrome);
        Assert.DoesNotContain("TaskTimerBadge", extraChrome);
        Assert.DoesNotContain("TaskActionsPanel", extraChrome);
        Assert.Contains("ActiveTaskDisplay.FindLinkedView(_views.ActiveTask, _workspaces)", extraChrome);
        var initStrip = Body(strip, "void InitViewStrip()");
        Assert.DoesNotContain("_emailTabs", initStrip);
        Assert.Contains("_views.ActiveTaskChanged += RefreshBudgetIfChanged;", initStrip);
        Assert.Contains("_views.ActiveTaskChanged -= RefreshBudgetIfChanged;", initStrip);
        Assert.Contains("AllowsTransparency = true", strip);
        Assert.Contains("StaysOpen = true", strip);
        Assert.Contains("ViewStripRules.SelectVisibleViews(", strip);
        Assert.Contains("Contains(ViewStripPanel, p.X, p.Y)", Body(strip, "bool ViewStripDropAt("));
        Assert.Contains("ShouldBeginActivePillRename(", Body(strip, "(Button Pill, Border Chrome) BuildViewStripPill("));
        Assert.Contains("BeginRename();", Body(strip, "(Button Pill, Border Chrome) BuildViewStripPill("));
        Assert.Contains("!SystemParameters.HighContrast && v.Parked ? 0.55 : 1.0", Body(strip, "(Button Pill, Border Chrome) BuildViewStripPill("));
        var peekRow = Body(strip, "Button BuildPeekRow(");
        Assert.Contains("!SystemParameters.HighContrast && (tab.IsClosed || tab.HelperStopped) ? 0.55 : 1.0", peekRow);
        Assert.Contains("Style = PeekRowStyle", peekRow);
        Assert.DoesNotContain("SetResourceReference(Control.ForegroundProperty", peekRow);
        Assert.Contains("new Setter(Control.ForegroundProperty, new DynamicResourceExtension(\"Fg\"))", Body(strip, "static Style MakePeekRowStyle()"));
        Assert.Contains("StripText(tab.FallbackGlyph, size - 2, null,", Body(strip, "static UIElement MakeCachedTabIcon("));
        var canOpen = Body(strip, "bool CanOpenViewStripPeek(Button pill)");
        Assert.Contains("Pill.ContextMenu?.IsOpen == true", canOpen);
        Assert.Contains("IsCursorOnExposedPill(pill)", canOpen);
        Assert.Contains("WindowState != WindowState.Minimized", canOpen);
        Assert.Contains("IsOverviewOpen", canOpen);
        Assert.Contains("_views.SwitcherOpen", canOpen);
        Assert.DoesNotContain("OwnsForeground", canOpen);
        Assert.DoesNotContain("pill == null", canOpen);
        Assert.Contains("_peekWatch.Tick += PeekWatch_Tick;", initStrip);
        var onFg = Body(initStrip, "void OnForegroundChanged(IntPtr fg)");
        Assert.Contains("if (_peekPopup?.IsOpen == true || _peekPendingView != null)", onFg);
        Assert.Contains("HideViewStripPeek();", onFg);
        Assert.DoesNotContain("IsCursorOnExposed", onFg);
        Assert.Contains("_views.Open(v, \"view strip\")", strip);
        Assert.Contains("_views.CloseViewNow(v)", strip);
        Assert.Contains("_views.PickTab(v, tab, \"view strip\")", strip);
        Assert.Contains("MoveToView(ws, moving, to)", strip);
        Assert.Contains("_views.ForegroundChanged += OnForegroundChanged;", strip);
        Assert.Contains("_views.ForegroundChanged -= OnForegroundChanged;", strip);
        Assert.Contains("if (_closed) return;", Body(strip, "void RefreshViewStrip()"));
        Assert.Contains("if (_closed) return;", Body(strip, "void SyncStripWatchers()"));
        Assert.Contains("_views.OrderedViewTabs(v)", Body(strip, "void PopulatePeekCard("));
        Assert.Contains("CanOpenViewStripPeek(pill)", Body(strip, "void OnStripPillEnter("));
        var peekOpen = Body(strip, "void PeekOpen_Tick(");
        Assert.Contains("CanOpenViewStripPeek(pill)", peekOpen);
        Assert.Contains("Focusable = false", peekOpen);
        Assert.Contains("_peekWatch.Start();", peekOpen);
        var peekWatch = Body(strip, "void PeekWatch_Tick(");
        Assert.Contains("ViewStripRules.ShouldKeepPeekOpen(", peekWatch);
        Assert.Contains("ViewStripRules.DecidePeekWatch(", peekWatch);
        Assert.Contains("Contains(_peekPendingPill, p.X, p.Y)", peekWatch);
        Assert.Contains("IsCursorOnExposedPeekOrAnchor(p)", peekWatch);
        Assert.Contains("_peekClose.Start();", peekWatch);
        Assert.Contains("IsCursorOnExposedPeekOrAnchor()", Body(strip, "void PeekClose_Tick("));
        var pointOnWin = Body(strip, "static bool IsPointOnWindow(");
        Assert.Contains("Native.WindowFromPoint(p)", pointOnWin);
        Assert.Contains("Native.GetPid(hit) == (uint)Environment.ProcessId", pointOnWin);
        Assert.True(pointOnWin.IndexOf("Native.GetPid(hit) == (uint)Environment.ProcessId", StringComparison.Ordinal)
            < pointOnWin.IndexOf("Native.Root(hit) == targetHwnd", StringComparison.Ordinal));
        var overExposed = Body(strip, "static bool IsCursorOverExposed(");
        Assert.True(overExposed.IndexOf("Contains(el, p.X, p.Y)", StringComparison.Ordinal) < overExposed.IndexOf("IsPointOnWindow(p, expectedRoot)", StringComparison.Ordinal));
        var hidePeek = Body(strip, "void HideViewStripPeek(");
        Assert.Contains("_peekWatch.Stop();", hidePeek);
        Assert.Contains("_peekPopup.PlacementTarget = null;", hidePeek);
        Assert.Contains("_peekCard.Child = null;", hidePeek);
        Assert.Contains("ReferenceEquals(_openStripMenu, menu)", strip);
        Assert.Contains("_rebuildingStrip = true;", Body(strip, "void RefreshViewStrip()"));
        Assert.Contains("b.Freeze();", Body(strip, "static Brush? TryBrush("));
        Assert.Contains("MenuHoverFg", Body(strip, "static ControlTemplate MakeHoverTemplate("));
        Assert.Contains("Theme.Changed += ScheduleViewStripRefresh;", initStrip);
        Assert.Contains("Theme.Changed -= ScheduleViewStripRefresh;", initStrip);

        // Calm active pill (Content + Stroke, HC keeps Accent 2px), ghost inactive pills, Accent 2px drop target.
        var applyVisual = Body(strip, "static void ApplyPillVisual(");
        Assert.Contains("chrome.SetResourceReference(Border.BackgroundProperty, \"Content\");", applyVisual);
        Assert.Contains("SystemParameters.HighContrast ? \"Accent\" : \"Stroke\"", applyVisual);
        Assert.Contains("chrome.Background = Brushes.Transparent;", applyVisual);
        Assert.Contains("chrome.BorderBrush = Brushes.Transparent;", applyVisual);
        Assert.Contains("chrome.SetResourceReference(Border.BackgroundProperty, \"SubtleDeep\");", applyVisual);
        Assert.Contains("chrome.SetResourceReference(Border.BorderBrushProperty, \"Accent\");", applyVisual);
        Assert.Contains("chrome.BorderThickness = new Thickness(2);", applyVisual);
        Assert.Contains("Pill.Tag = label.Length > 0 ? \"Badged\" : null;", Body(strip, "void SyncPillMenuButton("));
        var vw = Read("ViewWindow.xaml.cs");
        var ctor = Body(vw, "public ViewWindow(");
        Assert.Contains("ViewPillsArea.PreviewMouseWheel += (_, e) =>", ctor);
        Assert.Contains("ViewPillsArea.MouseLeave += (_, _) => { if (!_rebuildingStrip) wheel.Leave(); };", ctor);
        Assert.DoesNotContain("Pill.MouseLeave", ctor);
        Assert.DoesNotContain("ViewStripPanel.MouseLeave", ctor);
        Assert.Contains("HideViewStripPeek();", Body(vw, "public void SwitchTo("));
        Assert.Contains("HideViewStripPeek();", Body(vw, "public void Unbind("));
    }
}
