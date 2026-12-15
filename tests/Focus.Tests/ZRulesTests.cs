using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Where overlays and edge blockers go (ZRules), and that a Hands off window is never asked anything or used. An
/// order is written topmost first: "G" (then anything) is listed, "U" unknown, "K" a held app that's unknown but has
/// its saved pid, a name ending in "!" is topmost, "X" is the overlay, "V" its view, "H" a held app and "b1" a blocker.
public class ZRulesTests
{
    static readonly List<string> Names = [""];
    static IntPtr H(string name)
    {
        lock (Names)
        {
            if (!Names.Contains(name)) Names.Add(name);
            return Names.IndexOf(name);
        }
    }
    static string N(IntPtr h) { lock (Names) return Names[(int)h]; }

    /// A topmost window keeps its handle: "H!" is H, with Top saying it's topmost.
    sealed class Windows(string s, string last, string also = "")
    {
        readonly HashSet<string> _topmost = s.Split(' ').Where(n => n.EndsWith('!')).Select(n => n[..^1]).ToHashSet();
        public readonly List<ZWindow> Order = ZRules.DownTo(s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(n => H(n.TrimEnd('!'))), H(last), H(also), h => N(h) == "gone" ? null : Seen(N(h)));
        public Func<IntPtr, bool> Top => Ask(_topmost.Contains);
    }

    static ZSeen Seen(string n) => (n + " ")[0] switch
        { 'G' => ZSeen.Listed, 'U' => ZSeen.Unknown, 'K' => ZSeen.HeldUnknown, _ => ZSeen.Fine };

    /// Any question about a Hands off window fails the test.
    static Func<IntPtr, bool> Ask(Func<string, bool> answer) => h =>
    {
        Assert.True(Seen(N(h)) == ZSeen.Fine, $"asked about {N(h)}");
        return answer(N(h));
    };

    static string Text(ZPlan p)
    {
        Assert.Equal(ZSeen.Fine, Seen(N(p.Anchor)));
        Assert.True(p.Go != ZGo.Swap || N(p.Anchor)[0] == 'b', "only a blocker may move");
        return $"{p.Go} {N(p.Anchor)}".Trim() + (p.Topmost ? " topmost" : "") + (p.Guarded ? " guarded" : "")
            + (p.Covers ? " covers" : "");
    }

    static string Overlay(string order, ZWhen when = ZWhen.OnTop, string x = "X")
    {
        var w = new Windows(order, "V");
        return Text(ZRules.Overlay(w.Order, H("V"), H(x), when,
            Ask(n => n is "V" or "H" or "b1" or "b2"), Ask(n => n is "b1" or "b2"), w.Top));
    }

    static string Blocker(string order, string app = "H")
    {
        var w = new Windows(order, app, "V");
        return Text(ZRules.Blocker(w.Order, H(app), Ask(n => n == "b1"), Ask(n => !n.StartsWith("hidden")), w.Top));
    }

    [Theory]
    // No Hands off window above the view: FindZSpot's answers.
    [InlineData("A H V", "Below A")]
    [InlineData("A X H V", "Below X")] // already there: Put keeps its place
    [InlineData("H X V", "Top")]
    [InlineData("A! H V", "Top")]
    [InlineData("A! H! V", "Below A topmost")]
    [InlineData("H! A V", "Top topmost")]
    [InlineData("A b1 H V", "Below A")]
    [InlineData("A V", "Below A")]
    [InlineData("A H V G", "Below A")]
    // One above, but not right above: main's place, and the view doesn't move with it.
    [InlineData("F G A V", "Below A guarded")]
    [InlineData("G! A! H V", "Top guarded")]
    [InlineData("G! A! H! V", "Below A topmost guarded")]
    [InlineData("G1 A H V G2", "Below A guarded")]
    [InlineData("X G A H V", "Below A guarded covers")]
    [InlineData("H G V", "Top guarded")] // the app was over it already
    // Right above an app: the overlay stays if it's low enough, else goes below the app. Never below A, above the game.
    [InlineData("G H V", "Keep guarded")]
    [InlineData("A G H X V", "Keep guarded")]
    [InlineData("A X G H V", "Below H guarded covers")]
    [InlineData("X! G! H V", "Below H guarded covers")]
    [InlineData("G! H! X! V", "Keep topmost guarded")]
    [InlineData("G! H! X V", "Keep topmost guarded")] // joining the topmost band would pass the game
    [InlineData("U H X V", "Keep guarded")] // unknown, but not the held app: as if listed
    // Right above the view, which never moves.
    [InlineData("G V", "Below V guarded")]
    [InlineData("X A G V", "Below V guarded covers")]
    [InlineData("P! X G V", "Below V guarded covers")]
    [InlineData("G X V", "Below X guarded")] // Windows kept it above its owner: it stays
    // Right above a blocker, which may move.
    [InlineData("G b1 b2 H X V", "Swap b1 guarded")]
    [InlineData("G X b1 H V", "Below X guarded")] // done: it stays
    [InlineData("G! b1! H! X! V", "Swap b1 topmost guarded")]
    [InlineData("G! b1! H! X V", "Keep topmost guarded")]
    public void AnOverlayInFrontGoesJustAboveItsView(string order, string plan) => Assert.Equal(plan, Overlay(order));

    [Theory]
    [InlineData("F X A H V", "Keep")]
    [InlineData("G X A H V", "Keep guarded")]
    [InlineData("G H X V", "Keep guarded")]
    [InlineData("X G A H V", "Below A guarded covers")] // Show put it at the top of its band, say
    [InlineData("X G V", "Below V guarded covers")]
    // An always-on-top app it holds doesn't count now: just above the view, not over the game.
    [InlineData("H! X G A V", "Below A guarded covers")]
    public void AnOverlayBehindMovesOnlyOffAHandsOffWindow(string order, string plan) =>
        Assert.Equal(plan, Overlay(order, ZWhen.Behind));

    [Theory]
    [InlineData("X! G A H V", "Below A guarded covers")]
    [InlineData("H! X! G A V", "Below A guarded covers")]
    [InlineData("H! X! G V", "Below V guarded covers")]
    [InlineData("X! G! H V", "Below H guarded covers")]
    [InlineData("G! X! H V", "Top guarded")]
    [InlineData("H! X! A V", "Below A")] // used only if the window in front is Hands off, below the view
    public void ADemotedOverlayLeavesTheTopmostBandBelowTheGame(string order, string plan) =>
        Assert.Equal(plan, Overlay(order, ZWhen.Demote));

    [Theory]
    // A held app's name is unknown, whatever else there is.
    [InlineData("G! K X! V", "Below V guarded")]
    [InlineData("X! K! G A V", "Below V guarded")]
    [InlineData("K X! H V", "Below V guarded")]
    // The view is missing, or the list is empty.
    [InlineData("X! G A", "Below V guarded")]
    [InlineData("A X! H", "Below V guarded")]
    [InlineData("X! K G", "Below V guarded")]
    [InlineData("", "Below V guarded")]
    // Not this rule: the view is there, and any unknown window isn't held.
    [InlineData("X! U A V", "Below A guarded covers")]
    [InlineData("A! X! H! V", "Top")] // the app and view in different bands
    [InlineData("A X! H V", "Top")]
    [InlineData("X! V", "Top")]
    [InlineData("A X! H V K", "Top")] // below the view
    public void ADemotedOverlayAlwaysHasAPlace(string order, string plan) =>
        Assert.Equal(plan, Overlay(order, ZWhen.Demote));

    [Theory]
    [InlineData("A H", "Keep")] // nothing Hands off: as before
    [InlineData("A X G B", "Keep guarded covers")]
    [InlineData("A G X B", "Keep guarded")]
    [InlineData("A G B", "Keep guarded covers")] // the overlay is missing too
    [InlineData("", "Keep guarded covers")]
    public void AMissingViewMovesNothing(string order, string plan) => Assert.Equal(plan, Overlay(order));

    [Fact]
    public void AMissingOverlayCoversNothing() => Assert.Equal("Keep guarded", Overlay("G H V", x: "Z"));

    [Theory]
    // No Hands off window above the app: Spot's answers.
    [InlineData("A H", "Below A")]
    [InlineData("H", "Top")]
    [InlineData("H!", "Top topmost")]
    [InlineData("A! H", "Top")]
    [InlineData("A! H!", "Below A topmost")]
    [InlineData("A b1 hidden1 H", "Keep b1")]
    [InlineData("A b1 B H", "Below B")]
    [InlineData("b1 hidden1 hidden2 hidden3 hidden4 hidden5 hidden6 hidden7 H", "Keep b1")]
    [InlineData("b1 hidden1 hidden2 hidden3 hidden4 hidden5 hidden6 hidden7 hidden8 H", "Below hidden8")]
    // With one.
    [InlineData("F G A H", "Below A guarded")]
    [InlineData("G! A! H", "Top guarded")]
    [InlineData("G b1 hidden1 H", "Keep b1 guarded")]
    [InlineData("F G H", "Wait guarded")] // never below F, above the game
    [InlineData("F G! H!", "Wait guarded")]
    [InlineData("F G gone H", "Wait guarded")]
    [InlineData("A H V G", "Below A")] // below both
    [InlineData("A! H! G V", "Below A topmost guarded")] // above the view only: its owner chain still mustn't move
    [InlineData("b1 H G V", "Keep b1 guarded")]
    [InlineData("U H V", "Wait guarded")]
    [InlineData("b1 G H", "Wait guarded")]
    [InlineData("b1 G hidden1 H", "Below hidden1 guarded")]
    [InlineData("A G B", "Wait guarded")] // the app is missing
    [InlineData("A B V", "Wait guarded")] // and nothing is Hands off
    [InlineData("", "Wait guarded")]
    public void BlockersGoJustAboveTheirApp(string order, string plan) => Assert.Equal(plan, Blocker(order));

    [Fact]
    public void AnUnknownExeNameCountsAsHandsOff()
    {
        var list = new HandsOffList(["MapleStory.exe"]);
        Assert.Equal(ZSeen.Unknown, ZRules.Seen(list, null, 7, 0)); // not held
        Assert.Equal(ZSeen.HeldUnknown, ZRules.Seen(list, null, 7, 7)); // held, the same pid
        Assert.Equal(ZSeen.Unknown, ZRules.Seen(list, null, 8, 7)); // held, the pid changed
        Assert.Equal(ZSeen.Listed, ZRules.Seen(list, "MapleStory.exe", 7, 7));
        Assert.Equal(ZSeen.Fine, ZRules.Seen(list, "notepad.exe", 8, 7)); // a known name, as on main
        Assert.Equal(ZSeen.Fine, ZRules.Seen(new HandsOffList([]), null, 7, 0));
        Assert.True(new ZWindow(H("H"), ZSeen.HeldUnknown).HandsOff);
    }

    [Theory]
    [InlineData("X K V", ZWhen.OnTop)] // not below V, which could put it below the app
    [InlineData("X G K V", ZWhen.OnTop)]
    [InlineData("K X G H V", ZWhen.OnTop)] // a hidden tab, one of another view, or popped out
    [InlineData("X U A K V", ZWhen.Behind)]
    public void AnUnknownHeldAppWithItsPidLeavesTheOverlays(string order, ZWhen when) =>
        Assert.Equal("Unsure guarded", Overlay(order, when));

    [Theory]
    [InlineData("b1 K V", "K", "Unsure guarded")]
    [InlineData("G K V", "K", "Unsure guarded")]
    [InlineData("b1 U V", "U", "Wait guarded")] // its pid changed
    [InlineData("b1 G V", "G", "Wait guarded")] // listed
    [InlineData("A K H V", "H", "Unsure guarded")] // another held window, right above the app or not
    [InlineData("K A b1 H V", "H", "Unsure guarded")]
    [InlineData("K G H V", "H", "Unsure guarded")]
    [InlineData("A H K V", "H", "Below A guarded")] // below the app: it doesn't choose the place
    [InlineData("K G V", "G", "Wait guarded")] // the app itself is listed, or its pid changed: that wins
    [InlineData("K U V", "U", "Wait guarded")]
    [InlineData("K A V", "H", "Wait guarded")] // the app is missing
    public void AnUnknownHeldAppWithItsPidLeavesItsBlockers(string order, string app, string plan) =>
        Assert.Equal(plan, Blocker(order, app));

    [Fact]
    public void RepeatedUnknownNamesGetOneLayout()
    {
        var once = new LookOnce();
        Assert.True(once.Ask());
        for (var i = 0; i < 5; i++) Assert.False(once.Ask()); // the delayed layout's own looks included
        once.Reset(); // a foreground change or another tab
        Assert.True(once.Ask());
        Assert.False(once.Ask());
    }

    [Theory]
    [InlineData("G! H X V", "Keep guarded")]
    [InlineData("G! U H X V", "Keep guarded")]
    [InlineData("A! G1! G2! H X V", "Keep guarded")]
    [InlineData("A! B G H X V", "Keep guarded")]
    [InlineData("X G H V", "Below H guarded covers")]
    [InlineData("X! G! H V", "Below H guarded covers")]
    [InlineData("G! V", "Below V guarded")]
    [InlineData("G! U! V", "Below V guarded")]
    [InlineData("A! H X V", "Top")]
    [InlineData("A! B H X V", "Below B")]
    [InlineData("G! A! H X V", "Top guarded")]
    [InlineData("G! b1 H X V", "Swap b1 guarded")]
    public void AnOverlayNeverPassesAHandsOffWindowRightAboveItsTarget(string order, string plan) =>
        Assert.Equal(plan, Overlay(order));

    [Theory]
    [InlineData(ZWhen.Behind)]
    [InlineData(ZWhen.Demote)]
    public void NorWhileItsViewIsBehind(ZWhen when) => Assert.Equal("Keep guarded", Overlay("G! H X V", when));

    [Theory]
    [InlineData("G! H X V", "Wait guarded")]
    [InlineData("G! b1 H V", "Keep b1 guarded")]
    [InlineData("G! H! V", "Wait guarded")]
    [InlineData("A! B G H V", "Wait guarded")]
    [InlineData("G! U! H V", "Wait guarded")]
    [InlineData("b1 G H V", "Wait guarded")]
    [InlineData("A! H V", "Top")]
    public void NewBlockersWaitBelowAHandsOffWindow(string order, string plan) => Assert.Equal(plan, Blocker(order));

    [Theory]
    [InlineData("G b1 X H", true)]
    [InlineData("G X b1 H", false)]
    [InlineData("G b1 H X", false)]
    [InlineData("G X", false)]
    public void ASwapGoesOnOnlyIfItsFirstHalfWorked(string order, bool on) =>
        Assert.Equal(on, ZRules.RightBelow(order.Split(' ').Select(H).ToList(), H("b1"), H("X")));
}
