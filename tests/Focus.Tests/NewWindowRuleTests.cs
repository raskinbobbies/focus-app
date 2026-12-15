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
}
