using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Event sequences as Focus sees them, fed to NewWindowTracker, then decided by NewWindowRule.
public class NewWindowTrackerTests
{
    const nint T3 = 1, Strip = 2, Taskbar = 3, Explorer = 10, Splash = 11, Word = 12;
    long _now = 1_000_000, _input = 1_000_000;
    readonly NewWindowTracker<string> _t = new();

    void At(long ms) => _now += ms;
    void Click() => _input = _now;
    void Front(nint fg) =>
        _t.Foreground(fg, fg == T3 ? ("Work", "Work", "T3 Code") : null, focusHost: fg == Strip, _now);
    NewWindowRule.Held? Show(nint hwnd, nint fg, bool splash = false) => _t.Shown(hwnd, fg, _now, _input, splash);

    NewWindowRule.Verdict Decide(NewWindowRule.Held? held, bool foreground = true) => NewWindowRule.Decide(
        new("explorer", _now, _input, IsFocus: false, HeldProcess: false, IsForeground: foreground, Refusal: null),
        held, viewShowing: true, showingAll: false);

    [Fact]
    public void A_window_given_back_and_shown_again_never_rejoins()
    {
        Front(T3); Click();
        _t.Created(Explorer, _now); // it joined moments ago...
        At(500); _t.GivenBack(Explorer, _now); // ...and the grey ✕ gave it back
        Front(Strip); // the click on the ✕: Focus's own window, which doesn't break the claim
        Assert.Null(Show(Explorer, Strip)); // ShowAtPlacement shows it again
        Front(Explorer);
        Assert.Null(Show(Explorer, Explorer));
    }

    [Fact]
    public void A_window_made_long_ago_never_joins()
    {
        _t.Created(Explorer, _now); // ignored: no held tab yet
        Front(T3); Click();
        Assert.Null(Show(Explorer, T3));
    }

    [Fact]
    public void Not_joined_after_the_taskbar_took_the_front()
    {
        Front(T3); Click();
        At(300); Front(Taskbar); Click();
        At(300); _t.Created(Explorer, _now);
        Assert.Null(Show(Explorer, Taskbar));
        Assert.False(Decide(_t.Shown(Explorer, Explorer, _now, _input, false)).Join);
    }

    [Fact]
    public void Joins_when_its_foreground_comes_before_its_show()
    {
        Front(T3); Click();
        At(200); _t.Created(Explorer, _now);
        At(100); Front(Explorer); // seems to break the claim
        var held = Show(Explorer, Explorer);
        Assert.NotNull(held);
        Assert.True(Decide(held).Join);
    }

    [Fact]
    public void Not_joined_after_twenty_minutes_in_the_held_tab_with_no_input()
    {
        Front(T3); Click();
        At(20 * 60_000); _t.Created(Explorer, _now); // a Windows Update or OneDrive prompt
        Assert.Null(Show(Explorer, T3));
        Front(Explorer);
        Assert.Null(Show(Explorer, Explorer));
    }

    [Fact]
    public void A_splash_tool_window_carries_the_claim_to_the_document()
    {
        Front(T3); Click(); // open a .docx from T3
        At(800); _t.Created(Splash, _now);
        Assert.Null(Show(Splash, T3, splash: true)); // never a tab itself
        At(50); Front(Splash); // doesn't break the claim
        At(6_000); _t.Created(Word, _now);
        var held = Show(Word, Splash);
        Assert.NotNull(held);
        Front(Word);
        Assert.True(Decide(held).Join);
    }

    [Fact]
    public void A_refused_candidate_in_front_ends_the_chain()
    {
        Front(T3); Click();
        At(200); _t.Created(Explorer, _now);
        Assert.NotNull(Show(Explorer, T3));
        Front(Explorer);
        _t.Refused(Explorer); // e.g. a dialog-like window the filters turned down
        At(1_000); _t.Created(Word, _now);
        Assert.Null(Show(Word, Explorer));
    }
}
