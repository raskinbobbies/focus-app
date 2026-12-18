using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Sweep 2's pane fixes: every pane shows a tab after a restart (1), several tabs leaving pick each pane's neighbour from
/// the pane they were in (2), email items never hold a pane (3), the divider takes the keyboard (4), and the overview's
/// arrow keys restyle two frames instead of drawing every tile again (5).
public class Sweep2UiTests
{
    sealed class T(string name, Guid pane, bool email = false)
    {
        public string Name { get; } = name;
        public Guid Pane { get; set; } = pane;
        public bool Email { get; } = email;
        public override string ToString() => Name;
    }

    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003"), Elsewhere = new("00000000-0000-0000-0000-0000000000ee");
    static readonly SplitNode Three = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));

    [Fact]
    public void FillUnshown_GivesEachUnfocusedPaneItsFirstTab_AfterARestart()
    {
        T a = new("a", P1), mail = new("mail", P2, email: true), b = new("b", P2), c = new("c", P2);
        var shown = new Dictionary<Guid, T>(); // memory only: empty after a restart
        ShownRules.FillUnshown(Three, P1, shown, [a, mail, b, c], t => t.Pane, t => !t.Email);
        Assert.Equal(b, shown[P2]); // the first that can show: never the email
        Assert.False(shown.ContainsKey(P1)); // the focused pane shows the active tab, never an entry
        Assert.False(shown.ContainsKey(P3)); // no tabs: stays empty
    }

    [Fact]
    public void FillUnshown_KeepsAnEntry_AndReadsAnUnknownPaneAsTheFirst()
    {
        T a = new("a", P2), b = new("b", P2), lost = new("lost", Elsewhere);
        var shown = new Dictionary<Guid, T> { [P2] = b };
        ShownRules.FillUnshown(Three, P3, shown, [a, b, lost], t => t.Pane, _ => true);
        Assert.Equal(b, shown[P2]); // kept, not the first
        Assert.Equal(lost, shown[P1]); // an id the tree hasn't: the first pane's (ShownRules.PaneOf)
        Assert.False(shown.ContainsKey(P3));
    }

    [Fact]
    public void LeavingThenRefill_PicksFromTheSourcePane_NotTheTabsNewOne()
    {
        T shown2 = new("shown2", P2), stay2 = new("stay2", P2), shown3 = new("shown3", P3), first = new("first", P1);
        var tabs = new List<T> { first, shown2, stay2, shown3 };
        var paneShown = new Dictionary<Guid, T> { [P2] = shown2, [P3] = shown3 };
        var leaving = new List<T> { shown2, shown3 };
        var left = ShownRules.Leaving(paneShown, leaving, t => tabs.IndexOf(t));
        Assert.Equal([(P2, shown2, 1), (P3, shown3, 3)], left.OrderBy(l => l.Pane.ToString()).ToList());
        // The move: the tabs take the other view's pane id and leave; their entries go (Workspace.Tabs' Forget).
        foreach (var t in leaving) { t.Pane = Elsewhere; tabs.Remove(t); paneShown.Remove(left.First(l => l.Tab == t).Pane); }
        var asked = new List<Guid>();
        var any = ShownRules.Refill(paneShown, left, (p, gone, at) =>
        {
            asked.Add(p);
            return tabs.FirstOrDefault(t => t.Pane == p);
        });
        Assert.True(any);
        Assert.Equal(stay2, paneShown[P2]); // from pane 2, where it was: never pane 1's tab
        Assert.False(paneShown.ContainsKey(P3)); // nothing left there: it stays empty
        Assert.Equal([P2, P3], asked.Order().ToList());
    }

    [Fact]
    public void Refill_LeavesAPaneThatAlreadyShowsSomething_AndNeverTheTabThatWent()
    {
        T gone = new("gone", P2), other = new("other", P2);
        var paneShown = new Dictionary<Guid, T> { [P2] = other };
        Assert.False(ShownRules.Refill(paneShown, [(P2, gone, 0)], (_, _, _) => gone));
        Assert.Equal(other, paneShown[P2]);
        paneShown.Clear();
        Assert.False(ShownRules.Refill(paneShown, [(P2, gone, 0)], (_, g, _) => g));
        Assert.Empty(paneShown);
    }

    [Fact]
    public void Wiring_BuildPanesFills_LeaveManyKeepsTheSourcePane()
    {
        var build = Body(Read("ViewWindow.PaneStrips.cs"), "void BuildPanes(bool place = true)");
        int fill = build.IndexOf("ShownRules.FillUnshown(layout, ws.FocusedPane, ws.PaneShown, ws.Tabs, t => t.PaneId,"),
            sync = build.IndexOf("SyncPaneStrips();");
        Assert.True(fill >= 0 && fill < sync, "filled before the strips sync and the windows are placed");
        Assert.Contains("t => !IsPopped(t) && t is not WindowTab { Released: true });", build);
        var leave = Body(Read("ViewWindow.xaml.cs"), "void LeaveMany(");
        int pane = leave.IndexOf("var shownPane = shown?.PaneId;"), others = leave.IndexOf("ShownRules.Leaving(ws.PaneShown, tabs, At);"),
            run = leave.IndexOf("try { leave(); }");
        Assert.True(pane >= 0 && others >= 0 && pane < run && others < run, "the panes are taken before the tabs leave");
        Assert.Contains("Select(Neighbor(ws, at, shown, shownPane), remember: false, \"the shown tab went\");", leave);
        Assert.Contains("ShownRules.Refill(ws.PaneShown, others, (p, gone, i) => Neighbor(ws, i, gone, p))", leave);
        Assert.Contains("ShownRules.SamePane(ShownRules.LayoutOf(ws), t.PaneId, pane ?? gone.PaneId)",
            Body(Read("ViewWindow.xaml.cs"), "static TabBase? Neighbor("));
    }

    [Fact]
    public void FocusedFirst_AfterARestart_KeepsTheSavedFocusedPane_NotPaneOne() // review-292 M1, S2
    {
        T a1 = new("a1", P1), b1 = new("b1", P2), b2 = new("b2", P2), c1 = new("c1", P3);
        var ordered = new[] { a1, b1, b2, c1 }; // pane by pane, as the strips show them
        Assert.Equal(b1, ShownRules.FocusedFirst(Three, P2, ordered, t => t.Pane)); // not a1: that would focus pane 1
        Assert.Equal(c1, ShownRules.FocusedFirst(Three, P3, ordered, t => t.Pane));
        Assert.Equal(a1, ShownRules.FocusedFirst(Three, Elsewhere, ordered, t => t.Pane)); // unknown: the first pane
        Assert.Equal(a1, ShownRules.FocusedFirst(Three, P3, new[] { a1, b1 }, t => t.Pane)); // focused pane empty: the first
        Assert.Null(ShownRules.FocusedFirst(Three, P2, Array.Empty<T>(), t => t.Pane));
        // With FillUnshown the restart ends with the saved focus kept and every other pane showing its first tab.
        var shown = new Dictionary<Guid, T>();
        ShownRules.FillUnshown(Three, P2, shown, ordered, t => t.Pane, _ => true);
        Assert.Equal([a1, b1, c1], ShownRules.Shown(Three, P2, ShownRules.FocusedFirst(Three, P2, ordered, t => t.Pane), shown).ToArray());
    }

    [Fact]
    public void Wiring_AViewSwitchShowsTheFocusedPanesFirstTab_AfterFillingTheOthers()
    {
        var sw = Body(Read("ViewWindow.xaml.cs"), "public void SwitchTo(");
        int build = sw.IndexOf("BuildPanes(place: false);"),
            pick = sw.IndexOf("Select(show ?? ShownRules.FocusedFirst(ShownLayout(), next.FocusedPane, Ordered().Where(t => !IsPopped(t)), t => t.PaneId)");
        Assert.True(build >= 0 && build < pick, "the other panes are filled, then the focused pane's first tab is shown");
    }

    [Fact]
    public void Wiring_NeighborStaysInSamePaneAndSkipsPoppedOutTabs()
    {
        var neighbor = Body(Read("ViewWindow.xaml.cs"), "static TabBase? Neighbor(");
        Assert.Contains("bool Here(TabBase t) => !IsPopped(t) && ShownRules.SamePane(ShownRules.LayoutOf(ws), t.PaneId, pane ?? gone.PaneId);", neighbor);
        Assert.Contains("?? ws.Tabs.Skip(idx).FirstOrDefault(Here) ?? ws.Tabs.LastOrDefault(Here);", neighbor);
    }

    [Fact]
    public void Wiring_TheDividerTakesTheKeyboard()
    {
        var divider = Body(Read("ViewWindow.Dividers.cs"), "Thumb NewDivider()");
        Assert.Contains("Focusable = true, IsTabStop = true };", divider);
        // An arrow across the split keeps the keyboard on the divider (review-292 N1).
        Assert.Contains("if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) e.Handled = true;\n"
            + "            if (_drag != null || t.Tag is not Divider d", divider);
    }

    [Fact]
    public void Wiring_AnArrowKeyRestylesTwoFrames_AndDrawsNothing()
    {
        var code = Read("OverviewWindow.cs");
        var press = Body(code, "bool Press(");
        Assert.Contains("if (changed) Draw();\n        else if (at != was) { StyleFrame(was, false); StyleFrame(at, true); }", press);
        Assert.DoesNotContain("DrawSoon", press);
        Assert.Contains("_frames.Clear();", Body(code, "void Draw()"));
        Assert.Contains("_frames.Add(frame);\n        StyleFrame(_frames.Count - 1, selected);", Body(code, "void DrawView("));
    }
}
