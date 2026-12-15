using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Which tabs are on screen (fractal PR 3a). With one pane every rule must equal today's expression; with two, a tab
/// shown in the unfocused pane counts as on screen too.
public class ShownRulesTests
{
    sealed record T(string Name);
    static readonly T A = new("a"), B = new("b"), C = new("c");
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        Gone = new("00000000-0000-0000-0000-0000000000ff");
    static readonly SplitNode One = new Pane(P1);
    static readonly SplitNode Two = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2));

    static readonly T?[] Actives = [null, A, B];
    static readonly Guid[] Focuses = [Guid.Empty, P1, Gone];
    // Whatever PaneShown holds (stale or not), one pane ignores it.
    static readonly Dictionary<Guid, T>[] Maps = [new(), new() { [P1] = B }, new() { [Gone] = A, [P2] = C }];

    [Fact]
    public void OnePane_Shows_IsTodaysActiveCheck()
    {
        foreach (var active in Actives) foreach (var focus in Focuses) foreach (var map in Maps)
            foreach (var tab in new T?[] { null, A, B, C })
                Assert.Equal(tab != null && tab == active, ShownRules.Shows(One, focus, active, map, tab));
    }

    [Fact]
    public void OnePane_Shown_IsTheActiveTabOrNothing()
    {
        foreach (var active in Actives) foreach (var focus in Focuses) foreach (var map in Maps)
            Assert.Equal(active is { } a ? [a] : Array.Empty<T>(), ShownRules.Shown(One, focus, active, map).ToArray());
    }

    [Fact]
    public void OnePane_HideSet_IsEveryTabButTheActive()
    {
        // Resume and Activate hide a held window only when no pane shows it: today "t != _active".
        T[] held = [A, B, C];
        foreach (var active in Actives) foreach (var map in Maps)
            Assert.Equal(held.Where(t => t != active), held.Where(t => !ShownRules.Shows(One, P1, active, map, t)));
    }

    [Fact]
    public void OnePane_Replace_IsTodaysActiveSwap()
    {
        foreach (var active in Actives)
        {
            var map = new Dictionary<Guid, T>();
            Assert.Equal(active == A ? C : active, ShownRules.ReplaceShown(active, map, A, C));
            Assert.Empty(map);
        }
    }

    [Fact]
    public void OnePane_EveryTabIsInTheSamePane()
    {
        // Neighbor stays inside the pane; with one pane that is every tab, as today.
        Guid[] ids = [Guid.Empty, P1, P2, Gone];
        foreach (var a in ids) foreach (var b in ids) Assert.True(ShownRules.SamePane(One, a, b));
        Assert.Equal(P1, ShownRules.PaneOf(One, Guid.Empty));
        Assert.Equal(P1, ShownRules.PaneOf(One, Gone));
    }

    [Fact]
    public void TwoPanes_TheOtherPanesTabIsShownToo()
    {
        var map = new Dictionary<Guid, T> { [P2] = B };
        Assert.True(ShownRules.Shows(Two, P1, A, map, A));
        Assert.True(ShownRules.Shows(Two, P1, A, map, B));
        Assert.False(ShownRules.Shows(Two, P1, A, map, C));
        Assert.Equal([A, B], ShownRules.Shown(Two, P1, A, map).ToArray());
        // The focused pane shows the active tab, never its own map entry; an unknown focus means the first pane.
        map[P1] = C;
        Assert.False(ShownRules.Shows(Two, P1, A, map, C));
        Assert.Equal([A, B], ShownRules.Shown(Two, Gone, A, map).ToArray());
        // Focus on the second pane: the active tab is its tab, the first pane shows its entry.
        Assert.Equal([C, A], ShownRules.Shown(Two, P2, A, map).ToArray());
        // An entry for a pane the tree no longer has shows nothing.
        Assert.False(ShownRules.Shows(Two, P1, A, new Dictionary<Guid, T> { [Gone] = C }, C));
    }

    [Fact]
    public void TwoPanes_ReplaceKeepsTheShownPlace()
    {
        var map = new Dictionary<Guid, T> { [P2] = B };
        Assert.Equal(A, ShownRules.ReplaceShown(A, map, B, C));
        Assert.Same(C, map[P2]);
        Assert.Same(C, ShownRules.ReplaceShown(A, map, A, C));
    }

    [Fact]
    public void TwoPanes_NeighbourCandidatesStayInThePane()
    {
        Assert.True(ShownRules.SamePane(Two, P2, P2));
        Assert.False(ShownRules.SamePane(Two, P1, P2));
        Assert.True(ShownRules.SamePane(Two, Guid.Empty, P1)); // no pane: the first
        Assert.False(ShownRules.SamePane(Two, Gone, P2));
    }

    [Fact]
    public void Forget_DropsTabsThatLeft()
    {
        var map = new Dictionary<Guid, T> { [P1] = A, [P2] = B };
        ShownRules.Forget(map, t => t != B);
        Assert.Equal([P1], map.Keys.ToArray());
    }

    // ── review-245 Low 1: the real records (they need WPF, so their source is checked). Dropping the null-ignore
    // from SavedTab.Pane, Layout or FocusedPane would make every one-pane view write "Pane": null and break
    // byte-identical files.

    static string Read(string file) => SourceText.Read(file); // comments stripped (review-250)

    static string Declaration(string text, string field)
    {
        var line = text.Split('\n').SingleOrDefault(l => Regex.IsMatch(l, $@"\b{Regex.Escape(field)}\s*=\s*null\b"));
        Assert.NotNull(line);
        return line!;
    }

    [Theory]
    [InlineData("ClosedTab.cs", "Guid? Pane")]
    [InlineData("Models.cs", "SplitNode? Layout")]
    [InlineData("Models.cs", "Guid? FocusedPane")]
    public void SplitFields_AreNotWrittenWhenNull(string file, string field)
    {
        var line = Declaration(Read(file), field);
        Assert.Contains("JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)", line);
    }

    [Fact]
    public void Save_WritesTabPanesOnlyForASplitView()
    {
        // SavedTab.From carries the pane for Undo; the save must replace it with TabPaneForSave (null for one pane).
        var models = Read("Models.cs");
        Assert.Contains("s with { Pane = SplitSave.TabPaneForSave(w.Layout, t.PaneId) }", models);
        Assert.Contains("SplitSave.ForSave(w.Layout, w.FocusedPane)", models);
        Assert.Null(SplitSave.TabPaneForSave(One, P1));
        Assert.Equal((null, null), SplitSave.ForSave(One, P1));
    }
}
