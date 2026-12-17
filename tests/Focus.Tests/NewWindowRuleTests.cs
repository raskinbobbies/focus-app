using FocusApp;
using Xunit;
using static FocusApp.NewWindowRule;

namespace Focus.Tests;

public class NewWindowRuleTests
{
    const long T = 1_000_000; // the moment the candidate showed

    static Held HeldInFront() => new("Work", "T3 Code", long.MaxValue, Broken: false, ChainInFront: false);
    static Held HeldLeft(long msBeforeShow, bool chain = false, bool broken = false) =>
        new("Work", "T3 Code", T - msBeforeShow, broken, chain);
    static Candidate Explorer(bool foreground = true, string? refusal = null) =>
        new("explorer", T, InputAt: T - 100, IsFocus: false, HeldProcess: false, IsForeground: foreground, Refusal: refusal);

    static Verdict Decide(Candidate c, Held? held, bool viewShowing = true, bool showingAll = false) =>
        NewWindowRule.Decide(c, held, viewShowing, showingAll);

    [Fact]
    public void Joins_when_the_held_window_is_still_in_front()
    {
        var v = Decide(Explorer(), HeldInFront());
        Assert.True(v.Join);
        Assert.Equal("joined view \"Work\": opened from held tab [T3 Code]", v.Reason);
    }

    [Fact]
    public void Joins_when_it_shows_within_the_grace_after_the_held_window_left()
    {
        Assert.True(Decide(Explorer(), HeldLeft(HeldGraceMs)).Join);
    }

    [Fact]
    public void Not_joined_when_it_shows_after_the_grace()
    {
        var v = Decide(Explorer(), HeldLeft(HeldGraceMs + 1));
        Assert.False(v.Join);
        Assert.Contains("left the front", v.Reason);
    }

    [Fact]
    public void A_chain_window_in_front_stretches_the_limit()
    {
        // Word: its splash took the front after T3 Code, and the document shows 5 s later.
        Assert.True(Decide(Explorer(), HeldLeft(5_000, chain: true)).Join);
        Assert.False(Decide(Explorer(), HeldLeft(ChainMaxMs + 1, chain: true)).Join);
    }

    [Fact]
    public void Not_joined_when_nothing_held_was_in_front()
    {
        // Win+E from the desktop, a window opened before any tab was focused.
        var v = Decide(Explorer(), null);
        Assert.False(v.Join);
        Assert.Equal("not joined: no held tab was in front", v.Reason);
    }

    [Fact]
    public void Not_joined_when_another_window_came_in_between()
    {
        // The taskbar, the Start menu or another app took the front after the held tab.
        var v = Decide(Explorer(), HeldLeft(200, broken: true));
        Assert.False(v.Join);
        Assert.Contains("another window was in front after [T3 Code]", v.Reason);
    }

    [Fact]
    public void Not_joined_without_a_key_press_or_click_just_before()
    {
        var v = Decide(Explorer() with { InputAt = T - HeldGraceMs - 1 }, HeldInFront());
        Assert.False(v.Join);
        Assert.Contains("key press or click", v.Reason);
    }

    [Fact]
    public void Not_joined_unless_it_took_the_foreground()
    {
        var v = Decide(Explorer(foreground: false), HeldInFront());
        Assert.False(v.Join);
        Assert.Contains("foreground", v.Reason);
    }

    [Fact]
    public void Not_joined_when_the_view_left_the_screen_or_show_all_is_on()
    {
        Assert.False(Decide(Explorer(), HeldInFront(), viewShowing: false).Join);
        Assert.False(Decide(Explorer(), HeldInFront(), showingAll: true).Join);
    }

    [Fact]
    public void The_drop_strip_filters_still_apply()
    {
        var v = Decide(Explorer(refusal: "shell UI (Shell_TrayWnd)"), HeldInFront());
        Assert.False(v.Join);
        Assert.Equal("not joined: shell UI (Shell_TrayWnd)", v.Reason);
    }

    [Fact]
    public void Focus_and_held_apps_are_left_to_other_paths()
    {
        Assert.False(Decide(Explorer() with { IsFocus = true }, HeldInFront()).Join);
        Assert.False(Decide(Explorer() with { HeldProcess = true }, HeldInFront()).Join);
    }

    [Fact]
    public void Recent_is_true_only_while_the_claim_holds()
    {
        Assert.True(Recent(HeldInFront(), T, T));
        Assert.True(Recent(HeldLeft(HeldGraceMs), T, T));
        Assert.False(Recent(HeldLeft(HeldGraceMs + 1), T, T));
        Assert.True(Recent(HeldLeft(HeldGraceMs + 1, chain: true), T, T));
        Assert.False(Recent(HeldLeft(10, broken: true), T, T));
        Assert.False(Recent(null, T, T));
        Assert.False(Recent(HeldInFront(), T, T - HeldGraceMs - 1)); // no input lately
    }

    [Theory]
    [InlineData("EXCEL", true)]
    [InlineData("excel.exe", true)]
    [InlineData("WINWORD", true)]
    [InlineData("POWERPNT", true)]
    [InlineData("OUTLOOK", false)]
    [InlineData("explorer", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Office_processes_are_recognised(string? process, bool expected) =>
        Assert.Equal(expected, IsOfficeProcess(process));

    [Fact]
    public void Office_launch_from_browser_or_webview_gets_longer_grace_window()
    {
        var browserHeld = new Held("Work", "SharePoint - Brave", T - 10_000, Broken: false, ChainInFront: false, FromBrowser: true);
        var excel = new Candidate("EXCEL", T, InputAt: T - 10_000, IsFocus: false, HeldProcess: false, IsForeground: true, Refusal: null);
        Assert.True(Decide(excel, browserHeld).Join);
        Assert.True(Recent(browserHeld, T, T - 10_000, "EXCEL"));

        var webHeld = new Held("Work", "SharePoint", long.MaxValue, Broken: false, ChainInFront: false, OfficeLaunch: true, FromBrowser: true);
        Assert.True(Decide(excel with { InputAt = T - OfficeLaunchGraceMs }, webHeld).Join);
        Assert.False(Decide(excel with { InputAt = T - OfficeLaunchGraceMs - 1 }, webHeld).Join);
    }

    [Fact]
    public void Non_office_app_from_browser_keeps_normal_grace_window()
    {
        var browserHeld = new Held("Work", "SharePoint - Brave", T - 5_000, Broken: false, ChainInFront: false, FromBrowser: true);
        var explorer = Explorer() with { InputAt = T - 5_000 };
        Assert.False(Decide(explorer, browserHeld).Join);
        Assert.False(Recent(browserHeld, T, T - 5_000, "explorer"));
    }

    [Theory]
    [InlineData("EXCEL")]
    [InlineData("WINWORD")]
    [InlineData("POWERPNT")]
    public void Active_view_office_launch_beats_same_app_rule(string officeProcess)
    {
        // Another view already holds Excel/Word/PowerPoint (HeldProcess: true), yet the active view's
        // browser or WebView2 tab launched this SharePoint file: it must join the active view.
        var browserHeld = new Held("ActiveView", "SharePoint - Brave", long.MaxValue, Broken: false, ChainInFront: false, FromBrowser: true);
        var webHeld = new Held("ActiveView", "SharePoint", long.MaxValue, Broken: false, ChainInFront: false, OfficeLaunch: true, FromBrowser: true);
        var cand = new Candidate(officeProcess, T, InputAt: T - 8_000, IsFocus: false, HeldProcess: true, IsForeground: true, Refusal: null);

        var fromBrowser = Decide(cand, browserHeld);
        Assert.True(fromBrowser.Join);
        Assert.Contains("ActiveView", fromBrowser.Reason);

        var fromWeb = Decide(cand, webHeld);
        Assert.True(fromWeb.Join);
        Assert.Contains("ActiveView", fromWeb.Reason);
    }

    [Fact]
    public void Same_app_rule_still_applies_to_non_browser_or_non_office_windows()
    {
        var t3Held = HeldInFront();
        var excel = new Candidate("EXCEL", T, InputAt: T - 100, IsFocus: false, HeldProcess: true, IsForeground: true, Refusal: null);
        Assert.False(Decide(excel, t3Held).Join);

        var browserHeld = new Held("ActiveView", "Brave", long.MaxValue, Broken: false, ChainInFront: false, FromBrowser: true);
        var explorer = Explorer() with { HeldProcess = true };
        Assert.False(Decide(explorer, browserHeld).Join);
    }
}
