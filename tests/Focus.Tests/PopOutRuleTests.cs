using System.Text.Json;
using System.Text.Json.Serialization;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Decision 19: which tabs pop out, where the window goes, and the saved place.
public class PopOutRuleTests
{
    [Theory]
    [InlineData(false)] // a regular app window
    [InlineData(true)]  // an Outlook email window (floating popup by default)
    public void AnAppOrEmailWindowCanPopOut(bool email) =>
        Assert.Null(PopOutRule.Refusal(appWindow: true, email, released: false, admin: false));

    [Theory]
    [InlineData(false, false, false)] // a web tab or a closed tab
    [InlineData(false, true, false)]  // a closed email tab
    [InlineData(true, false, true)]   // already given back
    [InlineData(true, true, true)]    // email already given back
    public void OnlyHeldAppWindowsPopOut(bool appWindow, bool email, bool released) =>
        Assert.Equal("Only app windows can pop out", PopOutRule.Refusal(appWindow, email, released, admin: false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAdminWindowCantPopOutYet(bool email) =>
        Assert.Equal("Admin windows can't pop out yet", PopOutRule.Refusal(appWindow: true, email, released: false, admin: true));

    [Theory]
    [InlineData(true, false, true)]   // ordinary Outlook email floats by default
    [InlineData(true, true, false)]   // elevated/admin email cannot pop out yet
    [InlineData(false, false, false)] // ordinary non-email app window docks in content area
    [InlineData(false, true, false)]  // elevated non-email app window
    public void ShouldFloatByDefault_CoversEmailAndAdmin(bool isEmail, bool admin, bool expected) =>
        Assert.Equal(expected, PopOutRule.ShouldFloatByDefault(isEmail, admin));

    [Theory]
    [InlineData(true, false, false, true)]   // popped out, not shown yet, not user-hidden -> show
    [InlineData(true, false, true, false)]   // popped out, user-hidden -> stay hidden
    [InlineData(true, true, false, false)]   // popped out, already shown -> no-op
    [InlineData(true, true, true, false)]    // popped out, hidden -> stay hidden
    [InlineData(false, false, false, false)] // docked tab -> not a popped-out show
    [InlineData(false, false, true, false)]  // docked tab
    public void ShouldShowPopped_CoversAllStates(bool poppedOut, bool popShown, bool popHidden, bool expected) =>
        Assert.Equal(expected, PopOutRule.ShouldShowPopped(poppedOut, popShown, popHidden));

    static readonly (int, int, int, int) Primary = (0, 0, 1920, 1040); // a work area above a 40 px taskbar
    static readonly (int, int, int, int) NoBorders = (0, 0, 0, 0);
    static readonly (int, int, int, int) Win11 = (7, 0, 7, 7); // invisible resize borders at 100%

    [Fact]
    public void ARememberedPlaceInsideItsMonitorIsUsedAsItIs() =>
        Assert.Equal((2000, 100, 800, 600), PopOutRule.Place((2000, 100, 800, 600), (1920, 0, 1920, 1040), (0, 0, 1600, 900), NoBorders));

    [Fact]
    public void NoRememberedPlaceGoesJustOffTheContentArea() =>
        Assert.Equal((148, 148, 1200, 675), PopOutRule.Place(null, null, (100, 100, 1600, 900), NoBorders));

    [Fact]
    public void ATooSmallRememberedPlaceIsIgnored() =>
        Assert.Equal((48, 48, 750, 450), PopOutRule.Place((10, 10, 20, 20), Primary, (0, 0, 1000, 600), NoBorders));

    [Fact]
    public void ATinyContentAreaStillGivesAUsableWindow() =>
        Assert.True(PopOutRule.Usable(PopOutRule.Place(null, null, (0, 0, 100, 50), NoBorders)));

    [Fact]
    public void APlaceOnAMonitorThatIsGoneComesOntoTheNearestOne() =>
        // Was on a second monitor to the right; only the primary is left (the nearest monitor's work area).
        Assert.Equal((1120, 100, 800, 600), PopOutRule.Place((2400, 100, 800, 600), Primary, (0, 0, 1600, 900), NoBorders));

    [Fact]
    public void APlaceBarelyTouchingTheMonitorIsPulledInWithItsTitleBar() =>
        // Overlapping the primary by 20 px at the top-left, title bar above the screen: fully back in.
        Assert.Equal((0, 0, 800, 600), PopOutRule.Place((-780, -580, 800, 600), Primary, (0, 0, 1600, 900), NoBorders));

    [Fact]
    public void ATooBigPlaceShrinksToTheWorkArea() =>
        Assert.Equal((0, 0, 1920, 1040), PopOutRule.Place((-50, -50, 3000, 2000), Primary, (0, 0, 1600, 900), NoBorders));

    [Fact]
    public void ASnappedWindowsInvisibleBordersMayReachPastTheEdge() =>
        // Snapped to the left half: its visible frame is on the edges, the invisible borders just past them.
        Assert.Equal((-7, 0, 974, 1047), PopOutRule.Clamp((-7, 0, 974, 1047), Primary, Win11));

    [Fact]
    public void TheClampKeepsTheTopEdgeOnScreen() =>
        Assert.Equal(0, PopOutRule.Clamp((300, -400, 800, 600), Primary, Win11).Y);

    static readonly (int, int, int, int)[] TwoMonitors = [(0, 0, 1920, 1040), (1920, 0, 2560, 1400)];

    [Fact]
    public void AWindowStretchedAcrossTwoMonitorsIsKept() =>
        Assert.Equal((1000, 100, 2000, 800), PopOutRule.Place((1000, 100, 2000, 800), Primary, (0, 0, 1600, 900), NoBorders, TwoMonitors));

    [Fact]
    public void AWindowPartlyOffEveryMonitorIsStillClamped() =>
        // Below the primary's work area (into its taskbar) where the second monitor is taller: not covered.
        Assert.Equal((100, 440, 800, 600), PopOutRule.Place((100, 900, 800, 600), Primary, (0, 0, 1600, 900), NoBorders, TwoMonitors));

    [Fact]
    public void TheInvisibleBordersDontCountForCoverage() =>
        Assert.Equal((-7, 0, 974, 1047), PopOutRule.Place((-7, 0, 974, 1047), Primary, (0, 0, 1600, 900), Win11, TwoMonitors));

    [Theory]
    [InlineData(0, 0, 1920, 1040, true)]
    [InlineData(1900, 0, 100, 500, true)]    // across the seam
    [InlineData(1900, 1030, 100, 50, false)] // the primary's part pokes into its taskbar
    [InlineData(-10, 0, 100, 100, false)]
    public void CoveredByTheUnionOfAreas(int x, int y, int w, int h, bool covered) =>
        Assert.Equal(covered, PopOutRule.Covered((x, y, w, h), TwoMonitors));

    [Fact]
    public void NotPoppedOutSavesNothing() => Assert.Null(PopOutRule.ToSaved(false, (1, 2, 300, 400)));

    [Fact]
    public void ThePlaceRoundTrips()
    {
        var saved = PopOutRule.ToSaved(true, (-1900, 40, 900, 700));
        Assert.Equal((true, ((int, int, int, int)?)(-1900, 40, 900, 700)), PopOutRule.FromSaved(saved));
    }

    [Fact]
    public void PoppedOutWithoutAPlaceRoundTrips() =>
        Assert.Equal((true, ((int, int, int, int)?)null), PopOutRule.FromSaved(PopOutRule.ToSaved(true, null)));

    [Theory]
    [InlineData(new[] { 1, 2, 3 })]
    [InlineData(new[] { 0, 0, 0, 0 })]
    [InlineData(new[] { 0, 0, 100000, 500 })]
    public void AMalformedPlaceStillPopsOutAtTheDefault(int[] saved) =>
        Assert.Equal((true, ((int, int, int, int)?)null), PopOutRule.FromSaved(saved));

    [Fact]
    public void AnOlderFileWithoutTheEntryIsNotPoppedOut() =>
        Assert.Equal((false, ((int, int, int, int)?)null), PopOutRule.FromSaved(null));

    // ── The saved entry, as SavedTab reads it (PopOutRule.SavedJson) ──

    sealed record Saved([property: JsonConverter(typeof(PopOutRule.SavedJson))] int[]? Pop = null);

    static (bool, (int, int, int, int)?) Read(string json) => PopOutRule.FromSaved(JsonSerializer.Deserialize<Saved>(json)!.Pop);

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Pop\":null}")]
    [InlineData("{\"Pop\":\"x\"}")]
    [InlineData("{\"Pop\":{\"X\":1}}")]
    [InlineData("{\"Pop\":[1.5,2,300,400]}")]
    public void AMissingOrBadEntryIsNotPoppedOut(string json) =>
        Assert.Equal((false, ((int, int, int, int)?)null), Read(json));

    [Fact]
    public void AnEmptyListPopsOutAtTheDefaultPlace() =>
        Assert.Equal((true, ((int, int, int, int)?)null), Read("{\"Pop\":[]}"));

    [Fact]
    public void FourNumbersAreThePlace() =>
        Assert.Equal((true, ((int, int, int, int)?)(-1900, 40, 900, 700)), Read("{\"Pop\":[-1900,40,900,700]}"));

    [Fact]
    public void TheEntryIsWrittenAsAList() =>
        Assert.Equal("{\"Pop\":[1,2,300,400]}", JsonSerializer.Serialize(new Saved(PopOutRule.ToSaved(true, (1, 2, 300, 400)))));
}
