using FocusApp;
using Xunit;
using static FocusApp.FullScreenRule;

namespace Focus.Tests;

public class FullScreenRuleTests
{
    [Fact]
    public void CoversMonitor_true_for_exact_and_larger_bounds()
    {
        // Primary monitor 1920x1080 exact match
        Assert.True(CoversMonitor(0, 0, 1920, 1080, 0, 0, 1920, 1080));
        // Oversized window extending past all monitor edges
        Assert.True(CoversMonitor(-8, -8, 1928, 1088, 0, 0, 1920, 1080));
        // Secondary monitor to the left with negative X coordinates
        Assert.True(CoversMonitor(-1920, 0, 0, 1080, -1920, 0, 0, 1080));
        Assert.True(CoversMonitor(-1924, -4, 4, 1084, -1920, 0, 0, 1080));
    }

    [Theory]
    [InlineData(1, 0, 1920, 1080)]     // 1px inset on left (e.g. left rail)
    [InlineData(0, 1, 1920, 1080)]     // 1px inset on top (e.g. Focus title bar / top tab bar)
    [InlineData(0, 0, 1919, 1080)]     // 1px inset on right
    [InlineData(0, 0, 1920, 1079)]     // 1px inset on bottom (e.g. taskbar)
    [InlineData(44, 40, 1920, 1040)]   // typical maximized Focus content pane
    public void CoversMonitor_false_when_smaller_on_any_edge(int left, int top, int right, int bottom)
    {
        Assert.False(CoversMonitor(left, top, right, bottom, 0, 0, 1920, 1080));
    }

    [Fact]
    public void IsHeldFullScreen_detects_borderless_fullscreen_and_rejects_normal_states()
    {
        // Borderless full-screen held app
        Assert.True(IsHeldFullScreen(
            isHeldWindow: true, isVisible: true, isIconic: false, isZoomed: false,
            coversMonitor: true, hasCaption: false, shellSaysFull: false));

        // Windowed (does not cover full monitor)
        Assert.False(IsHeldFullScreen(
            isHeldWindow: true, isVisible: true, isIconic: false, isZoomed: false,
            coversMonitor: false, hasCaption: false, shellSaysFull: true));

        // Maximized (zoomed)
        Assert.False(IsHeldFullScreen(
            isHeldWindow: true, isVisible: true, isIconic: false, isZoomed: true,
            coversMonitor: true, hasCaption: false, shellSaysFull: true));

        // Minimized (iconic)
        Assert.False(IsHeldFullScreen(
            isHeldWindow: true, isVisible: true, isIconic: true, isZoomed: false,
            coversMonitor: true, hasCaption: false, shellSaysFull: true));

        // Hidden
        Assert.False(IsHeldFullScreen(
            isHeldWindow: true, isVisible: false, isIconic: false, isZoomed: false,
            coversMonitor: true, hasCaption: false, shellSaysFull: true));

        // Not a held window
        Assert.False(IsHeldFullScreen(
            isHeldWindow: false, isVisible: true, isIconic: false, isZoomed: false,
            coversMonitor: true, hasCaption: false, shellSaysFull: true));
    }

    [Fact]
    public void IsHeldFullScreen_requires_shellSaysFull_when_window_has_caption()
    {
        Assert.False(IsHeldFullScreen(
            isHeldWindow: true, isVisible: true, isIconic: false, isZoomed: false,
            coversMonitor: true, hasCaption: true, shellSaysFull: false));

        Assert.True(IsHeldFullScreen(
            isHeldWindow: true, isVisible: true, isIconic: false, isZoomed: false,
            coversMonitor: true, hasCaption: true, shellSaysFull: true));
    }

    [Fact]
    public void ShouldHideOverlays_mirrors_heldFullScreen()
    {
        Assert.True(ShouldHideOverlays(true));
        Assert.False(ShouldHideOverlays(false));
    }

    [Fact]
    public void ViewWindow_overlays_check_HeldAppFullScreen_and_unsubscribe_ShellFullScreen_on_Closed()
    {
        var sidebar = SourceText.Read("ViewWindow.Sidebar.cs");
        var mail = SourceText.Read("ViewWindow.MailPanel.cs");
        var view = SourceText.Read("ViewWindow.xaml.cs");

        var placeSide = SourceText.Body(sidebar, "void PlaceSide()");
        Assert.Contains("HeldAppFullScreen()", placeSide);
        Assert.Contains("FullScreenRule.ShouldHideOverlays(", placeSide);

        var placeMail = SourceText.Body(mail, "void PlaceMail(string why, bool slide = false)");
        Assert.Contains("HeldAppFullScreen()", placeMail);
        Assert.Contains("FullScreenRule.ShouldHideOverlays(", placeMail);
        Assert.DoesNotContain("Emails.Shown = false", placeMail);

        var raiseSide = SourceText.Body(sidebar, "void RaiseSide(IntPtr fg)");
        Assert.Contains("CheckHeldFullScreen()", raiseSide);
        Assert.Contains("!FullScreenRule.ShouldHideOverlays(_heldFullScreen)", raiseSide);

        var initSidebar = SourceText.Body(sidebar, "void InitSidebar()");
        Assert.Contains("ViewOverlay.ShellFullScreen += OnShellFullScreen;", initSidebar);
        Assert.Contains("ViewOverlay.ShellFullScreen -= OnShellFullScreen;", initSidebar);
        Assert.Contains("_fullScreenWatch.Stop();", initSidebar);

        var placeShown = SourceText.Body(view, "void PlaceShown(TabBase? tab, Point tl, Point br, PxRect? clip, bool activate)");
        Assert.Contains("if (!activate && IsHeldWindowFullScreen(win.Hwnd)) return;", placeShown);
    }
}
