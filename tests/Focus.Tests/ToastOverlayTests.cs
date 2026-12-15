using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// The toast floats over the content area in a window of its own instead of taking a layout row (owner, 2026-12-04).
public class ToastOverlayTests
{
    static readonly Box Host = new(100, 200, 1380, 900); // 1280 × 700

    [Fact]
    public void BottomCentre_AGapAboveTheContentAreasBottom()
    {
        // 400 × 56 window whose card is 48 tall (8 px of room below it): the card sits 12 px above the bottom edge.
        var b = ToastPlace.At(Host, 400, 56, 12, 8);
        Assert.Equal(100 + (1280 - 400) / 2, b.Left);
        Assert.Equal(400, b.Width);
        Assert.Equal(900 - 12 + 8, b.Bottom);
        Assert.Equal(56, b.Height);
    }

    [Fact]
    public void CentredOnTheArea_NotTheScreen()
    {
        var b = ToastPlace.At(Host with { Left = 500, Right = 1000 }, 200, 50, 12, 8);
        Assert.Equal(650, b.Left);
        Assert.Equal(850, b.Right);
    }

    [Fact]
    public void NeverWiderOrTallerThanTheArea_AndNeverAboveItsTop()
    {
        var narrow = ToastPlace.At(new Box(0, 0, 300, 40), 900, 120, 12, 8);
        Assert.Equal(new Box(0, 0, 300, 40), narrow);
        var shortArea = ToastPlace.At(new Box(10, 100, 410, 130), 200, 56, 12, 8);
        Assert.Equal(100, shortArea.Top);
        Assert.Equal(30, shortArea.Height);
    }

    [Fact]
    public void EmptyArea_GivesAnEmptyBox()
    {
        var b = ToastPlace.At(new Box(5, 5, 5, 5), 100, 50, 12, 8);
        Assert.Equal(0, b.Width);
        Assert.Equal(0, b.Height);
    }

    [Theory]
    [InlineData(1280, 1248)]
    [InlineData(400, 368)]
    [InlineData(150, 160)] // very narrow: the minimum
    public void CardWidth_LeavesTheSidesClear(double host, double expected) =>
        Assert.Equal(expected, ToastPlace.MaxWidth(host));

    [Theory]
    [InlineData(true, true, false, true, true)]
    [InlineData(false, true, false, true, false)] // no message
    [InlineData(true, false, false, true, false)] // view window hidden
    [InlineData(true, true, true, true, false)]   // view minimised
    [InlineData(true, true, false, false, false)] // content area has no size
    public void Shows_OnlyWhileAMessageIsOverAShownView(bool message, bool visible, bool minimised, bool size, bool expected) =>
        Assert.Equal(expected, ToastPlace.Shows(message, visible, minimised, size));

    [Fact]
    public void TheLayoutHasNoToastRow_AndTheToastHasItsOwnWindow()
    {
        var xaml = Read("ViewWindow.xaml");
        Assert.DoesNotContain("local:Toast", xaml);
        Assert.DoesNotContain("Grid.Row=\"3\"", xaml);
        Assert.Equal(3, xaml.Split("<RowDefinition ").Length - 1);

        var code = Read("ViewWindow.ToastOverlay.cs");
        Assert.Contains("public readonly Toast ToastBar = new();", code);
        Assert.Contains("_toast = new OverlayWindow(ToastBar, \"Notification\")", code);
        var place = Squash(Body(code, "void PlaceToast()"));
        Assert.Contains("ToastPlace.Shows(", place);
        Assert.Contains("ToastPlace.At(", place);
        Assert.Contains("_toast.Place(_hwnd,", place);
        Assert.Contains("ZPlace", place);
        // It follows the view and the toast itself.
        var all = Squash(code);
        foreach (var follow in new[] { "ToastBar.Changed+=PlaceToast;", "Host.SizeChanged+=", "LocationChanged+=", "IsVisibleChanged+=", "StateChanged+=" })
            Assert.Contains(follow, all);
        // Created with the window.
        Assert.Contains("InitToast();", Read("ViewWindow.xaml.cs"));
    }

    [Theory]
    [InlineData(true, false, true)]   // F6 brought the keys in and the message went: back to the view
    [InlineData(true, true, false)]   // the message is still there (the view minimised or hid): Windows decides
    [InlineData(false, false, false)] // the keys were never in the toast
    [InlineData(false, true, false)]
    public void KeysGoBackToTheView_OnlyWhenTheyWereInAndTheMessageWent(bool hadKeys, bool messageShown, bool expected) =>
        Assert.Equal(expected, ToastPlace.KeysBackToView(hadKeys, messageShown));

    [Fact]
    public void TheKeysAreReadBeforeTheWindowHides_AndGoBackByTheRule()
    {
        var place = Squash(Body(Read("ViewWindow.ToastOverlay.cs"), "void PlaceToast()"));
        int read = place.IndexOf("varhadKeys=_toastByKeys;", StringComparison.Ordinal),
            hide = place.IndexOf("_toast.Hide();", StringComparison.Ordinal),
            rule = place.IndexOf("ToastPlace.KeysBackToView(hadKeys,", StringComparison.Ordinal);
        Assert.True(read >= 0 && read < hide && hide < rule, "the flag is read, then the window hides, then the rule decides");
        Assert.DoesNotContain("if(_toastByKeys", place); // hiding clears it (Deactivated), so it is never tested after Hide
    }

    [Fact]
    public void TheToastRaisesChanged_OnShowAndWhenAMessageGoes_AndAnnouncesOnceItsWindowIsUp()
    {
        var toast = Read("Toast.cs");
        Assert.Contains("public event Action? Changed;", toast);
        var show = Squash(Body(toast, "void Show(string text, string? action, Action? onAction, TimeSpan? duration, (string Label, Action Run)? second, bool announce)"));
        int changed = show.IndexOf("Changed?.Invoke();", StringComparison.Ordinal),
            later = show.IndexOf("Dispatcher.BeginInvoke(DispatcherPriority.Loaded,", StringComparison.Ordinal),
            raise = show.IndexOf("AutomationEvents.LiveRegionChanged", StringComparison.Ordinal);
        Assert.True(changed >= 0 && changed < later && later < raise, "window first, then the announcement, at Loaded priority");
        Assert.Contains("if(was)Changed?.Invoke();", Squash(toast));
        Assert.Contains("CornerRadius=newCornerRadius(12);", Squash(toast));
    }

    /// Source with every run of whitespace removed, so a reformat doesn't break a pin.
    static string Squash(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", "");
}
