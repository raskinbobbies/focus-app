using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

public class ViewStripTests
{
    [Theory]
    [InlineData(true, 0, false), InlineData(true, 1, false), InlineData(true, 2, true), InlineData(true, 5, true)]
    [InlineData(false, 0, false), InlineData(false, 1, false), InlineData(false, 2, false), InlineData(false, 8, false)]
    public void ShouldShow_RequiresSettingOnAndAtLeastTwoViews(bool settingOn, int viewCount, bool expected) =>
        Assert.Equal(expected, ViewStripRules.ShouldShow(settingOn, viewCount));

    [Fact]
    public void SliceIcons_Peek_MiddleClick_DropTarget_And_Help_Rules()
    {
        Assert.Equal((4, 250, 220), (ViewStripRules.MaxPreviewIcons, ViewStripRules.HoverOpenMs, ViewStripRules.HoverCloseMs));
        Assert.Equal((0, ""), (ViewStripRules.SliceIcons(Array.Empty<string>()).Overflow, ViewStripRules.OverflowText(0)));
        Assert.Equal((3, 0), (ViewStripRules.SliceIcons(["a", "b", "c"]).Items.Count, ViewStripRules.SliceIcons(["a", "b", "c"]).Overflow));
        Assert.Equal((4, 0), (ViewStripRules.SliceIcons(["a", "b", "c", "d"]).Items.Count, ViewStripRules.SliceIcons(["a", "b", "c", "d"]).Overflow));
        var seven = ViewStripRules.SliceIcons(["a", "b", "c", "d", "e", "f", "g"]);
        Assert.Equal(["a", "b", "c", "d"], seven.Items);
        Assert.Equal((3, "+3"), (seven.Overflow, ViewStripRules.OverflowText(seven.Overflow)));
        Assert.Equal((0, 2), (ViewStripRules.SliceIcons(["a", "b"], max: 0).Items.Count, ViewStripRules.SliceIcons(["a", "b"], max: 0).Overflow));

        Assert.True(ViewStripRules.ShouldOpenPeek(true, false, false));
        Assert.False(ViewStripRules.ShouldOpenPeek(false, false, false));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, true, false));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, true));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, false, ownsForeground: false));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, false, overviewOpen: true));
        Assert.False(ViewStripRules.ShouldOpenPeek(true, false, false, switcherOpen: true));
        Assert.True(ViewStripRules.ShouldOpenPeek(true, false, false, ownsForeground: true, overviewOpen: false, switcherOpen: false));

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
    public void Settings_ShowViewStrip_DefaultsTrue_Parses_RoundTrips_AndRaisesEvent()
    {
        Assert.True(new Settings().ShowViewStrip);
        Assert.True(Settings.Parse("{}").ShowViewStrip);
        Assert.False(Settings.Parse("""{"ShowViewStrip": false}""").ShowViewStrip);
        Assert.True(Settings.Parse("""{"ShowViewStrip": "not-a-bool"}""").ShowViewStrip);
        Assert.False(Settings.Parse(JsonSerializer.Serialize(new Settings { ShowViewStrip = false })).ShowViewStrip);

        var fired = 0;
        void Handler() => fired++;
        Settings.ViewStripChanged += Handler;
        try
        {
            _ = Settings.Parse("""{"ShowViewStrip": false}""");
            Assert.Equal(0, fired);
            var live = new Settings { ShowViewStrip = true };
            Assert.Equal(0, fired);
            live.ShowViewStrip = false;
            live.ShowViewStrip = false;
            Assert.Equal(1, fired);

            var fromFile = Settings.Parse("""{"ShowViewStrip": true}""");
            typeof(Settings).GetMethod("MergeFrom", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(live, [fromFile]);
            Assert.False(live.ShowViewStrip);
        }
        finally { Settings.ViewStripChanged -= Handler; }
    }

    [Fact]
    public void ViewWindow_Layout_Caption_Drag_And_ViewStrip_WiringAreIntact()
    {
        var doc = XDocument.Parse(Read("ViewWindow.xaml"));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var stripRow = doc.Descendants(p + "Border").Single(e => (string?)e.Attribute(x + "Name") == "ViewStripRow");
        Assert.Equal(("0", "Collapsed"), ((string?)stripRow.Attribute("Grid.Row"), (string?)stripRow.Attribute("Visibility")));
        Assert.Equal("1", (string?)doc.Descendants(p + "DockPanel").Single(e => (string?)e.Attribute(x + "Name") == "TopRow").Attribute("Grid.Row"));
        Assert.Equal("3", (string?)doc.Descendants(p + "Border").Single(e => (string?)e.Attribute(x + "Name") == "BottomRow").Attribute("Grid.Row"));

        var caption = Read("ViewWindow.Caption.cs");
        Assert.Contains("Contains(ViewStripRow, x, y)", Body(caption, "bool IsCaption("));
        Assert.Contains("WM_NCRBUTTONUP", Body(caption, "bool CaptionMessage("));

        var drag = Read("ViewWindow.TabDrag.cs");
        Assert.Contains("ViewStripDropAt(tabs, at)", Body(drag, "bool ITabDragHost.DragOver("));
        Assert.Contains("DropOnViewStrip(tabs)", Body(drag, "void ITabDragHost.Drop("));
        Assert.Contains("HideViewStripDropHighlight();", Body(drag, "void ITabDragHost.DragZones("));

        var strip = Read("ViewWindow.ViewStrip.cs");
        Assert.DoesNotContain("WindowIcon(", strip);
        Assert.Contains("AllowsTransparency = true", strip);
        Assert.Contains("StaysOpen = true", strip);
        Assert.Contains("_views.Open(v", strip);
        Assert.Contains("_views.CloseViewNow(v)", strip);
        Assert.Contains("_views.PickTab(v, tab, \"view strip\")", strip);
        Assert.Contains("MoveToView(ws, moving, to)", strip);
        Assert.Contains("_views.ForegroundChanged += OnForegroundChanged;", strip);
        Assert.Contains("_views.ForegroundChanged -= OnForegroundChanged;", strip);
        Assert.Contains("if (_closed) return;", Body(strip, "void RefreshViewStrip()"));
        Assert.Contains("if (_closed) return;", Body(strip, "void SyncStripWatchers()"));
        Assert.Contains("_views.OrderedViewTabs(v)", Body(strip, "(Button Pill, Border Chrome) BuildViewStripPill("));
        Assert.Contains("_views.OrderedViewTabs(v)", Body(strip, "void PopulatePeekCard("));
        Assert.Contains("CanOpenViewStripPeek()", Body(strip, "void OnStripPillEnter("));
        Assert.Contains("CanOpenViewStripPeek()", Body(strip, "void PeekOpen_Tick("));
        Assert.Contains("IsOverviewOpen || _views.SwitcherOpen", strip);
        Assert.Contains("_peekPopup.PlacementTarget = null;", Body(strip, "void HideViewStripPeek("));
        Assert.Contains("_peekCard.Child = null;", Body(strip, "void HideViewStripPeek("));
        Assert.Contains("ReferenceEquals(_openStripMenu, menu)", strip);
        Assert.Contains("_rebuildingStrip = true;", Body(strip, "void RefreshViewStrip()"));
        Assert.Contains("b.Freeze();", Body(strip, "static Brush? TryBrush("));
        Assert.Contains("MenuHoverFg", Body(strip, "static ControlTemplate MakeHoverTemplate("));
        Assert.Contains("HideViewStripPeek();", Body(Read("ViewWindow.xaml.cs"), "public void SwitchTo("));
        Assert.Contains("HideViewStripPeek();", Body(Read("ViewWindow.xaml.cs"), "public void Unbind("));
    }
}
