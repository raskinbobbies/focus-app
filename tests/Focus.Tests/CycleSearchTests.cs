using FocusApp;
using Xunit;
using static FocusApp.CycleSession;

namespace Focus.Tests;

/// Alt+` held, then typing: the cycle turns into the search (2026-11-29, owner).
public class CycleSearchTests
{
    long _now = 1000;
    bool _alt = true;
    CycleSession Cycle(bool altUnknown = false, bool altStale = false) => new(altUnknown, () => _alt, () => _now, altStale);

    [Fact]
    public void TypingInTheCycleStartsTheSearchOnceAndAltsReleaseNoLongerSwitches()
    {
        var s = Cycle();
        Assert.True(s.Stepping);
        Assert.True(s.StartSearch(active: true, withAlt: true));
        Assert.True(s.Searching);
        Assert.True(s.AltHeld);
        Assert.False(s.StartSearch(active: true, withAlt: true)); // the next characters just go in the box
        Assert.False(s.AltUp());
        Assert.False(s.AltHeld);
        Assert.True(s.Searching);
        Assert.False(s.Closing);
    }

    [Fact]
    public void WithoutTypingAltsReleaseEndsTheCycle()
    {
        var s = Cycle();
        Assert.True(s.AltUp());
        s.BeginClose();
        Assert.False(s.AltUp()); // once
    }

    [Fact]
    public void AReleaseBehindTheKeyDoesNotLoseIt()
    {
        // Alt+` then "b", all let go before Focus handles the "b": it was sent as Alt+b, so it counts.
        var s = Cycle();
        _alt = false;
        Assert.True(s.StartSearch(active: true, withAlt: true));
        Assert.False(s.AltUp()); // the release comes after it
    }

    [Fact]
    public void NoSearchWithoutTheForegroundOrAnAltKeyOrWhileClosing()
    {
        var s = Cycle();
        Assert.False(s.StartSearch(active: false, withAlt: true));
        Assert.False(s.StartSearch(active: true, withAlt: false));
        s.BeginClose();
        Assert.False(s.StartSearch(active: true, withAlt: true));
        Assert.False(s.Searching);
    }

    [Fact]
    public void NoSearchWhileAltCantBeRead()
    {
        var s = Cycle(altUnknown: true);
        Assert.False(s.StartSearch(active: true, withAlt: true));
        Assert.Equal(Tick.Wait, s.OnTick()); // still a cycle, which ends as before
        _now += UnknownMs;
        Assert.Equal(Tick.TapFallback, s.OnTick());
    }

    [Fact]
    public void AnUnconfirmedAltOnlySearchesOnceItReadsDown()
    {
        _alt = false;
        var s = Cycle(altStale: true);
        Assert.False(s.StartSearch(active: true, withAlt: true));
        _now += QuickStaleMs;
        Assert.Equal(Tick.StaleFallback, s.OnTick()); // as a tap, as before

        s = Cycle(altStale: true);
        _alt = true;
        Assert.True(s.StartSearch(active: true, withAlt: true));
    }

    [Fact]
    public void TheTickNeverEndsTheSearchButNoticesAMissedKeyUp()
    {
        var s = Cycle();
        s.StartSearch(active: true, withAlt: true);
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.True(s.AltHeld);
        _alt = false;
        _now += 60_000;
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.False(s.AltHeld);
        _alt = true; // pressed again for something else: not the cycle's Alt
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.False(s.AltHeld);
    }

    [Fact]
    public void APressStepsTheSearchOnlyUntilAltIsLetGo()
    {
        var s = Cycle();
        s.StartSearch(active: true, withAlt: true);
        Assert.True(s.Stepping);
        Assert.True(s.Step());
        s.AltUp();
        Assert.False(s.Stepping); // the next Alt+` starts a new cycle
    }

    [Fact]
    public void OpenedAsTheSearchItIsNeverACycle()
    {
        var s = new CycleSession(false, () => _alt, () => _now, search: true);
        _alt = false;
        Assert.True(s.Searching);
        Assert.False(s.Stepping);
        Assert.False(s.AltHeld);
        Assert.False(s.AltUp());
        Assert.Equal(Tick.Wait, s.OnTick());
        Assert.False(s.StartSearch(active: true, withAlt: true));
        Assert.False(s.KeepsHook);
    }

    // ───── The hook's release waits behind queued keys: what comes first (review of #186) ─────

    [Fact]
    public void AReleaseBeforeAHotkeyIsHandledBeforeIt()
    {
        // Views A, B, C; a double tap during a stall: the first tap switches to B, the second back to A.
        // Stepping first would end on C.
        var s = Cycle();
        var n = s.ReleaseSeen(5000);
        Assert.True(s.ReleasePending);
        Assert.True(s.TakeReleaseBefore(5080));
        Assert.True(s.AltUp()); // switches, before the press starts a new cycle
        Assert.False(s.TakeRelease(n!.Value)); // its Input turn then does nothing
    }

    [Fact]
    public void AReleaseAfterAHotkeyWaitsSoThePressStillSteps()
    {
        // Held, ` pressed again and then let go, all during a stall: the press is part of that hold.
        var s = Cycle();
        var n = s.ReleaseSeen(5000);
        Assert.False(s.TakeReleaseBefore(4970));
        Assert.False(s.TakeReleaseBefore(5000)); // the same clock tick: the press was first
        Assert.True(s.Step());
        Assert.True(s.ReleasePending);
        Assert.True(s.TakeRelease(n!.Value));
        Assert.True(s.AltUp());
    }

    [Fact]
    public void TheMessageClockMayWrap()
    {
        var s = Cycle();
        s.ReleaseSeen(uint.MaxValue - 10);
        Assert.True(s.TakeReleaseBefore(20));
        s = Cycle();
        s.ReleaseSeen(20);
        Assert.False(s.TakeReleaseBefore(uint.MaxValue - 10));
        Assert.True(s.ReleasePending);
    }

    [Fact]
    public void AHotkeyWithNoReleaseWaitingJustSteps()
    {
        var s = Cycle();
        Assert.False(s.TakeReleaseBefore(5000));
        Assert.True(s.Step());
    }

    [Fact]
    public void AReleaseBeforeEscSwitchesAndEscDoesNotCancelIt()
    {
        var s = Cycle();
        s.ReleaseSeen(5000);
        Assert.True(s.TakeRelease()); // the hook's Esc asks first
        Assert.True(s.AltUp());
        Assert.True(s.BeginPick());
        Assert.False(s.BeginClose()); // nothing left for Esc to cancel
        Assert.False(s.TakeRelease()); // no release waiting: Esc alone would cancel
    }

    [Fact]
    public void AKeyBeforeTheReleaseStartsTheSearchAndTheReleaseOnlyEndsTheHold()
    {
        var s = Cycle();
        var n = s.ReleaseSeen(5000); // reported, but the typed key is still ahead of it in the queue
        _alt = false;
        Assert.True(s.StartSearch(active: true, withAlt: true));
        Assert.True(s.KeepsHook);
        Assert.True(s.TakeRelease(n!.Value));
        Assert.False(s.AltUp());
        Assert.False(s.AltHeld);
        Assert.False(s.KeepsHook);
        Assert.False(s.Closing);
    }

    [Fact]
    public void ALateLimitNeverEndsALaterHold()
    {
        var s = Cycle();
        var first = s.ReleaseSeen(5000)!.Value;
        Assert.True(s.TakeRelease(first)); // handled at its Input turn, but nothing switched (e.g. no foreground yet)
        Assert.False(s.TakeRelease(first)); // the limit fires: nothing waits

        var second = s.ReleaseSeen(5100)!.Value;
        Assert.NotEqual(first, second);
        Assert.False(s.TakeRelease(first)); // later still: it isn't the second one's
        Assert.True(s.ReleasePending);
        Assert.True(s.TakeRelease(second));
    }

    [Fact]
    public void ALimitEndsAReleaseWhoseTurnNeverCame()
    {
        var s = Cycle();
        var n = s.ReleaseSeen(5000)!.Value;
        Assert.Null(s.ReleaseSeen(5050)); // another key-up meanwhile doesn't restart the wait
        Assert.True(s.TakeRelease(n));
        Assert.True(s.AltUp());
    }

    [Fact]
    public void TheKeyUpMessageHandlesAWaitingReleaseToo()
    {
        var s = Cycle();
        var n = s.ReleaseSeen(5000)!.Value;
        Assert.True(s.AltUp());
        Assert.False(s.ReleasePending);
        Assert.False(s.TakeRelease(n));
    }

    [Fact]
    public void NothingWaitsOnceClosing()
    {
        var s = Cycle();
        var n = s.ReleaseSeen(5000)!.Value;
        s.BeginClose();
        Assert.False(s.TakeRelease(n));
        Assert.Null(s.ReleaseSeen(5100));
    }

    // ───── The Space that opened the search, still held ─────

    [Fact]
    public void TheOpeningSpaceTypesNothingUntilItsOwnKeyUp()
    {
        // Alt's or `'s key-up makes WPF report the held Space's next repeat as a new press (IsRepeat false).
        var s = Cycle();
        Assert.True(s.StartSearch(active: true, withAlt: true, space: true));
        Assert.True(s.SpaceHeld);
        s.Step(); // ` pressed with Alt and Space held
        s.AltUp();
        _alt = false;
        s.OnTick();
        Assert.True(s.SpaceHeld);
        s.SpaceUp();
        Assert.False(s.SpaceHeld); // the next Space types
    }

    [Fact]
    public void OnlyASpaceThatStartedTheSearchIsHeldBack()
    {
        var s = Cycle();
        Assert.False(s.StartSearch(active: false, withAlt: true, space: true));
        Assert.False(s.SpaceHeld);
        Assert.True(s.StartSearch(active: true, withAlt: true)); // a letter
        Assert.False(s.SpaceHeld);
        Assert.False(s.StartSearch(active: true, withAlt: true, space: true)); // already the search
        Assert.False(s.SpaceHeld);
    }

    // ───── Ctrl+Alt+Space while a pick runs (it is ignored while InPick) ─────

    [Fact]
    public void APickStaysInPickPastStuckUntilItEndsOrIsForcedClosed()
    {
        var s = Cycle();
        s.BeginPick();
        _now += StuckMs;
        Assert.True(s.Stuck); // Alt+` may replace it
        Assert.True(s.InPick); // Ctrl+Alt+Space still may not
        s.EndPick();
        Assert.False(s.InPick);

        s = Cycle();
        s.BeginPick();
        s.MarkClosed(); // Alt+` closed a hung one (ForceClose)
        Assert.False(s.InPick);
    }

    // ───── How long the keyboard hook stays ─────

    [Fact]
    public void TheHookStaysWhileAltIsHeldAndGoesWhenItIsLetGo()
    {
        var s = Cycle();
        Assert.True(s.KeepsHook);
        s.StartSearch(active: true, withAlt: true);
        Assert.True(s.KeepsHook); // Esc with Alt still held is Focus's
        s.AltUp();
        Assert.False(s.KeepsHook);
    }

    [Fact]
    public void AMissedKeyUpDropsTheHookAtTheNextTick()
    {
        var s = Cycle();
        s.StartSearch(active: true, withAlt: true);
        s.OnTick();
        Assert.True(s.KeepsHook);
        _alt = false;
        s.OnTick();
        Assert.False(s.KeepsHook);
    }

    [Fact]
    public void TheHookGoesOnEveryWayOfClosing()
    {
        var s = Cycle();
        s.BeginClose(); // Esc, a click outside
        Assert.False(s.KeepsHook);

        s = Cycle();
        s.StartSearch(active: true, withAlt: true);
        s.BeginPick(); // Enter or a click, Alt still held
        Assert.False(s.KeepsHook);

        s = Cycle();
        s.MarkClosed();
        Assert.False(s.KeepsHook);
    }
}

public class SearchKeysTests
{
    static string? Typed(int n, string buffer, bool cycleKey = false, bool ctrl = false, bool win = false) =>
        SearchKeys.Typed(cycleKey, ctrl, win, n, buffer);

    [Theory]
    [InlineData("a")]
    [InlineData("É")]
    [InlineData("7")]
    [InlineData(" ")]
    [InlineData("`")] // on a key other than the cycle key
    public void PrintableCharactersType(string text) => Assert.Equal(text, Typed(text.Length, text));

    [Fact]
    public void ALigatureOrSurrogatePairTypesWholeAndOnlyWhatWasReturned()
    {
        Assert.Equal("لا", Typed(2, "لا"));
        Assert.Equal("a", Typed(1, "ab"));
        Assert.Equal("a", Typed(3, "a"));
    }

    [Fact]
    public void DeadKeysAndKeysWithoutACharacterTypeNothing()
    {
        Assert.Null(Typed(-1, "^"));
        Assert.Null(Typed(0, ""));
        Assert.Null(Typed(1, ""));
    }

    [Theory]
    [InlineData("\b")]
    [InlineData("\t")]
    [InlineData("\r")]
    [InlineData("\u001b")]
    [InlineData("\u007f")]
    public void ControlCharactersTypeNothing(string text) => Assert.Null(Typed(text.Length, text));

    [Fact]
    public void TheCycleKeyAndCtrlAltGrOrWinCombinationsTypeNothing()
    {
        Assert.Null(Typed(1, "`", cycleKey: true));
        Assert.Null(Typed(1, "a", ctrl: true)); // AltGr is Ctrl+Alt
        Assert.Null(Typed(1, "a", win: true));
    }
}
