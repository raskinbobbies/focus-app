using FocusApp;
using Xunit;
using static FocusApp.TabShowRules;

namespace Focus.Tests;

public class TabShowRulesTests
{
    [Theory]
    [InlineData(true, false, true, false, "click")]
    [InlineData(true, true, true, false, "drag")]
    [InlineData(false, true, true, false, "list, while another tab was dragged")]
    [InlineData(false, false, true, false, "list, pointer moved with the button down")]
    [InlineData(false, false, false, true, "key")]
    [InlineData(false, false, false, false, "list, no press or key")]
    public void AListChangeSaysWhatCausedIt(bool pressed, bool dragged, bool captured, bool keyboard, string cause) =>
        Assert.Equal(cause, ListCause(pressed, dragged, captured, keyboard));

    [Theory]
    [InlineData(true, false, false, false, false, false, ClickNext.LogAndShow)] // the press selected nothing
    [InlineData(true, true, false, false, false, false, ClickNext.LogAndShow)] // selected in its list, another tab shown
    [InlineData(true, false, true, false, false, false, ClickNext.LogAndShow)] // shown, but not the selected one
    [InlineData(true, true, true, false, false, false, ClickNext.Nothing)] // the click worked
    [InlineData(true, true, true, true, false, false, ClickNext.Nothing)] // and so did one whose press showed it
    [InlineData(false, false, false, false, false, false, ClickNext.Nothing)] // Ctrl or Shift, a button or a drag
    [InlineData(true, false, false, false, true, false, ClickNext.Nothing)] // popped out
    [InlineData(true, false, false, false, false, true, ClickNext.LogOnly)] // greyed: its click reopens it
    public void AClickThatShowedNothingIsPutRight(bool plain, bool selected, bool shown, bool changed, bool popped, bool closed, ClickNext next) =>
        Assert.Equal(next, AfterClick(plain, selected, shown, changed, popped, closed));

    // The press showed B (or B was shown already, or the press was refused), then a window joined as the shown
    // tab before the button was let go: the new tab stays.
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // still selected in its own list
    public void AClickNeverUndoesANewerTabChange(bool selected) =>
        Assert.Equal(ClickNext.LogOnly, AfterClick(plain: true, selected, shown: false, changed: true, poppedOut: false, closed: false));

    [Fact]
    public void TheWindowInFrontIsAskedNothingMoreThanNeeded()
    {
        Assert.Equal("no window", FrontKind(true, false, Never, Never));
        Assert.Equal("the shown tab's window", FrontKind(false, true, Never, Never));
        Assert.Equal("Focus", FrontKind(false, false, () => true, Never));
        Assert.Equal("a Hands off app", FrontKind(false, false, () => false, () => true));
        Assert.Equal("another window", FrontKind(false, false, () => false, () => false));
    }

    static bool Never() => throw new InvalidOperationException("asked");

    [Fact]
    public void OnlyAHiddenTabsVisibleWindowIsReported()
    {
        Assert.True(LeftShowing(false, false, false, false, () => false, () => true));
        Assert.False(LeftShowing(false, false, false, false, () => false, () => false));
        Assert.False(LeftShowing(true, false, false, false, Never, Never));
        Assert.False(LeftShowing(false, true, false, false, Never, Never));
        Assert.False(LeftShowing(false, false, true, false, Never, Never));
        Assert.False(LeftShowing(false, false, false, true, Never, Never));
    }

    [Fact]
    public void AHandsOffWindowIsNeverAskedIfItShows() =>
        Assert.False(LeftShowing(false, false, false, false, () => true, Never));

    [Fact]
    public void ALateAdminRaiseIsPutBackOnlyOverAnotherShownTab()
    {
        Assert.True(PutShownBack(false, true, true, false, false, () => true));
        Assert.False(PutShownBack(false, true, true, false, false, () => false)); // it landed below: nothing to do
        Assert.False(PutShownBack(true, true, true, false, false, Never)); // still the shown tab
        Assert.False(PutShownBack(false, false, true, false, false, Never)); // a web, closed or admin tab is shown
        Assert.False(PutShownBack(false, true, false, false, false, Never)); // another app is in front
        Assert.False(PutShownBack(false, true, true, true, false, Never)); // the admin app came forward itself
        Assert.False(PutShownBack(false, true, true, false, true, Never)); // a popped-out window is in front
    }

    [Fact]
    public void AboveNeedsBothWindowsListed()
    {
        IntPtr[] order = [1, 2, 3];
        Assert.True(Above(order, 1, 3));
        Assert.False(Above(order, 3, 1));
        Assert.False(Above(order, 2, 2));
        Assert.False(Above(order, 1, 9));
        Assert.False(Above(order, 9, 1));
    }

    static readonly WindowIdentity Win = new(0x105, 42, 1000, "Qt");

    [Fact]
    public void OnlyTheVerySameWindowMatches()
    {
        Assert.True(Win.Same(Win with { }));
        Assert.False(Win.Same(Win with { Hwnd = 0x106 }));
        Assert.False(Win.Same(Win with { Pid = 43 }));
        Assert.False(Win.Same(Win with { Start = 1001 })); // a reused pid
        Assert.False(Win.Same(Win with { Class = "Other" }));
    }

    [Fact]
    public void AnUnknownIdentityNeverMatchesEvenItself()
    {
        foreach (var w in new[] { Win with { Start = 0 }, Win with { Start = null }, Win with { Pid = null },
                     Win with { Hwnd = null }, Win with { Class = null } })
            Assert.False(w.Same(w));
    }

    [Fact]
    public void ASavedRepeatMergesIntoTheFirstOnesPlace()
    {
        (string Name, WindowIdentity? Id)[] tabs =
        [
            ("web", null), ("first", Win), ("other window", Win with { Hwnd = 7 }), ("repeat", Win), ("web 2", null),
            ("no start", Win with { Start = null }), ("no start 2", Win with { Start = null }),
        ];
        Assert.Equal(["web", "first+repeat", "other window", "web 2", "no start", "no start 2"],
            WindowIdentity.MergeRepeats(tabs, t => t.Id, (a, b) => ($"{a.Name}+{b.Name}", b.Id)).Select(t => t.Name));
        // Entries that can't become tabs are left out first, so a bad first one never costs the good repeat.
        Assert.Equal(["web", "other window", "repeat"],
            WindowIdentity.MergeRepeats(tabs.Take(4).Where(t => t.Name != "first"), t => t.Id, (_, b) => b).Select(t => t.Name));
    }

    [Fact]
    public void TheLogLimitCountsWhatItLeavesOut()
    {
        var limit = new LogLimit(2, 1000);
        Assert.True(limit.Allow(0, out _));
        Assert.True(limit.Allow(10, out _));
        Assert.False(limit.Allow(20, out _));
        Assert.False(limit.Allow(999, out _));
        Assert.True(limit.Allow(1000, out var dropped));
        Assert.Equal(2, dropped);
        Assert.True(limit.Allow(1001, out dropped));
        Assert.Equal(0, dropped);
        Assert.True(limit.Allow(5, out _)); // a clock that went back starts again
    }

    [Theory]
    [InlineData(true, true, true, false)]   // this view or its tab in front: given the keyboard, no line
    [InlineData(true, false, false, false)] // none found: not given it, no line
    [InlineData(true, null, false, true)]   // can't tell: not given it, logged
    [InlineData(false, null, false, false)] // not activating (OwnsForeground isn't asked): nothing
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, false)]
    public void AShownTabTakesTheKeyboardOnlyWhenFocusIsInFront(bool activate, bool? owns, bool takes, bool logs)
    {
        Assert.Equal(takes, TabShowRules.TakesKeyboard(activate, owns));
        Assert.Equal(logs, TabShowRules.LogUnknownFront(activate, owns));
    }

    [Fact]
    public void TheUnknownFrontLineKeepsUpWithTheOwnersTest()
    {
        // The owner's test: tab changes 3 s apart, each laid out with activate up to three times. The limit allows them all.
        var limit = TabShowRules.UnknownFrontLog();
        for (var change = 0; change < 8; change++)
            for (var layout = 0; layout < 3; layout++)
            {
                Assert.True(limit.Allow(100_000 + change * 3000 + layout * 50, out var dropped));
                Assert.Equal(0, dropped);
            }
    }

    [Fact]
    public void TheUnknownFrontLineIsLimitedToTwentyEveryTenSeconds()
    {
        var limit = TabShowRules.UnknownFrontLog();
        for (var i = 0; i < 20; i++)
        {
            Assert.True(limit.Allow(100_000 + i * 10, out var dropped));
            Assert.Equal(0, dropped);
        }
        Assert.False(limit.Allow(109_999, out _)); // the 21st inside the 10 s is left out
        Assert.True(limit.Allow(110_000, out var count)); // the next, 10 s after the first, is logged
        Assert.Equal(1, count); // with the count of those left out
    }
}
