using System.Text.Json.Nodes;
using FocusApp;
using Xunit;
using static FocusApp.OverlayPlace;

namespace Focus.Tests;

public class OverlayPlaceTests
{
    // A 1920×1040 work area on a monitor to the right of the primary one.
    static readonly Box Work = new(1920, 0, 3840, 1040);

    [Fact]
    public void ClampKeepsTheWholePillOnScreen()
    {
        Assert.Equal((1920, 0), Clamp(1000, -50, 200, 44, Work));       // off the left and top
        Assert.Equal((3640, 996), Clamp(5000, 2000, 200, 44, Work));    // off the right and bottom
        Assert.Equal((2500, 300), Clamp(2500, 300, 200, 44, Work));     // already on screen: unchanged
        Assert.Equal((1920, 0), Clamp(2500, 300, 4000, 2000, Work));    // bigger than the screen: top-left
    }

    [Fact]
    public void SavedSpotIsFromTheWorkAreaAndClampedOnTheWayBack()
    {
        var spot = SpotOf(2020, 500, Work);
        Assert.Equal(new OverlaySpot(100, 500), spot);
        Assert.Equal((2020, 500), At(spot, 200, 44, Work, 8));
        // The same spot on a smaller screen stays on it.
        var small = new Box(0, 0, 1280, 400);
        Assert.Equal((100, 356), At(spot, 200, 44, small, 8));
    }

    [Fact]
    public void SpotSavedFlushWithASmallerPillStaysOnScreenWhenThePillGrows()
    {
        // Saved flush with the bottom-right corner by the old pill (200×44), then the pill grew (236×50).
        var spot = SpotOf(3840 - 200, 1040 - 44, Work);
        Assert.Equal((3840 - 236, 1040 - 50), At(spot, 236, 50, Work, 8));
    }

    [Fact]
    public void NoSpotStartsBottomRightOfTheWorkArea()
    {
        // Taskbar at the bottom: the work area stops above it, so the pill sits just above the taskbar.
        Assert.Equal((3840 - 8 - 200, 1040 - 8 - 44), At(null, 200, 44, Work, 8));
        // Taskbar on the right or at the top: still the work area's bottom-right corner.
        var right = new Box(0, 0, 1872, 1080);
        Assert.Equal((1872 - 8 - 200, 1080 - 8 - 44), At(null, 200, 44, right, 8));
        var top = new Box(0, 48, 1920, 1080);
        Assert.Equal((1920 - 8 - 200, 1080 - 8 - 44), At(null, 200, 44, top, 8));
    }

    [Fact]
    public void MonitorKeyChangesWithBoundsSoAResizedScreenStartsFresh()
    {
        var a = MonitorKey(@"\.\DISPLAY1", new Box(0, 0, 1920, 1080));
        Assert.Equal(a, MonitorKey(@"\.\DISPLAY1", new Box(0, 0, 1920, 1080)));
        Assert.NotEqual(a, MonitorKey(@"\.\DISPLAY1", new Box(0, 0, 2560, 1440)));
        Assert.NotEqual(a, MonitorKey(@"\.\DISPLAY2", new Box(0, 0, 1920, 1080)));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(4, -4, false)]   // within the 4 px drag rectangle: a click
    [InlineData(5, 0, true)]
    [InlineData(0, -5, true)]
    public void DragOnlyPastWindowsDragDistance(int dx, int dy, bool drag) =>
        Assert.Equal(drag, IsDrag(dx, dy, 4, 4));

    [Fact]
    public void ListOpensTowardTheSideWithMoreRoom()
    {
        // Upper half: down. Lower half: up, even with room below (the old rule opened it down here).
        var top = new Box(2000, 10, 2200, 54);
        Assert.False(OpensUp(top, Work));
        Assert.Equal((2000, 58), ListAt(top, 300, 400, Work, 4));
        var lower = new Box(2000, 560, 2200, 604);   // middle 582, below the work area's 520; 432 px below it
        Assert.True(OpensUp(lower, Work));
        Assert.Equal((2000, 156), ListAt(lower, 300, 400, Work, 4));
        var bottom = new Box(2000, 980, 2200, 1024);
        Assert.Equal((2000, 576), ListAt(bottom, 300, 400, Work, 4));
        // Exactly in the middle: down.
        Assert.False(OpensUp(new Box(2000, 498, 2200, 542), Work));
        // Near the right edge it moves left to stay on screen.
        var right = new Box(3700, 10, 3840, 54);
        Assert.Equal((3540, 58), ListAt(right, 300, 400, Work, 4));
    }

    [Fact]
    public void SearchIsAsWideAsThePillsCard()
    {
        // A 500-DIP card at 150% is 750 px; with 16 DIPs of shadow room the switcher is 516 DIPs.
        Assert.Equal(516, SearchWidth(750, 144, 16, 420));
        // Mixed DPI: the same card at 100% on another monitor.
        Assert.Equal(516, SearchWidth(500, 96, 16, 420));
        // Never narrower than the minimum.
        Assert.Equal(420, SearchWidth(300, 96, 16, 420));
    }

    [Fact]
    public void SearchListFitsTheRoomOnTheSideItOpens()
    {
        // Plenty of room: the usual 464.
        Assert.Equal(464, SearchListHeight(1500, 96, 84, 464));
        // 600 px at 150% is 400 DIPs; less the 84 round the list: 316.
        Assert.Equal(316, SearchListHeight(600, 144, 84, 464));
        // A tiny work area: shorter than one row rather than reaching over the pill; the box alone at the least.
        Assert.Equal(30, SearchListHeight(114, 96, 84, 464));
        Assert.Equal(0, SearchListHeight(50, 96, 84, 464));
        // The side with more room is the one it opens to: a pill near the bottom of a short work area opens up.
        var shortWork = new Box(0, 0, 800, 300);
        var pill = new Box(100, 200, 610, 250);
        Assert.True(OpensUp(pill, shortWork));
        Assert.Equal(196, ListRoom(pill, shortWork, 4));
        var h = 84 + (int)SearchListHeight(ListRoom(pill, shortWork, 4), 96, 84, 464);
        Assert.Equal((92, 200 - 4 - h), ListAt(pill, 536, h, shortWork, 4, 6, 14)); // its bottom edge stays above the pill
    }

    [Fact]
    public void SearchOpeningUpGrowsUpFromThePill()
    {
        // A pill in the lower half: each new height keeps the switcher's bottom edge gap above the pill. Its card
        // (8 px in) lines up with the pill's (6 px in): its window starts 2 px left of the pill's.
        var pill = new Box(2000, 900, 2510, 950);
        Assert.True(OpensUp(pill, Work));
        Assert.Equal((1998, 896 - 150), ListAt(pill, 536, 150, Work, 4, 6, 8));
        Assert.Equal((1998, 896 - 500), ListAt(pill, 536, 500, Work, 4, 6, 8));
        // Taller than the room above: clamped to the work area's top.
        Assert.Equal((1998, 0), ListAt(pill, 536, 1000, Work, 4, 6, 8));
        // At 175% (a 14 px inset) it opens down, its card still at the pill card's 2006.
        Assert.Equal(1992, ListAt(new Box(2000, 10, 2510, 60), 536, 300, Work, 4, 6, 14).X);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)] // hidden
    [InlineData(true, true, false, false)]   // minimised
    [InlineData(true, false, true, false)]   // the pill or one of its lists
    public void KeyboardGoesBackOnlyToAWindowThatCanTakeIt(bool visible, bool minimised, bool ownNoActivate, bool back) =>
        Assert.Equal(back, CanGiveBackTo(visible, minimised, ownNoActivate));

    [Fact]
    public void WiderPillStaysOnScreenAtItsSavedSpots()
    {
        // Saved for the old, narrower pill near the right edge: the wider one moves left to fit.
        var spot = SpotOf(3840 - 8 - 420, 900, Work);
        Assert.Equal((3840 - 520, 900), At(spot, 520, 50, Work, 8));
        // The default spot is measured from the right edge with the pill's real width.
        Assert.Equal((3840 - 8 - 520, 1040 - 8 - 50), Default(520, 50, Work, 8));
        // A work area narrower than the pill (a portrait or high-DPI monitor): pinned to its left edge.
        var narrow = new Box(0, 0, 480, 800);
        Assert.Equal((0, 750), At(new OverlaySpot(300, 900), 520, 50, narrow, 8));
    }

    [Fact]
    public void ListRoomIsTheSpaceOnTheSideItOpens()
    {
        // Upper half: from 4 px under the pill to the work area's bottom (1040 here).
        var top = new Box(2000, 10, 2200, 54);
        Assert.Equal(Work.Bottom - 58, ListRoom(top, Work, 4));
        // Lower half: from the work area's top to 4 px over the pill.
        var bottom = new Box(2000, 980, 2200, 1024);
        Assert.Equal(976 - Work.Top, ListRoom(bottom, Work, 4));
        // A list of exactly that height lands next to the pill without being clamped over it.
        Assert.Equal((2000, Work.Top), ListAt(bottom, 300, ListRoom(bottom, Work, 4), Work, 4));
        // A pill taller than its tiny work area: no room, not negative.
        Assert.Equal(0, ListRoom(new Box(0, 0, 100, 44), new Box(0, 0, 100, 40), 4));
    }

    [Fact]
    public void TooTallForEitherSideStaysOnThePreferredSideClamped()
    {
        // 900 px of list: fits neither way. Lower half: up, pinned to the work area's top.
        var lower = new Box(2000, 700, 2200, 744);
        Assert.Equal((2000, 0), ListAt(lower, 300, 900, Work, 4));
        // Upper half: down, pinned so its bottom is the work area's.
        var upper = new Box(2000, 200, 2200, 244);
        Assert.Equal((2000, 140), ListAt(upper, 300, 900, Work, 4));
    }

    [Fact]
    public void WhenThePreferredSideDoesNotFitTheOtherDoesNotEither()
    {
        // So OpensUp needs no height, and the chevron (drawn before any list) always matches the list.
        for (var top = 0; top <= 996; top += 4)
            for (var h = 0; h <= 1100; h += 25)
            {
                var pill = new Box(2000, top, 2200, top + 44);
                var fitsUp = pill.Top - 4 - h >= Work.Top;
                var fitsDown = pill.Bottom + 4 + h <= Work.Bottom;
                if (OpensUp(pill, Work) ? !fitsUp : !fitsDown) Assert.False(OpensUp(pill, Work) ? fitsDown : fitsUp);
            }
    }

    [Theory]
    // The insets in pixels, as ViewOverlay measures them on screen: the pill's Margin 6 and the list's 8 DIPs.
    [InlineData(6, 8)]     // 100 %
    [InlineData(8, 10)]    // 125 %: 7.5 rounds to 8 (layout rounding)
    [InlineData(9, 12)]    // 150 %
    [InlineData(12, 16)]   // 200 %
    public void ListCardLinesUpWithThePillCardAtAnyScale(int pillInset, int listInset)
    {
        var pill = new Box(2400, 100, 2600, 150);
        var (x, _) = ListAt(pill, 300, 400, Work, 4, pillInset, listInset);
        Assert.Equal(pill.Left + pillInset, x + listInset);
        // At the work area's left edge too: the pill's card is pillInset in, and so is the list's.
        var edge = new Box(Work.Left, 100, Work.Left + 200, 150);
        (x, _) = ListAt(edge, 300, 400, Work, 4, pillInset, listInset);
        Assert.Equal(Work.Left + pillInset, x + listInset);
        // At the right edge it still shifts left, its card no closer to the edge than the pill's can be.
        var right = new Box(Work.Right - 200, 100, Work.Right, 150);
        (x, _) = ListAt(right, 300, 400, Work, 4, pillInset, listInset);
        Assert.Equal(Work.Right - pillInset, x + 300 - listInset);
    }

    [Fact]
    public void RowsFollowTheAltBacktickOrder()
    {
        string a = "A", b = "B", c = "C", gone = "Gone";
        var views = new[] { a, b, c };
        // Most recent first, then the rest in the pill menu's order; a deleted view and duplicates left out.
        Assert.Equal(new[] { c, a, b }, ViewCycle.Order(new[] { c, gone, a, c }, views));
        Assert.Equal(views, ViewCycle.Order(Array.Empty<string>(), views));
    }

    [Fact]
    public void ParseSpotsSkipsEntriesItCantRead()
    {
        var json = JsonNode.Parse("""
            { "A": { "X": 10, "Y": -4 }, "B": { "X": "ten", "Y": 1 }, "C": 5, "D": { "X": 1 } }
            """) as JsonObject;
        var spots = ParseSpots(json);
        Assert.Equal(new OverlaySpot(10, -4), Assert.Single(spots).Value);
        Assert.True(spots.ContainsKey("a")); // monitor keys ignore case
        Assert.Empty(ParseSpots(null));
    }

    [Fact]
    public void LateMergeKeepsThisRunsSpots()
    {
        var run = new Dictionary<string, OverlaySpot>(StringComparer.OrdinalIgnoreCase) { ["A"] = new(1, 1) };
        var file = new Dictionary<string, OverlaySpot> { ["a"] = new(9, 9), ["B"] = new(2, 3) };
        Assert.Equal(1, MergeSpots(run, file));
        Assert.Equal(new OverlaySpot(1, 1), run["A"]);
        Assert.Equal(new OverlaySpot(2, 3), run["B"]);
    }

    [Theory]
    [InlineData("Shell_TrayWnd", "explorer", true)]
    [InlineData("Shell_SecondaryTrayWnd", "Explorer", true)]
    [InlineData("NotifyIconOverflowWindow", "explorer", true)]
    [InlineData("TopLevelWindowForOverflowXamlIsland", "explorer", true)]
    [InlineData("TaskListThumbnailWnd", "explorer", true)]
    [InlineData("DV2ControlHost", "explorer", true)]
    [InlineData("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost", true)]
    [InlineData("Windows.UI.Core.CoreWindow", "SearchHost", true)]
    [InlineData("Windows.UI.Core.CoreWindow", "ShellExperienceHost", true)]
    [InlineData("Windows.UI.Core.CoreWindow", "SomeStoreApp", false)]  // an app's own CoreWindow
    [InlineData("Shell_TrayWnd", "notexplorer", false)]                 // a look-alike class
    [InlineData("CabinetWClass", "explorer", false)]                    // a File Explorer window
    [InlineData("Chrome_WidgetWin_1", "brave", false)]
    public void TaskbarUiIsTheShellsOwnWindows(string cls, string process, bool taskbar) =>
        Assert.Equal(taskbar, IsTaskbarUi(cls, () => process));

    [Fact]
    public void TaskbarRuleOnlyAsksTheProcessForAListedClass()
    {
        var asked = false;
        Assert.False(IsTaskbarUi("Notepad", () => { asked = true; return "notepad"; }));
        Assert.False(asked);
    }

    [Fact]
    public void StartPlacesOnceItHasBothHandleAndSize_LoadedFirstAsWpfDoesHere()
    {
        // The order seen in build 27p: Loaded, then SourceInitialized. Placing must wait for the handle.
        var s = new OverlayStart();
        Assert.False(s.Loaded());
        Assert.True(s.HandleReady());
        Assert.False(s.Loaded());
        Assert.False(s.HandleReady());
    }

    [Fact]
    public void StartPlacesOnceItHasBothHandleAndSize_HandleFirst()
    {
        var s = new OverlayStart();
        Assert.False(s.HandleReady());
        Assert.True(s.Loaded());
        Assert.False(s.Loaded());
    }

    [Theory]
    [InlineData(false, false, false, false)] // nothing in front
    [InlineData(true, false, false, false)]  // full screen, setting off (the default): stays shown
    [InlineData(true, true, false, true)]    // full screen, setting on: hides
    [InlineData(false, true, false, false)]  // setting on, nothing full screen
    [InlineData(false, false, true, true)]   // taskbar in front: hides either way
    [InlineData(true, false, true, true)]
    public void HidesForTheTaskbarAlwaysAndFullScreenOnlyWhenAsked(bool full, bool hideInFull, bool taskbar, bool hides) =>
        Assert.Equal(hides, Hides(full, hideInFull, taskbar));

    [Theory]
    [InlineData("Shell_TrayWnd", true)]                         // a taskbar button click: the app comes next
    [InlineData("Shell_SecondaryTrayWnd", true)]
    [InlineData("TaskListThumbnailWnd", true)]                  // a thumbnail click
    [InlineData("Windows.UI.Core.CoreWindow", false)]           // Start, search: hide at once
    [InlineData("NotifyIconOverflowWindow", false)]
    [InlineData("TopLevelWindowForOverflowXamlIsland", false)]
    [InlineData("DV2ControlHost", false)]
    public void OnlyTheTaskbarItselfWaitsBeforeHiding(string cls, bool waits) =>
        Assert.Equal(waits, WaitsBeforeHiding(cls));
}
