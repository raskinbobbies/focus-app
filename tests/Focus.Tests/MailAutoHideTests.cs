using FocusApp;
using Xunit;
using static FocusApp.MailAutoHide;

namespace Focus.Tests;

public class MailAutoHideTests
{
    static readonly TimeSpan Short = Delay - TimeSpan.FromMilliseconds(1);

    [Fact]
    public void HidesOnceThePointerHasBeenAwayTwoSeconds()
    {
        Assert.False(ShouldHide(false, false, false, false, false, Short));
        Assert.True(ShouldHide(false, false, false, false, false, Delay));
    }

    [Fact]
    public void NeverHidesWhilePinned() =>
        Assert.False(ShouldHide(pinned: true, false, false, false, false, TimeSpan.FromHours(1)));

    [Theory]
    [InlineData(true, false, false, false)] // pointer on it (a missed MouseEnter)
    [InlineData(false, true, false, false)] // its menu is open
    [InlineData(false, false, true, false)] // a button pressed in it is still down (a drag)
    [InlineData(false, false, false, true)] // F6 brought the keys in
    public void SomethingHoldingItOpenKeepsIt(bool pointerIn, bool menuOpen, bool pressed, bool keyboard)
    {
        Assert.True(Holds(pointerIn, menuOpen, pressed, keyboard));
        Assert.False(ShouldHide(false, pointerIn, menuOpen, pressed, keyboard, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void NextCheckWaitsTheRestOfTheDelay()
    {
        Assert.Equal(Delay, NextCheck(false, false, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMilliseconds(500), NextCheck(false, false, TimeSpan.FromMilliseconds(1500)));
        Assert.True(NextCheck(false, false, Delay + Delay) > TimeSpan.Zero); // never a zero interval
    }

    [Fact]
    public void NextCheckRechecksWhileHeldAndStopsWhenPinned()
    {
        Assert.Equal(Recheck, NextCheck(false, true, TimeSpan.Zero));
        Assert.Null(NextCheck(true, false, TimeSpan.Zero));
    }

    [Fact]
    public void PinningMidCountdownStopsIt() =>
        Assert.Equal(PinChange.StopCountdown, OnPinChanged(pinned: true, shown: true));

    [Fact]
    public void UnpinningWhileShownStartsAFreshCountdown() =>
        // Nothing else would start it: the pointer is on the settings page, not leaving the panel.
        Assert.Equal(PinChange.StartCountdown, OnPinChanged(pinned: false, shown: true));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TogglingWhileHiddenDoesNothing(bool pinned) =>
        Assert.Equal(PinChange.Nothing, OnPinChanged(pinned, shown: false));
}
