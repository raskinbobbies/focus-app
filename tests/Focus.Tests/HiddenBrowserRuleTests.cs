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
    public void ShouldNotify_TrueWhenBrowserOutsideSettleAndCooldownWithVisibleHost()
    {
        Assert.True(HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: false,
            hostVisible: true,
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
            hostVisible: true,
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
            hostVisible: true,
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
            hostVisible: true,
            nowMs: 10_000,
            lastHiddenAtMs: HiddenBrowserRule.Never,
            lastNotifiedAtMs: HiddenBrowserRule.Never));
    }

    [Fact]
    public void ShouldNotify_FalseWhenHostNotVisible()
    {
        Assert.False(HiddenBrowserRule.ShouldNotify(
            isBrowser: true,
            quietInFront: false,
            hostVisible: false,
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
            hostVisible: true,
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
            hostVisible: true,
            nowMs: 20_000,
            lastHiddenAtMs: 0,
            lastNotifiedAtMs: 20_000 - elapsedSinceNotify));
    }

    [Fact]
    public void ToastCopy_DiffersBetweenOtherViewAndSameView()
    {
        Assert.Equal("Brave opened in “Entertainment”.", HiddenBrowserRule.ToastMessage("Brave", "Entertainment", sameView: false));
        Assert.Equal("Switch", HiddenBrowserRule.ActionLabel(sameView: false));

        Assert.Equal("Brave opened a tab.", HiddenBrowserRule.ToastMessage("Brave", "AI", sameView: true));
        Assert.Equal("Show", HiddenBrowserRule.ActionLabel(sameView: true));

        Assert.Equal("Edge opened in another view.", HiddenBrowserRule.ToastMessage("Edge", "  ", sameView: false));
    }

    [Fact]
    public void ViewManager_WiresHiddenBrowserToastInHideIfNotShown()
    {
        var code = Read("ViewManager.cs");

        var hideIfNotShown = Body(code, "void HideIfNotShown(IntPtr hwnd)");
        Assert.Contains("HideWindow(f.Tab, recordHidden: false);", hideIfNotShown);
        Assert.Contains("NotifyHiddenBrowser(f);", hideIfNotShown);

        var notify = Body(code, "void NotifyHiddenBrowser((Workspace Ws, WindowTab Tab) f)");
        Assert.Contains("HiddenBrowserRule.ShouldNotify(", notify);
        Assert.Contains("HiddenBrowserRule.IsBrowserProcess(", notify);
        Assert.Contains("_hotkeys?.IsQuietInFront() == true", notify);
        Assert.Contains("FrontWindow", notify);
        Assert.Contains("host.ShowToast(", notify);
        Assert.Contains("Open(targetWs,", notify);
        Assert.Contains("ShowTab(targetWs, targetTab,", notify);

        var hideWindow = Body(code, "HideEnd HideWindow(WindowTab t, bool recordHidden)");
        Assert.Contains("if (recordHidden) _lastHiddenAt[t.Hwnd] = Environment.TickCount64;", hideWindow);

        var forgetReshow = Body(code, "void ForgetReshow(IntPtr hwnd)");
        Assert.Contains("_lastHiddenAt.Remove(hwnd);", forgetReshow);
        Assert.Contains("_lastReshowToastAt.Remove(hwnd);", forgetReshow);

        Assert.Contains("ForgetReshow(win.Hwnd);", Body(code, "public bool Release(WindowTab win, Native.POINT? dropAt = null)"));
        Assert.Contains("ForgetReshow(tab.Hwnd);", Body(code, "void ForgetWindow(Workspace ws, WindowTab tab, bool destroyed = false)"));
    }
}
