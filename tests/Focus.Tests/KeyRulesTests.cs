using FocusApp;
using Xunit;

namespace Focus.Tests;

public class KeyRulesTests
{
    // ───── Esc while the Alt+` switcher or the view overlay's list is open ─────

    [Fact]
    public void PlainEscClosesBoth()
    {
        Assert.False(ViewCycle.EscPassesOn(false, false, false, false, switcher: false));
        Assert.False(ViewCycle.EscPassesOn(false, false, false, alt: true, switcher: true)); // Alt+` then Esc
    }

    [Fact]
    public void CtrlOrWinEscGoesOnToWindows()
    {
        foreach (var switcher in new[] { false, true })
        {
            Assert.True(ViewCycle.EscPassesOn(ctrl: true, shift: true, false, false, switcher)); // Task Manager
            Assert.True(ViewCycle.EscPassesOn(ctrl: true, false, false, false, switcher)); // Start
            Assert.True(ViewCycle.EscPassesOn(false, false, win: true, false, switcher));
        }
    }

    [Fact]
    public void InTheSearchOnlyEscWithAltIsSwallowed()
    {
        Assert.False(ViewCycle.EscPassesOn(false, false, false, alt: true, switcher: true, search: true)); // Windows' Alt+Esc
        Assert.False(ViewCycle.EscPassesOn(false, shift: true, false, alt: true, switcher: true, search: true));
        Assert.True(ViewCycle.EscPassesOn(false, false, false, alt: false, switcher: true, search: true)); // the box gets it
        Assert.True(ViewCycle.EscPassesOn(ctrl: true, shift: true, false, alt: true, switcher: true, search: true));
    }

    [Fact]
    public void ShiftAndAltPassOnlyForTheOverlayList()
    {
        Assert.True(ViewCycle.EscPassesOn(false, shift: true, false, false, switcher: false));
        Assert.True(ViewCycle.EscPassesOn(false, false, false, alt: true, switcher: false));
        // Alt+Shift+` goes back: Esc there still closes the switcher (Windows would send a window back).
        Assert.False(ViewCycle.EscPassesOn(false, shift: true, false, alt: true, switcher: true));
    }

    // ───── Ctrl+Alt+digit after a keyboard layout change ─────

    [Fact]
    public void AStartTakesEveryDigitAltGrDoesNotType()
    {
        var (giveUp, take) = HotkeyDigits.Plan(new HashSet<uint>(), d => d is 7 or 8);
        Assert.Empty(giveUp);
        Assert.Equal(new uint[] { 0, 1, 2, 3, 4, 5, 6, 9 }, take);
    }

    [Fact]
    public void ALayoutAddedGivesUpTheDigitsItTypesAndOneRemovedTakesThemBack()
    {
        var taken = new HashSet<uint> { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        var (giveUp, take) = HotkeyDigits.Plan(taken, d => d is 2 or 7); // e.g. Polish added
        Assert.Equal(new uint[] { 2, 7 }, giveUp);
        Assert.Empty(take);
        taken.ExceptWith(giveUp);
        (giveUp, take) = HotkeyDigits.Plan(taken, _ => false); // removed again
        Assert.Empty(giveUp);
        Assert.Equal(new uint[] { 2, 7 }, take);
    }

    [Fact]
    public void SpaceAndGArePlannedByTheirKeysLikeTheDigits()
    {
        const uint Space = 0x20, G = 0x47;
        var (giveUp, take) = HotkeyDigits.Plan([Space, G], new HashSet<uint> { Space }, k => k == Space);
        Assert.Equal([Space], giveUp);
        Assert.Equal([G], take);
    }

    [Fact]
    public void AltGrSpaceBlocksTheSearchKeyOnlyWhenItTypesMoreThanAPlainSpace()
    {
        const uint Space = 0x20, G = 0x47;
        string Nbsp = ((char)0x00A0).ToString(), Nnbsp = ((char)0x202F).ToString(); // spelled out: invisible in a diff
        Assert.False(HotkeyDigits.Blocks(Space, null));
        Assert.False(HotkeyDigits.Blocks(Space, " "));      // a layout without AltGr: Ctrl+Alt+Space stays Focus's
        Assert.True(HotkeyDigits.Blocks(Space, Nbsp));  // no-break space (Canadian Multilingual, BÉPO)
        Assert.True(HotkeyDigits.Blocks(Space, Nnbsp));  // narrow no-break space (Neo2)
        Assert.True(HotkeyDigits.Blocks(Space, "dead key"));
        Assert.True(HotkeyDigits.Blocks(G, " "));           // only Space has the plain-space exception
        Assert.True(HotkeyDigits.Blocks(G, "]"));           // Hungarian AltGr+G
        Assert.False(HotkeyDigits.Blocks(G, null));
    }

    // ───── Every hotkey given up over a Hands off, unknown or full-screen app (owner, 2026-12-07) ─────

    [Fact]
    public void HotkeysGoQuietOverHandsOffOrUnknownAppsWithoutAskingAboutFullScreen()
    {
        bool Asked() => throw new InvalidOperationException("a Hands off window must not be looked at");
        Assert.True(HotkeyGate.Quiet(noWindow: false, own: false, held: false, ZSeen.Listed, Asked));
        Assert.True(HotkeyGate.Quiet(noWindow: false, own: false, held: false, ZSeen.Unknown, Asked));
        Assert.True(HotkeyGate.Quiet(noWindow: false, own: false, held: false, null, Asked));
        Assert.True(HotkeyGate.Quiet(noWindow: false, own: false, held: true, ZSeen.Listed, Asked)); // held or not
        Assert.Contains("Hands off", HotkeyGate.Why(false, false, ZSeen.Listed));
    }

    [Fact]
    public void HotkeysGoQuietOverAFullScreenAppOnly()
    {
        Assert.True(HotkeyGate.Quiet(noWindow: false, own: false, held: false, ZSeen.Fine, () => true));
        Assert.False(HotkeyGate.Quiet(noWindow: false, own: false, held: false, ZSeen.Fine, () => false));
    }

    [Fact]
    public void AWindowAViewHoldsIsNeverTakenForAFullScreenGame()
    {
        bool Asked() => throw new InvalidOperationException("a held window isn't asked about full screen");
        Assert.False(HotkeyGate.Quiet(noWindow: false, own: false, held: true, ZSeen.Fine, Asked));        // Brave, a YouTube video full screen
        Assert.False(HotkeyGate.Quiet(noWindow: false, own: false, held: true, ZSeen.HeldUnknown, Asked));
        Assert.Contains("full-screen", HotkeyGate.Why(false, false, ZSeen.Fine));
    }

    [Fact]
    public void HotkeysStayWithNoWindowOrFocusInFront()
    {
        bool Asked() => throw new InvalidOperationException("not asked for Focus's own window or none");
        Assert.False(HotkeyGate.Quiet(noWindow: true, own: false, held: false, null, Asked));
        Assert.False(HotkeyGate.Quiet(noWindow: false, own: true, held: false, ZSeen.Listed, Asked));
    }

    [Fact]
    public void EveryHotkeyIsGatedAndAPressIsCheckedAgain()
    {
        var code = SourceText.Read("Hotkeys.cs");
        Assert.Contains("HotkeyGate.Quiet(fg == IntPtr.Zero, own, held, seen, () => ViewOverlay.FullScreenInFront(fg))", code);
        Assert.Contains("var held = heldPid != 0 && heldPid == pid;", code);
        // The shell's full-screen notice (both ways) makes the hotkeys look again (review-297 M1).
        Assert.Contains("ShellFullScreen?.Invoke();", SourceText.Body(SourceText.Read("ViewOverlay.xaml.cs"), "IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)"));
        Assert.Contains("ViewOverlay.ShellFullScreen += HotkeysCheckSoon;", SourceText.Read("ViewManager.GettingAround.cs"));
        Assert.Contains("SetOverviewKey(!quiet && OverviewKeys.WantHotkey(", code);
        Assert.Contains("if (quiet) { DropCycle(); return; }", code);
        Assert.Contains("if (!StillWanted(id)) return IntPtr.Zero;", code);
        // The full-screen test reads nothing of a Hands off window, not even its monitor.
        var overlay = SourceText.Body(SourceText.Read("ViewOverlay.xaml.cs"), "public static bool FullScreenInFront(IntPtr fg)");
        Assert.True(overlay.IndexOf("HandsOff.WindowOrUnknown(fg)") < overlay.IndexOf("MonitorFromWindow"));
    }

    [Fact]
    public void NothingChangesWhenTheLayoutsTypeTheSame()
    {
        var (giveUp, take) = HotkeyDigits.Plan(new HashSet<uint> { 0, 1, 2, 3, 4, 5, 6, 9 }, d => d is 7 or 8);
        Assert.Empty(giveUp);
        Assert.Empty(take);
    }
}
