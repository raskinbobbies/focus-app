using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Decision 18: no read may ever get a window that may not be asked. Every callback below goes through Ask, which
/// fails the test for one.
public class AskRulesTests
{
    const uint Self = 1, Pid = 50;
    static readonly IntPtr View = 1, App = 2, Dialog = 3, Other = 4, Game = 5, NoName = 6, HeldNoName = 7, Child = 8, Gone = 9, FocusWindow = 10;

    static ZSeen? Seen(IntPtr h) =>
        h == Gone ? null : h == Game ? ZSeen.Listed : h == NoName ? ZSeen.Unknown : h == HeldNoName ? ZSeen.HeldUnknown : ZSeen.Fine;

    static IntPtr Ask(IntPtr h)
    {
        Assert.True(h != IntPtr.Zero && h != Game && h != NoName && h != Gone, $"asked window {h}");
        return h;
    }

    /// OwnsForeground: View is the view window, and App (a tab's window) and Dialog are owned by it in turn. A tab's
    /// handle can be reused, so mine isn't asked about a blocked window either.
    [Theory]
    [InlineData(1, true)] // View
    [InlineData(3, true)] // Dialog
    [InlineData(7, true)] // HeldNoName: held, with its saved pid
    [InlineData(4, false)] // Other
    [InlineData(0, false)] // no window
    [InlineData(5, false)] // Game
    [InlineData(9, false)] // Gone
    [InlineData(6, null)] // NoName: it may be the view's
    [InlineData(11, null)] // owned by NoName
    [InlineData(12, false)] // owned by Game
    [InlineData(13, true)] // owned by App, which is owned by NoName here: App is enough
    public void AnOwnerChainIsOnlyOursThroughCheckedWindows(int fg, bool? ours)
    {
        IntPtr OwnerOf(IntPtr h) => (int)Ask(h) switch { 3 => App, 11 => NoName, 12 => Game, 13 => App, 2 => fg == 13 ? NoName : View, _ => 0 };
        Assert.Equal(ours, OwnerChain.Owns(fg, h => Ask(h) is var x && (x == View || x == App || x == HeldNoName || x == Game || x == NoName),
            OwnerOf, Seen));
    }

    [Theory]
    [InlineData("game.exe", 0u, false)]
    [InlineData("game.exe", Pid, false)] // listed wins, held or not
    [InlineData(null, 0u, false)]
    [InlineData(null, Pid, true)]
    [InlineData(null, 51u, false)] // held with another pid: the handle was reused
    [InlineData("notepad.exe", 0u, true)]
    [InlineData("notepad.exe", 51u, true)]
    public void OnlyOrdinaryAndStillHeldWindowsMayBeAsked(string? exe, uint heldPid, bool may) =>
        Assert.Equal(may, AskRules.MayAsk(ZRules.Seen(new HandsOffList(["game.exe"]), exe, Pid, heldPid)));

    [Fact]
    public void AGoneWindowIsNotAsked() => Assert.False(AskRules.MayAsk(null));

    // ── Owner chains ──

    static IntPtr OwnerIn(IntPtr[] chain, IntPtr h) =>
        Array.IndexOf(chain, Ask(h)) is var i && i + 1 < chain.Length ? chain[i + 1] : IntPtr.Zero;

    static OwnerChain.Chain Chain(params IntPtr[] chain) => OwnerChain.Checked(chain[0], h => OwnerIn(chain, h), Seen);

    static string? Host(OwnerChain.Chain c) => ViewCyclePress.HostInChain(c.Windows, [(View, "view")]);

    [Fact]
    public void AnOrdinaryChainReachesItsView()
    {
        Assert.Equal("view", Host(Chain(View)));
        Assert.Equal("view", Host(Chain(App, View)));
        Assert.Equal("view", Host(Chain(Dialog, App, View)));
        Assert.Equal("view", Host(Chain(HeldNoName, View)));
        Assert.Null(Chain(Dialog, App, View).Stopped);
    }

    [Fact]
    public void AHandsOffWindowInFrontIsNotAskedForItsOwner()
    {
        foreach (var (h, why) in new[] { (Game, ZSeen.Listed), (NoName, ZSeen.Unknown) })
        {
            var c = Chain(h, View);
            Assert.Empty(c.Windows);
            Assert.Equal(why, c.Stopped);
            Assert.Null(Host(c));
        }
    }

    [Fact]
    public void AChainStopsAtAHandsOffOwnerPartway()
    {
        foreach (var (h, why) in new[] { (Game, ZSeen.Listed), (NoName, ZSeen.Unknown) })
        {
            var c = Chain(Dialog, App, h, View);
            Assert.Equal([Dialog, App], c.Windows);
            Assert.Equal(why, c.Stopped);
            Assert.Null(Host(c));
        }
    }

    [Fact]
    public void AGoneOrMissingWindowEndsTheChain()
    {
        Assert.Equal([App], Chain(App, Gone, View).Windows);
        Assert.Null(Chain(App, Gone, View).Stopped);
        Assert.Empty(OwnerChain.Checked(IntPtr.Zero, Ask, Seen).Windows);
    }

    [Fact]
    public void LoopingAndVeryLongChainsStop()
    {
        Assert.Equal(OwnerChain.CheckedMax, OwnerChain.Checked(App, h => Ask(h) == App ? Dialog : App, Seen).Windows.Count);
        Assert.Equal(OwnerChain.CheckedMax, OwnerChain.Checked(100, h => Ask(h) + 1, Seen).Windows.Count);
        Assert.Equal(12, OwnerChain.Checked(100, h => Ask(h) < 111 ? h + 1 : 0, Seen).Windows.Count); // past Walk's 8
    }

    // ── In front (a Brave tab move) ──

    /// Is h in front, with chain[0] the foreground window and each window owned by the next?
    static bool InFront(IntPtr h, params IntPtr[] chain) => OwnerChain.InFront(h, chain[0], x => OwnerIn(chain, x), Seen);

    [Fact]
    public void AWindowIsInFrontItselfOrThroughOneItOwns()
    {
        Assert.True(InFront(App, App));
        Assert.True(InFront(App, Dialog, App));
        Assert.True(InFront(App, Dialog, HeldNoName, App, View));
        Assert.False(InFront(App, Dialog));
        Assert.False(InFront(App, Dialog, Other, View));
        Assert.False(InFront(App, IntPtr.Zero)); // nothing is in front
        // The same handle asks nothing, not even the Hands off list.
        Assert.True(OwnerChain.InFront(App, App, _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void AnUnknownWindowInFrontOrUpTheChainMayHideTheWindowSoItCountsAsInFront()
    {
        // OwnerIn fails the test if NoName is asked for its owner.
        Assert.True(InFront(App, NoName));
        Assert.True(InFront(App, NoName, App));
        Assert.True(InFront(App, Dialog, NoName));
        Assert.True(InFront(App, Dialog, Other, NoName, App));
    }

    [Fact]
    public void AListedOrGoneWindowStopsTheLookAndAddsNothing()
    {
        // OwnerIn fails the test if h is asked for its owner.
        foreach (var h in new[] { Game, Gone })
        {
            Assert.False(InFront(App, h));
            Assert.False(InFront(App, h, App)); // App isn't reached
            Assert.False(InFront(App, Dialog, h, App));
            Assert.False(InFront(App, h, NoName)); // nor is the unknown one
            Assert.True(InFront(App, Dialog, App, h)); // reached before it stops
        }
    }

    [Fact]
    public void AChainCutAtTheLimitCountsAsEnded() // Checked doesn't say it was cut
    {
        Assert.Null(OwnerChain.Checked(100, h => h + 1, Seen).Stopped);
        Assert.True(OwnerChain.InFront(100 + OwnerChain.CheckedMax - 1, 100, h => h + 1, Seen));
        Assert.False(OwnerChain.InFront(100 + OwnerChain.CheckedMax, 100, h => h + 1, Seen));
    }

    // ── Keyboard and Alt+` ──

    [Fact]
    public void AHandsOffWindowsThreadIsNotUsedAndAnOrdinaryOnesIsAgainAfterwards()
    {
        Assert.Equal(AskRules.Layout.Front, AskRules.LayoutFrom(7, false, ZSeen.Fine));
        Assert.Equal(AskRules.Layout.Shared, AskRules.LayoutFrom(7, false, ZSeen.Listed));
        Assert.Equal(AskRules.Layout.Shared, AskRules.LayoutFrom(7, false, ZSeen.Unknown));
        Assert.Equal(AskRules.Layout.Front, AskRules.LayoutFrom(7, false, ZSeen.HeldUnknown));
        Assert.Equal(AskRules.Layout.Front, AskRules.LayoutFrom(7, false, ZSeen.Fine));
        Assert.Equal(AskRules.Layout.Own, AskRules.LayoutFrom(7, true, ZSeen.Fine));
        Assert.Equal(AskRules.Layout.Own, AskRules.LayoutFrom(0, false, null)); // none, or gone
        Assert.Equal(AskRules.Layout.Own, AskRules.LayoutFrom(0, false, ZSeen.Fine)); // the same, with an empty list
    }

    [Fact]
    public void OnlyAKeyEveryLayoutSharesIsTakenOverAGame()
    {
        Assert.Equal(0xC0u, AskRules.SharedKey([0xC0, 0xC0]));
        Assert.Equal(0xC0u, AskRules.SharedKey([0xC0]));
        Assert.Equal(0u, AskRules.SharedKey([0xC0, 0xDC])); // US and German
        Assert.Equal(0u, AskRules.SharedKey([0xC0, 0])); // one isn't punctuation (Japanese)
        Assert.Equal(0u, AskRules.SharedKey([]));
    }

    [Theory]
    [InlineData(ZSeen.Listed, false)]
    [InlineData(ZSeen.Unknown, false)]
    [InlineData(ZSeen.HeldUnknown, true)]
    [InlineData(ZSeen.Fine, true)]
    public void OnlyAProcessThatMayBeAskedIsOpened(ZSeen seen, bool opened)
    {
        var asked = 0;
        bool Readable(bool? outranks) => ViewCyclePress.AltReadable(Pid, Self, seen, () => { asked++; return outranks; });
        Assert.Equal(opened, Readable(false)); // not opened: unreadable, as over an admin app
        Assert.False(Readable(true)); // an admin app
        Assert.False(Readable(null));
        Assert.Equal(opened ? 3 : 0, asked);
        static bool? Never() => throw new InvalidOperationException("opened a process");
        Assert.True(ViewCyclePress.AltReadable(Self, Self, ZSeen.Fine, Never));
        Assert.True(ViewCyclePress.AltReadable(0, Self, null, Never));
    }

    [Fact]
    public void AltIsUntrustedOverAGameAndTrustedAgainOnceSeenOverAnOrdinaryApp()
    {
        var alt = new AltSync();
        bool Readable(ZSeen seen) => ViewCyclePress.AltReadable(Pid, Self, seen, () => false);
        alt.Foreground(!Readable(ZSeen.Listed));
        Assert.True(alt.Stale);
        alt.Foreground(!Readable(ZSeen.Fine)); // Alt may still be held from over the game
        Assert.True(alt.Stale);
        alt.Read(true);
        alt.Foreground(!Readable(ZSeen.Fine));
        Assert.False(alt.Stale);
    }

    [Fact]
    public void AltCycleAsksVisibilityOnlyOfAWindowThatMayBeAsked()
    {
        static bool Is(IntPtr h, bool visible, params uint[] chain) =>
            ViewCyclePress.KeyboardIsFocus(Seen(h), () => Ask(h) != 0 && visible, chain, Self);
        Assert.False(Is(Game, false));
        Assert.False(Is(NoName, false));
        Assert.True(Is(Gone, true)); // counts as hidden, as before
        Assert.True(Is(Other, false, Pid));
        Assert.True(Is(HeldNoName, true, Pid, Self));
        Assert.False(Is(Other, true, Pid));
    }

    // ── ManualDrag: which window the button went down on ──

    static bool Pressed(IntPtr[] topDown, IntPtr[] covering, bool hasPress = false, IntPtr? root = null) =>
        AskRules.PressedOn(root ?? App, () => topDown, Seen, h => covering.Contains(Ask(h)), () => hasPress);

    [Fact]
    public void WithNothingHandsOffAboveTheTopCoveringWindowDecides()
    {
        Assert.True(Pressed([Other, App], [App]));
        Assert.True(Pressed([Gone, HeldNoName, App], [App]));
        Assert.False(Pressed([Other, App], [Other, App], hasPress: true));
        Assert.False(Pressed([HeldNoName, App], [HeldNoName, App], hasPress: true));
        Assert.True(Pressed([App, Other], [App, Other]));
        Assert.False(Pressed([App], [], hasPress: true)); // the cursor isn't over it
        // Focus's own windows count like any other's: a panel over the app, or one elsewhere.
        Assert.False(Pressed([FocusWindow, App], [FocusWindow, App], hasPress: true));
        Assert.True(Pressed([FocusWindow, App], [App]));
    }

    [Fact]
    public void AHandsOffWindowBelowChangesNothing()
    {
        Assert.True(Pressed([App, Game], [App]));
        Assert.True(Pressed([Other, App, NoName, Other], [App]));
    }

    [Fact]
    public void AHandsOffWindowAboveStopsTheLookAndOnlyTheAppsOwnPressCounts()
    {
        foreach (var h in new[] { Game, NoName })
        {
            Assert.False(Pressed([h, App], [App]));
            Assert.True(Pressed([h, App], [App], hasPress: true));
            Assert.False(Pressed([Other, h, App], [App])); // between
            Assert.True(Pressed([Other, h, App], [App], hasPress: true));
            Assert.False(Pressed([Other, h, App], [Other, App], hasPress: true)); // covered above it
            AskRules.PressedOn(App, () => Stop(h), Seen, x => Ask(x) == App, () => false);
        }

        static IEnumerable<IntPtr> Stop(IntPtr h)
        {
            yield return h;
            Assert.Fail("looked past a Hands off window");
        }
    }

    [Fact]
    public void AnEmptyListOrAMissingAppNeedsTheAppsOwnPress()
    {
        Assert.False(Pressed([], [App]));
        Assert.True(Pressed([], [App], hasPress: true));
        Assert.False(Pressed([Other], [App]));
    }

    [Fact]
    public void AHandsOffAppsDragIsNeverLookedAt()
    {
        foreach (var h in new[] { Game, NoName, Gone })
            Assert.False(AskRules.PressedOn(h, () => throw new InvalidOperationException(), Seen,
                x => Ask(x) == h, () => throw new InvalidOperationException()));
    }

    [Fact]
    public void AnAppWhoseNameIsLostDuringTheLookIsNotAskedForThePress()
    {
        var name = true;
        Assert.False(AskRules.PressedOn(App, () => { name = false; return [Game]; },
            h => h == App && !name ? ZSeen.Unknown : Seen(h), h => Ask(h) == App, () => throw new InvalidOperationException()));
    }

    [Fact]
    public void ThePressIsTheAppsOnlyInFrontWithTheMouseCaptured()
    {
        static bool Has(IntPtr foreground, IntPtr capture) =>
            AskRules.HasPress(App, foreground, () => capture, Seen, h => Ask(h) == Child ? App : h);
        Assert.True(Has(App, App));
        Assert.True(Has(App, Child));
        Assert.False(Has(App, IntPtr.Zero));
        Assert.False(Has(App, Dialog)); // its menu or another window of the thread
        Assert.False(Has(App, Game));
        Assert.False(Has(App, NoName));
        Assert.False(Has(Game, App));
        Assert.False(Has(FocusWindow, App));
    }
}
