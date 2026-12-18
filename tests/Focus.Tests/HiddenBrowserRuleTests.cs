using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

public class HiddenBrowserRuleTests
{
    [Theory]
    [InlineData("brave", true)]
    [InlineData("brave.exe", true)]
    [InlineData("BRAVE.EXE", true)]
    [InlineData(@"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", true)]
    [InlineData("chrome", true)]
    [InlineData("msedge.exe", true)]
    [InlineData("firefox", true)]
    [InlineData("vivaldi.exe", true)]
    [InlineData("opera", true)]
    [InlineData("arc.exe", true)]
    [InlineData("waterfox", true)]
    [InlineData("librewolf.exe", true)]
    [InlineData("zen", true)]
    [InlineData("floorp.exe", true)]
    [InlineData("thorium", true)]
    [InlineData("chromium.exe", true)]
    [InlineData("notepad", false)]
    [InlineData("excel.exe", false)]
    [InlineData("outlook.exe", false)]
    [InlineData("code", false)]
    [InlineData("launcher.exe", false)]
    [InlineData("browser.exe", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsBrowserProcess_MatchesDesktopBrowsersOnly(string? input, bool expected) =>
        Assert.Equal(expected, HiddenBrowserRule.IsBrowserProcess(input));

    [Theory]
    [InlineData("brave", "Brave")]
    [InlineData("BRAVE.EXE", "Brave")]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "Chrome")]
    [InlineData("msedge.exe", "Edge")]
    [InlineData("firefox", "Firefox")]
    [InlineData("vivaldi", "Vivaldi")]
    [InlineData("opera.exe", "Opera")]
    [InlineData("arc", "Arc")]
    [InlineData("waterfox", "Waterfox")]
    [InlineData("librewolf", "LibreWolf")]
    [InlineData("zen.exe", "Zen")]
    [InlineData("floorp", "Floorp")]
    [InlineData("thorium", "Thorium")]
    [InlineData("chromium", "Chromium")]
    [InlineData("mybrowser.exe", "Mybrowser")]
    [InlineData("k", "K")]
    [InlineData("", "Browser")]
    [InlineData("   ", "Browser")]
    [InlineData(null, "Browser")]
    public void FriendlyName_FormatsKnownAndFallbackNames(string? input, string expected) =>
        Assert.Equal(expected, HiddenBrowserRule.FriendlyName(input));

    [Fact]
    public void Constants_UseResponsiveTimingsAndTenSecondDuration()
    {
        Assert.Equal(600, HiddenBrowserRule.SettleMs);
        Assert.Equal(1000, HiddenBrowserRule.CooldownMs);
        Assert.Equal(2500, HiddenBrowserRule.TitleInputWindowMs);
        Assert.Equal(TimeSpan.FromSeconds(10), HiddenBrowserRule.ToastDuration);
    }

    [Fact]
    public void ShouldNotify_TrueWhenBrowserOutsideSettleAndCooldownWithHostOrTray()
    {
        Assert.True(HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            nowMs: 10_000,
            lastHiddenAtMs: 10_000 - HiddenBrowserRule.SettleMs,
            lastNotifiedAtMs: 10_000 - HiddenBrowserRule.CooldownMs));
    }

    [Fact]
    public void ShouldNotify_TrueWhenNeverHiddenOrNeverNotified()
    {
        Assert.True(HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            nowMs: 100,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Fact]
    public void ShouldNotify_FalseForNonBrowser()
    {
        Assert.False(HiddenBrowserRule.ShouldNotify(
            isBrowser: false,
            quietInFront: false,
            hostOrTrayAvailable: true,
            nowMs: 10_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Fact]
    public void ShouldNotify_FalseWhenQuietAppInFront()
    {
        Assert.False(HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: true,
            hostOrTrayAvailable: true,
            nowMs: 10_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Fact]
    public void ShouldNotify_FalseWhenNeitherHostNorTrayAvailable()
    {
        Assert.False(HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: false,
            nowMs: 10_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Theory]
    [InlineData(HiddenBrowserRule.SettleMs - 1, false)]
    [InlineData(HiddenBrowserRule.SettleMs, true)]
    public void ShouldNotify_RespectsSettleWindowBoundary(long elapsedSinceHide, bool expected)
    {
        Assert.Equal(expected, HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            nowMs: 20_000,
            lastHiddenAtMs: 20_000 - elapsedSinceHide,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Theory]
    [InlineData(HiddenBrowserRule.CooldownMs - 1, false)]
    [InlineData(HiddenBrowserRule.CooldownMs, true)]
    public void ShouldNotify_RespectsCooldownBoundary(long elapsedSinceNotify, bool expected)
    {
        Assert.Equal(expected, HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            nowMs: 20_000,
            lastHiddenAtMs: 0,
            lastNotifiedAtMs: 20_000 - elapsedSinceNotify));
    }

    [Fact]
    public void ShouldNotifyTitleChange_TrueWhenDistinctNonEmptyTitleAndRecentUserInput()
    {
        Assert.True(HiddenBrowserRule.ShouldNotifyTitleChange(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            previousTitle: "Home - Brave",
            currentTitle: "GitHub - Brave",
            lastInputAgeMs: 150,
            nowMs: 10_000,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Theory]
    [InlineData(false, false, true, "Old - Brave", "New - Brave", 100)] // non-browser
    [InlineData(true, true, true, "Old - Brave", "New - Brave", 100)]   // quiet/full-screen app in front
    [InlineData(true, false, false, "Old - Brave", "New - Brave", 100)] // neither host nor tray available
    [InlineData(true, false, true, "Old - Brave", "", 100)]             // empty title
    [InlineData(true, false, true, "Old - Brave", "   ", 100)]          // whitespace title
    [InlineData(true, false, true, "Old - Brave", null, 100)]           // null title
    [InlineData(true, false, true, "Same - Brave", "Same - Brave", 100)] // unchanged title
    [InlineData(true, false, true, "Same - Brave", "  Same - Brave  ", 100)] // unchanged after trim
    public void ShouldNotifyTitleChange_FalseWhenGuardsFail(
        bool isBrowser, bool quietInFront, bool hostOrTrayAvailable, string? prev, string? next, long inputAge)
    {
        Assert.False(HiddenBrowserRule.ShouldNotifyTitleChange(
            isBrowser, quietInFront, hostOrTrayAvailable, prev, next, inputAge,
            nowMs: 10_000, lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(HiddenBrowserRule.TitleInputWindowMs, true)]
    [InlineData(HiddenBrowserRule.TitleInputWindowMs + 1, false)]
    public void ShouldNotifyTitleChange_RespectsInputWindowBoundary_ToIgnoreBackgroundTitleChanges(long inputAgeMs, bool expected)
    {
        Assert.Equal(expected, HiddenBrowserRule.ShouldNotifyTitleChange(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            previousTitle: "Inbox - Gmail - Chrome",
            currentTitle: "(3) Inbox - Gmail - Chrome",
            lastInputAgeMs: inputAgeMs,
            nowMs: 20_000,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Theory]
    [InlineData(HiddenBrowserRule.TitleDuplicateCooldownMs - 1, false)]
    [InlineData(HiddenBrowserRule.TitleDuplicateCooldownMs, true)]
    public void ShouldNotifyTitleChange_DeduplicatesSameTitleWithinWindow_ButAllowsNewTitleImmediately(long elapsed, bool expectedForSameTitle)
    {
        // Same title repeated within TitleDuplicateCooldownMs is suppressed.
        Assert.Equal(expectedForSameTitle, HiddenBrowserRule.ShouldNotifyTitleChange(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            previousTitle: "Loading - Brave",
            currentTitle: "Docs - Brave",
            lastInputAgeMs: 50,
            nowMs: 30_000,
            lastNotifiedAtMs: 30_000 - elapsed,
            lastNotifiedTitle: "Docs - Brave"));

        // A brand-new title notifies immediately even right after a prior notification, refreshing the toast.
        Assert.True(HiddenBrowserRule.ShouldNotifyTitleChange(
            isBrowser: true,
            quietInFront: false,
            hostOrTrayAvailable: true,
            previousTitle: "Docs - Brave",
            currentTitle: "Second Link - Brave",
            lastInputAgeMs: 50,
            nowMs: 30_000,
            lastNotifiedAtMs: 29_900,
            lastNotifiedTitle: "Docs - Brave"));
    }

    [Fact]
    public void ToastAndTrayCopy_DiffersBetweenOtherViewAndSameView()
    {
        Assert.Equal("Brave opened in “Entertainment”.", HiddenBrowserRule.ToastMessage("Brave", "Entertainment", sameView: false));
        Assert.Equal("Switch", HiddenBrowserRule.ActionLabel(sameView: false));
        Assert.Equal("to switch", HiddenBrowserRule.TrayClickTo(sameView: false));

        Assert.Equal("Brave opened a tab.", HiddenBrowserRule.ToastMessage("Brave", "AI", sameView: true));
        Assert.Equal("Show", HiddenBrowserRule.ActionLabel(sameView: true));
        Assert.Equal("to show", HiddenBrowserRule.TrayClickTo(sameView: true));

        Assert.Equal("Edge opened in another view.", HiddenBrowserRule.ToastMessage("Edge", "  ", sameView: false));
    }

    [Fact]
    public void ViewManager_WiresHiddenBrowserDetection_NameChange_ProminentToast_AndTrayFallback()
    {
        var code = Read("ViewManager.cs");

        var hooks = Body(code, "void InstallHooks()");
        Assert.Contains("TabNative.EVENT_OBJECT_NAMECHANGE", hooks);

        var handleWinEvent = Body(code, "void HandleWinEvent(uint evt");
        Assert.Contains("if (evt == TabNative.EVENT_OBJECT_NAMECHANGE && !_attached.Contains(hwnd)) return;", handleWinEvent);
        Assert.Contains("case TabNative.EVENT_OBJECT_NAMECHANGE when _attached.Contains(hwnd)", handleWinEvent);
        Assert.Contains("CheckHiddenTitleChange(hwnd)", handleWinEvent);

        var hideIfNotShown = Body(code, "void HideIfNotShown(IntPtr hwnd)");
        Assert.Contains("HideWindow(f.Tab, recordHidden: false);", hideIfNotShown);
        Assert.Contains("NotifyHiddenBrowser(f);", hideIfNotShown);

        var notify = Body(code, "void NotifyHiddenBrowser((Workspace Ws, WindowTab Tab) f)");
        Assert.Contains("HiddenBrowserRule.ShouldNotify(", notify);
        Assert.Contains("HiddenBrowserRule.IsBrowserProcess(", notify);
        Assert.Contains("_hotkeys?.IsQuietInFront() == true", notify);
        Assert.Contains("host != null || _tray != null", notify);
        Assert.Contains("ShowHiddenBrowserNotification(f, host, now);", notify);

        var titleCheck = Body(code, "void CheckHiddenTitleChange(IntPtr hwnd)");
        Assert.Contains("if (!StillThere(hwnd)) return;", titleCheck);
        Assert.Contains("Native.GetTitle(hwnd)", titleCheck);
        Assert.Contains("HiddenBrowserRule.ShouldNotifyTitleChange(", titleCheck);
        Assert.Contains("ShowHiddenBrowserNotification(f, host, now);", titleCheck);

        var showNotification = Body(code, "void ShowHiddenBrowserNotification((Workspace Ws, WindowTab Tab) f, ViewWindow? host, long now)");
        Assert.Contains("host.ShowToast(msg, action, switchAction, HiddenBrowserRule.ToastDuration, prominent: true, dotColor: dotColor);", showNotification);
        Assert.Contains("HostInFront(Native.GetForegroundWindow()) == null", showNotification);
        Assert.Contains("_tray.Notify(msg, HiddenBrowserRule.TrayClickTo(sameView), switchAction, HiddenBrowserRule.ToastDuration)", showNotification);
        Assert.Contains("Open(targetWs,", showNotification);
        Assert.Contains("ShowTab(targetWs, targetTab,", showNotification);

        var hideWindow = Body(code, "HideEnd HideWindow(WindowTab t, bool recordHidden)");
        Assert.Contains("if (recordHidden) _lastHiddenAt[t.Hwnd] = Environment.TickCount64;", hideWindow);
        Assert.Contains("t.RefreshTitle();", hideWindow);

        var forgetReshow = Body(code, "void ForgetReshow(IntPtr hwnd)");
        Assert.Contains("_nameChanged.Remove(hwnd);", forgetReshow);
        Assert.Contains("_lastHiddenAt.Remove(hwnd);", forgetReshow);
        Assert.Contains("_lastReshowToastAt.Remove(hwnd);", forgetReshow);
        Assert.Contains("_lastNotifiedTitle.Remove(hwnd);", forgetReshow);
        Assert.Contains("_lastTrayNotifyUntil.Remove(hwnd);", forgetReshow);

        Assert.Contains("ForgetReshow(win.Hwnd);", Body(code, "public bool Release(WindowTab win, Native.POINT? dropAt = null)"));
        Assert.Contains("ForgetReshow(tab.Hwnd);", Body(code, "void ForgetWindow(Workspace ws, WindowTab tab, bool destroyed = false)"));
    }
}
