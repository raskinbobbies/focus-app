using FocusApp;
using Xunit;
using static FocusApp.CycleSession;

namespace Focus.Tests;

public class CycleSessionTests
{
    long _now = 1000;
    bool _alt = true;
    CycleSession New(bool altUnknown) => new(altUnknown, () => _alt, () => _now);

    [Fact]
    public void UnreadableAltWithNoForegroundSwitchesAsATapAfterUnknownMs()
    {
        var s = New(altUnknown: true);
        _alt = false; // what Windows reports over an elevated window, held or not
        _now += UnknownMs - 1;
        Assert.Equal(Tick.Wait, s.OnTick());
        _now += 1;
        Assert.Equal(Tick.TapFallback, s.OnTick());
        Assert.False(s.AltUnknown);
    }

    [Fact]
    public void AnotherPressRestartsTheUnknownClock()
    {
        // Finding 2: Alt held over ExitLag, ` tapped slowly. The 1 s counted from opening switched while Alt was held.
        var s = New(altUnknown: true);
        _now += 800;
        Assert.True(s.Step());
        _now += 400; // 1200 ms after opening, 400 after the press
        Assert.Equal(Tick.Wait, s.OnTick());
        _now += UnknownMs - 400;
        Assert.Equal(Tick.TapFallback, s.OnTick());
    }

    [Fact]
    public void GettingTheForegroundReadsAlt()
    {
        var s = New(altUnknown: true);
        Assert.True(s.Activated()); // held: carry on
        Assert.Null(s.Activated()); // once only
        _alt = false;
        Assert.Equal(Tick.Released, s.OnTick());

        // Opened over an elevated window: an up read once the switcher has the foreground may be an Alt
        // still held from there (Windows hid its key-down), so it isn't a tap: the hook's key-up or
        // StaleMs decide.
        var tap = New(altUnknown: true);
        Assert.True(tap.Activated());
        Assert.True(tap.AltStale);
        Assert.False(tap.ReadsLetGo);
    }

    [Fact]
    public void AnUnconfirmedAltWaitsForTheKeyUpThenFallsBackAfterStaleMs()
    {
        _alt = false; // Alt held since ExitLag had the keyboard: reads up
        var s = new CycleSession(false, () => _alt, () => _now, altStale: true);
        Assert.False(s.ReadsLetGo);
        s.MarkShown(); // the list is up (a second press): the long fallback
        _now += StaleMs - 1;
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.True(s.Step()); // another press: Alt is down, the clock starts again
        _now += StaleMs - 1;
        Assert.Equal(Tick.Wait, s.OnTick());
        _now += 1;
        Assert.Equal(Tick.StaleFallback, s.OnTick());
    }

    [Fact]
    public void AnUnconfirmedAltBecomesLiveOnceItReadsDown()
    {
        _alt = false;
        var s = new CycleSession(false, () => _alt, () => _now, altStale: true);
        _alt = true; // pressed again where Focus sees it
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.False(s.AltStale);
        _alt = false;
        Assert.Equal(Tick.Released, s.OnTick());
    }

    [Fact]
    public void AQuickTapOverAnElevatedWindowDoesntShowTheListAndSwitchesAtTheShortFallback()
    {
        // PR #123 review: Alt let go before the switcher got the foreground, so the hook never saw the
        // key-up. The list showed at RevealMs and stayed up until StaleMs.
        var s = New(altUnknown: true);
        _alt = false;
        _now += 30;
        Assert.True(s.Activated()); // stale: counts as held
        Assert.True(s.AltStale);
        Assert.False(s.RevealOnTimer); // the reveal timer leaves the list hidden
        Assert.Equal(QuickStaleMs, s.StaleLimitMs);
        _now = s.OpenedAt + QuickStaleMs - 1;
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.False(s.RevealOnTimer);
        _now += 1;
        Assert.Equal(Tick.StaleFallback, s.OnTick());
        Assert.False(s.Shown);
    }

    [Fact]
    public void ASecondPressWhileStaleShowsTheListAndTheLongFallbackApplies()
    {
        // Alt held over ExitLag, ` tapped again: the press proves Alt is down.
        _alt = false;
        var s = new CycleSession(false, () => _alt, () => _now, altStale: true);
        _now += 200;
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.True(s.Step()); // QuickSwitcher.Step reveals the list
        s.MarkShown();
        Assert.True(s.AltStale); // the press doesn't make the reading live
        Assert.Equal(StaleMs, s.StaleLimitMs);
        _now += QuickStaleMs;
        Assert.Equal(Tick.Wait, s.OnTick()); // past the short fallback: still cycling
        _now += StaleMs - QuickStaleMs - 1;
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.True(s.Step()); // a third press: the clock starts again
        _now += StaleMs - 1;
        Assert.Equal(Tick.Wait, s.OnTick());
        _now += 1;
        Assert.Equal(Tick.StaleFallback, s.OnTick());
    }

    [Fact]
    public void TheStaleFlagCarriesOverBetweenPressesAndClearsWhenAltReadsDown()
    {
        _alt = false;
        var s = new CycleSession(false, () => _alt, () => _now, altStale: true);
        for (var i = 0; i < 3; i++)
        {
            _now += 100;
            Assert.True(s.Step());
            Assert.Equal(Tick.Wait, s.OnTick());
            Assert.True(s.AltStale);
            Assert.False(s.RevealOnTimer);
            Assert.False(s.ReadsLetGo);
        }
        _alt = true; // autorepeat, or Alt pressed where Focus sees it
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.False(s.AltStale);
        Assert.True(s.RevealOnTimer); // now the timer may show the list
        _alt = false;
        Assert.True(s.ReadsLetGo);
        Assert.Equal(Tick.Released, s.OnTick());
    }

    [Fact]
    public void ReadableAltIsReadAtOnce()
    {
        var s = New(altUnknown: false);
        Assert.False(s.ReadsLetGo);
        Assert.True(s.RevealOnTimer);
        Assert.Null(s.Activated());
        _alt = false;
        Assert.True(s.ReadsLetGo);
        Assert.Equal(Tick.Released, s.OnTick());
    }

    [Fact]
    public void ASwitcherRunningAPickIsNotStuckUntilStuckMs()
    {
        // Finding 3: a hotkey handled in a nested pump during Pick must not force-close it mid-switch.
        var s = New(altUnknown: false);
        Assert.False(s.Stuck);
        Assert.True(s.BeginPick());
        Assert.True(s.Closing);
        _now += StuckMs - 1;
        Assert.False(s.Stuck);
        _now += 1;
        Assert.True(s.Stuck); // a pick that hangs
    }

    [Fact]
    public void ASwitcherThatFinishedItsPickButDidntCloseIsStuck()
    {
        var s = New(altUnknown: false);
        s.BeginPick();
        s.EndPick();
        Assert.True(s.Stuck);
    }

    [Fact]
    public void ClosingEndsEverything()
    {
        var s = New(altUnknown: true);
        Assert.True(s.BeginClose());
        Assert.False(s.BeginClose());
        Assert.False(s.BeginPick());
        Assert.False(s.Step());
        _now += 5000;
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.Null(s.Activated());
        Assert.True(s.Stuck);
    }
}
