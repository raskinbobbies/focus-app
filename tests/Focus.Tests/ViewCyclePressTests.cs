using FocusApp;
using Xunit;
using static FocusApp.ViewCyclePress;

namespace Focus.Tests;

public class ViewCyclePressTests
{
    const uint Self = 100, Other = 200;

    [Fact]
    public void ElevatedWindowInFrontHidesAlt() => Assert.False(AltReadable(Other, Self, fgOutranksFocus: true));

    [Fact]
    public void UnknownLevelCountsAsHidden() => Assert.False(AltReadable(Other, Self, fgOutranksFocus: null));

    [Fact]
    public void OrdinaryAppFocusOrNoWindowIsReadable()
    {
        Assert.True(AltReadable(Other, Self, fgOutranksFocus: false));
        Assert.True(AltReadable(Self, Self, fgOutranksFocus: null));
        Assert.True(AltReadable(0, Self, fgOutranksFocus: null));
    }

    [Fact]
    public void NoViewsDoesNothing() => Assert.Equal(PressAction.Nothing, Decide(0, AltAt.Down));

    [Fact]
    public void OneViewSwitchesAtOnceUnlessAltReadsDown()
    {
        Assert.Equal(PressAction.SwitchAtOnce, Decide(1, AltAt.Unknown));
        Assert.Equal(PressAction.SwitchAtOnce, Decide(1, AltAt.Unconfirmed));
        Assert.Equal(PressAction.SwitchAtOnce, Decide(1, AltAt.Up));
        Assert.Equal(PressAction.OpenSwitcher, Decide(1, AltAt.Down)); // holding Alt and typing searches
    }

    [Fact]
    public void TapOverBeforeTheHotkeyRanSwitchesAtOnce() =>
        Assert.Equal(PressAction.SwitchAtOnce, Decide(3, AltAtPress(readable: true, asyncDown: false, stale: false)));

    [Fact]
    public void AltHeldOpensTheSwitcher() =>
        Assert.Equal(PressAction.OpenSwitcher, Decide(3, AltAtPress(readable: true, asyncDown: true, stale: false)));

    [Fact]
    public void AltUnreadableOpensTheSwitcherEvenIfItReadsUp()
    {
        // The owner's bug: over an elevated tab Alt read as up, so the press switched blind (or to the
        // view already in front) and no switcher ever opened.
        Assert.Equal(AltAt.Unknown, AltAtPress(readable: false, asyncDown: false, stale: false));
        Assert.Equal(PressAction.OpenSwitcher, Decide(3, AltAt.Unknown));
    }

    [Fact]
    public void AnUpReadAfterAnElevatedWindowHadTheKeyboardCountsAsHeld()
    {
        // Build 27m: Alt went down over ExitLag, then every Alt+` over T3 Code read "Alt up" and switched
        // at once to the view already showing, 7 times in 2 s. The hotkey itself says Alt is down.
        Assert.Equal(AltAt.Unconfirmed, AltAtPress(readable: true, asyncDown: false, stale: true));
        Assert.Equal(PressAction.OpenSwitcher, Decide(3, AltAt.Unconfirmed));
        Assert.Equal(AltAt.Down, AltAtPress(readable: true, asyncDown: true, stale: true));
    }
}

public class AltSyncTests
{
    [Fact]
    public void AnElevatedForegroundMakesAnUpReadingUntrustedUntilAltIsSeen()
    {
        var a = new AltSync();
        Assert.False(a.Stale);
        a.Foreground(hidesKeys: false);
        Assert.False(a.Stale); // an ordinary app: Focus sees every Alt event
        a.Foreground(hidesKeys: true); // ExitLag
        Assert.True(a.Stale);
        a.Foreground(hidesKeys: false); // back to T3 Code with Alt still held: still untrusted
        Assert.False(a.Read(false));
        Assert.True(a.Stale);
        Assert.True(a.Read(true)); // Alt pressed again where Focus sees it
        Assert.False(a.Stale);
    }

    [Fact]
    public void StaleCarriesOverBetweenPressesUntilAltReadsDown()
    {
        // Each Alt+` reads Alt at the press: an up reading never clears it, so the next switcher opens
        // stale too (and keeps its list hidden on a tap).
        var a = new AltSync();
        a.Foreground(hidesKeys: true);
        for (var press = 0; press < 3; press++)
        {
            Assert.False(a.Read(false));
            Assert.True(a.Stale);
            Assert.Equal(AltAt.Unconfirmed, AltAtPress(readable: true, asyncDown: false, stale: a.Stale));
        }
        Assert.True(a.Read(true));
        Assert.False(a.Stale);
        Assert.Equal(AltAt.Up, AltAtPress(readable: true, asyncDown: a.Read(false), stale: a.Stale));
    }

    [Fact]
    public void TheHooksAltKeyUpMakesItTrustedAgain()
    {
        var a = new AltSync();
        a.Foreground(hidesKeys: true);
        a.KeySeen();
        Assert.False(a.Stale);
    }
}

public class HostInChainTests
{
    static readonly IntPtr T3 = 0xA0A0D16, Brave = 0x2DB1496, ExitLag = 0x105D8, Main = 0xF09D8, Popped = 0x32194A, Dialog = 0x777;
    static readonly (IntPtr, string)[] Hosts = [(Popped, "Maple"), (Main, "AI")];

    [Fact]
    public void AnOwnedOrdinaryWindowMapsToItsViewByItsOwner()
    {
        // Build 27m: GA_ROOTOWNER gave T3 Code itself (it isn't WS_POPUP), so "in front: no view".
        Assert.Equal("AI", ViewCyclePress.HostInChain([T3, Main, T3], Hosts));
        Assert.Equal("Maple", ViewCyclePress.HostInChain([Brave, Popped, Brave], Hosts));
        Assert.Equal("Maple", ViewCyclePress.HostInChain([ExitLag, Popped, Popped], Hosts));
    }

    [Fact]
    public void ADialogOfAnAttachedWindowMapsToTheNearestViewWindow() =>
        Assert.Equal("AI", ViewCyclePress.HostInChain([Dialog, T3, Main], Hosts));

    [Fact]
    public void TheViewWindowItselfAndAnOutsideApp()
    {
        Assert.Equal("Maple", ViewCyclePress.HostInChain([Popped, Popped], Hosts));
        Assert.Null(ViewCyclePress.HostInChain([(IntPtr)0x999, (IntPtr)0x999], Hosts));
        Assert.Null(ViewCyclePress.HostInChain([IntPtr.Zero], [(IntPtr.Zero, "none")]));
    }
}

public class FirstPickTests
{
    static readonly string[] Order = ["ExitLag", "Brave", "Mail"];

    [Fact]
    public void AnOutsideAppInFrontKeepsTheLastViewBehindIt() =>
        // The review's regression: Notepad covers the window, so no view is in front but ExitLag
        // (behind Notepad) still counts as showing. The tap must bring ExitLag back.
        Assert.Equal(0, ViewCyclePress.FirstPick(Order, 0, null, keyboardIsFocus: false, v => v == "ExitLag"));

    [Fact]
    public void AnOutsideAppInFrontKeepsAPoppedOutView() =>
        Assert.Equal(0, ViewCyclePress.FirstPick(Order, 0, null, keyboardIsFocus: false, v => v is "ExitLag" or "Brave"));

    [Fact]
    public void FocusKeyboardWindowUnrecognisedSkipsToTheNextHiddenView() =>
        // After a switch the keyboard stayed on a hidden or Focus-owned window, so ExitLag's view
        // (showing) wasn't seen in front; picking it would change nothing.
        Assert.Equal(1, ViewCyclePress.FirstPick(Order, 0, null, keyboardIsFocus: true, v => v == "ExitLag"));

    [Fact]
    public void FocusKeyboardSkipsEveryShowingView() =>
        Assert.Equal(2, ViewCyclePress.FirstPick(Order, 0, null, keyboardIsFocus: true, v => v is "ExitLag" or "Brave"));

    [Fact]
    public void AViewRecognisedInFrontNeverSkips() =>
        Assert.Equal(0, ViewCyclePress.FirstPick(Order, 0, "Brave", keyboardIsFocus: true, v => v is "ExitLag" or "Brave"));

    [Fact]
    public void AHiddenViewIsKept() => Assert.Equal(1, ViewCyclePress.FirstPick(Order, 1, null, keyboardIsFocus: true, v => v == "ExitLag"));

    [Fact]
    public void AllShowingKeepsStart() => Assert.Equal(0, ViewCyclePress.FirstPick(Order, 0, null, keyboardIsFocus: true, _ => true));

    [Fact]
    public void NothingToOffer() => Assert.Equal(-1, ViewCyclePress.FirstPick(Array.Empty<string>(), -1, null, keyboardIsFocus: true, _ => false));

    [Fact]
    public void AHiddenKeyboardWindowIsFocus() => Assert.True(ViewCyclePress.KeyboardIsFocus(false, [42u], 7));

    [Fact]
    public void AWindowOwnedByAFocusViewIsFocus() =>
        // A helper-held elevated window (pid 42) whose owner is a Focus view window (pid 7).
        Assert.True(ViewCyclePress.KeyboardIsFocus(true, [42u, 7u], 7));

    [Fact]
    public void AVisibleOutsideAppIsNotFocus() => Assert.False(ViewCyclePress.KeyboardIsFocus(true, [42u], 7));
}
