using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

public class HiddenWakeRuleTests
{
    [Theory]
    [InlineData("Shell_TrayWnd", true)]
    [InlineData("Shell_SecondaryTrayWnd", true)]
    [InlineData("NotifyIconOverflowWindow", true)]
    [InlineData("TopLevelWindowForOverflowXamlIsland", true)]
    [InlineData("Progman", true)]
    [InlineData("WorkerW", true)]
    [InlineData("shell_traywnd", false)]
    [InlineData("Chrome_WidgetWin_1", false)]
    [InlineData("ApplicationFrameWindow", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsShellSurface_MatchesKnownShellClassesOrdinal(string? windowClass, bool expected) =>
        Assert.Equal(expected, HiddenWakeRule.IsShellSurface(windowClass));

    [Fact]
    public void ShouldSwitchToView_TrueWhenUserInteractedAndForegroundOrShellTriggeredPastGrace()
    {
        Assert.True(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 10_000,
            lastHiddenAtMs: 10_000 - HiddenWakeRule.HideGraceMs,
            lastInputAgeMs: 250));

        Assert.True(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 100,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 0));
    }

    [Fact]
    public void ShouldSwitchToView_FalseWhenQuietInFront()
    {
        Assert.False(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: true,
            isForegroundOrShellTriggered: true,
            nowMs: 10_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 100));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(HiddenWakeRule.HideGraceMs - 1, false)]
    [InlineData(HiddenWakeRule.HideGraceMs, true)]
    public void ShouldSwitchToView_RespectsHideGraceBoundary(long elapsedSinceHide, bool expected)
    {
        Assert.Equal(expected, HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: 20_000 - elapsedSinceHide,
            lastInputAgeMs: 100));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(HiddenWakeRule.InputWindowMs, true)]
    [InlineData(HiddenWakeRule.InputWindowMs + 1, false)]
    public void ShouldSwitchToView_RespectsInputWindowBoundary(long lastInputAgeMs, bool expected)
    {
        Assert.Equal(expected, HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: lastInputAgeMs));
    }

    [Fact]
    public void ShouldSwitchToView_FalseWhenNotForegroundOrShellTriggered()
    {
        Assert.False(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: false,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 50));
    }

    [Fact]
    public void ShouldSwitchToView_FalseWhenOfficeLaunchInFlightForOtherView()
    {
        Assert.False(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 50,
            officeLaunchInFlight: true));

        Assert.True(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 50,
            officeLaunchInFlight: false));
    }

    [Fact]
    public void ShouldSwitchToView_HiddenBrowserWithoutShellTriggerDoesNotHijackVisibleFocus()
    {
        // Clicking a link while a Focus view window is visible: do not hijack-switch; re-hide and toast instead.
        Assert.False(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 50,
            officeLaunchInFlight: false,
            isBrowser: true,
            shellTriggered: false,
            focusHostVisible: true));

        // Taskbar / Start / desktop click (shellTriggered: true): still switches directly to the browser's view.
        Assert.True(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 50,
            officeLaunchInFlight: false,
            isBrowser: true,
            shellTriggered: true,
            focusHostVisible: true));

        // All Focus view windows minimized/hidden: foreground wake may still switch to the browser's view.
        Assert.True(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 50,
            officeLaunchInFlight: false,
            isBrowser: true,
            shellTriggered: false,
            focusHostVisible: false));

        // Non-browser single-instance apps keep existing wake-to-view behavior even while Focus is visible.
        Assert.True(HiddenWakeRule.ShouldSwitchToView(
            quietInFront: false,
            isForegroundOrShellTriggered: true,
            nowMs: 20_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastInputAgeMs: 50,
            officeLaunchInFlight: false,
            isBrowser: false,
            shellTriggered: false,
            focusHostVisible: true));
    }

    [Fact]
    public void ViewManager_WiresHiddenWakeRuleAndShellTracking()
    {
        var vm = Read("ViewManager.cs");
        var hideIfNotShown = Body(vm, "void HideIfNotShown(IntPtr hwnd)");
        Assert.Contains("HiddenWakeRule.ShouldSwitchToView(", hideIfNotShown);
        Assert.Contains("isBrowser,", hideIfNotShown);
        Assert.Contains("shellRecent,", hideIfNotShown);
        Assert.Contains("focusHostVisible)", hideIfNotShown);
        Assert.Contains("Open(f.Ws);", hideIfNotShown);
        Assert.Contains("HostWindowOf(f.Ws)?.Select(f.Tab, cause: \"app activated\");", hideIfNotShown);
        Assert.Contains("HideWindow(f.Tab, recordHidden: false);", hideIfNotShown);
        Assert.Contains("NotifyHiddenBrowser(f);", hideIfNotShown);

        var handleWinEvent = Body(vm, "void HandleWinEvent(uint evt");
        Assert.Contains("case Native.EVENT_SYSTEM_FOREGROUND:", handleWinEvent);
        Assert.Contains("var onScreen = OnScreen(fgTab.Ws, fgTab.Tab);", handleWinEvent);
        Assert.Contains("!onScreen && _reshown.Add(hwnd)", handleWinEvent);

        var noteForeground = Body(Read("ViewManager.NewWindows.cs"), "void NoteForeground(IntPtr hwnd)");
        Assert.Contains("chain.Windows.Count > 0 && HiddenWakeRule.IsShellSurface(Native.GetClass(hwnd))", noteForeground);
        Assert.Contains("_lastShellFocusAt = now;", noteForeground);
    }
}
