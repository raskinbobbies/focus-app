using System.Reflection;
using System.Text.Json.Serialization;
using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// One window per pane (fractal PR 3b). With Split panes off, or one pane, everything must be today's behaviour.
public class PanePlacementTests
{
    sealed record T(string Name);
    static readonly T A = new("a"), B = new("b");
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003"), Gone = new("00000000-0000-0000-0000-0000000000ff");
    static readonly SplitNode One = new Pane(P1);
    static readonly SplitNode Two = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), new Pane(P2));


    [Fact]
    public void Off_ASavedSplitIsTheFocusedPaneAlone()
    {
        Assert.Equal(new Pane(P2), PanePlacement.Effective(false, Two, P2));
        Assert.Equal(new Pane(P1), PanePlacement.Effective(false, Two, Gone)); // unknown: the first
        Assert.Same(Two, PanePlacement.Effective(true, Two, P2));
        Assert.Same(One, PanePlacement.Effective(false, One, P1));
    }

    [Fact]
    public void Off_EveryShownRuleIsTodaysActiveCheck()
    {
        var map = new Dictionary<Guid, T> { [P2] = B, [P1] = B };
        foreach (var focus in new[] { Guid.Empty, P1, P2, Gone })
        {
            var l = PanePlacement.Effective(false, Two, focus);
            Assert.True(ShownRules.Shows(l, focus, A, map, A));
            Assert.False(ShownRules.Shows(l, focus, A, map, B));
            Assert.Equal([A], ShownRules.Shown(l, focus, A, map).ToArray());
            Assert.Null(ShownRules.OtherPaneOf(l, focus, map, B));
            Assert.True(ShownRules.SamePane(l, P1, P2));
            Assert.Null(PanePlacement.Bodies(l, 0, 0, 1000, 800, 1.25));
        }
    }

    [Fact]
    public void OtherPaneOf_FindsOnlyAnUnfocusedPanesEntry()
    {
        var map = new Dictionary<Guid, T> { [P1] = A, [P2] = B, [Gone] = A };
        Assert.Equal(P2, ShownRules.OtherPaneOf(Two, P1, map, B));
        Assert.Null(ShownRules.OtherPaneOf(Two, P1, map, A)); // the focused pane's and a stale entry don't count
        Assert.Equal(P1, ShownRules.OtherPaneOf(Two, P2, map, A));
        Assert.Null(ShownRules.OtherPaneOf(One, P1, map, B));
        Assert.Null(ShownRules.OtherPaneOf<T>(Two, P1, map, null));
    }

    [Fact]
    public void ShownFocusedLast_IsActiveAloneForOnePane_ElseOtherPanesThenActive()
    {
        var map = new Dictionary<Guid, T> { [P1] = B, [P2] = B, [Gone] = B };
        foreach (var focus in new[] { Guid.Empty, P1, Gone })
        {
            Assert.Equal([A], ShownRules.ShownFocusedLast(One, focus, A, map).ToArray()); // one pane: just the active tab
            Assert.Empty(ShownRules.ShownFocusedLast<T>(One, focus, null, map));
        }
        Assert.Equal([B, A], ShownRules.ShownFocusedLast(Two, P1, A, map).ToArray()); // the focused pane's last
        Assert.Equal([B], ShownRules.ShownFocusedLast<T>(Two, P1, null, map).ToArray());
        Assert.Equal([B], ShownRules.ShownFocusedLast(Two, P2, B, new Dictionary<Guid, T> { [P1] = B }).ToArray()); // once
    }

    [Theory]
    [InlineData(1.0)] [InlineData(1.25)] [InlineData(1.5)]
    public void Bodies_ShareEachEdgeOnce_InsideTheContentArea(double scale) // review M1, review-250 Low 4
    {
        var tree = new Split(SplitDir.Horizontal, 0.37, new Pane(P1), new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));
        var b = PanePlacement.Bodies(tree, 101.4, 57.6, 1901.2, 1111.8, scale)!;
        int gap = (int)Math.Round(SplitTree.DividerDip * scale, MidpointRounding.AwayFromZero);
        Assert.Equal((b[P1].Right + gap, b[P2].Bottom + gap, b[P2].Right, b[P1].Bottom), (b[P2].Left, b[P3].Top, b[P3].Right, b[P3].Bottom));
        Assert.Equal((101, 58, 1901, 1111), (b[P1].Left, b[P1].Top, b[P3].Right, b[P3].Bottom)); // one pane truncates: never past it
        Assert.True(b.Values.All(r => r.Width > 0 && r.Height > 0));
        foreach (var x in b.Values) foreach (var y in b.Values.Where(o => o != x))
            Assert.True(x.Right <= y.Left || y.Right <= x.Left || x.Bottom <= y.Top || y.Bottom <= x.Top, $"{x} overlaps {y}");
    }

    [Fact]
    public void Clip_CutsInvisibleBordersBackToTheBody()
    {
        var body = new PxRect(100, 50, 500, 400);
        Assert.Equal(body, PanePlacement.Clip(new PxRect(93, 50, 507, 407), body));
        Assert.Equal(new PxRect(600, 500, 600, 500), PanePlacement.Clip(new PxRect(600, 500, 700, 600), body)); // empty, never inside out
    }

    [Fact]
    public void AdminPane_OwnPaneForTheShownView_LargestOtherwise()
    {
        var bodies = new Dictionary<Guid, PxRect> { [P1] = new(0, 0, 300, 500), [P2] = new(306, 0, 1000, 500) };
        Assert.Equal(P1, PanePlacement.AdminPane(Two, bodies, shownView: true, P1));
        Assert.Equal(P1, PanePlacement.AdminPane(Two, bodies, shownView: true, Gone)); // unknown pane: the first
        Assert.Equal(P2, PanePlacement.AdminPane(Two, bodies, shownView: false, P1));
        var equal = new Dictionary<Guid, PxRect> { [P1] = new(0, 0, 500, 500), [P2] = new(506, 0, 1006, 500) };
        Assert.Equal(P1, PanePlacement.AdminPane(Two, equal, shownView: false, P2)); // the first of equals
    }

    [Fact]
    public void SplitPanes_IsOnByDefaultAndAPlainMergedValue()
    {
        var p = typeof(Settings).GetProperty(nameof(Settings.SplitPanes))!;
        Assert.True(p.CanWrite);
        Assert.Null(p.GetCustomAttribute<JsonIgnoreAttribute>());
        // A settings.json without the key gets the default (on); one that has the key keeps its value, as every value is written.
        var s = (Settings)Activator.CreateInstance(typeof(Settings), nonPublic: true)!;
        Assert.True(s.SplitPanes);
        Assert.Contains("bool _splitPanes = true;", Read("Settings.cs"));
        Assert.DoesNotContain("SplitPanes", Body(Read("Settings.cs"), "int MergeFrom(Settings file)"));
    }

    // ── Call sites (review-248 Low 2 and Medium): they need WPF, so their source is pinned ──


    [Fact]
    public void Efficiency_SlowsEveryShownTabOfAViewAway() => // B2
        Assert.Contains("if (away && ShownRules.Shows(ws, t)) slow.Add(t.Saved.Pid);", Read("Efficiency.cs"));

    [Fact]
    public void Neighbor_StaysInsideTheGoneTabsPane() => // B8
        Assert.Contains("bool Here(TabBase t) => !IsPopped(t) && ShownRules.SamePane(ShownRules.LayoutOf(ws), t.PaneId, pane ?? gone.PaneId);",
            Body(Read("ViewWindow.xaml.cs"), "static TabBase? Neighbor("));

    [Fact]
    public void Resume_HidesOnlyWhatNoPaneShows() => // B9
        Assert.Contains("if (t != _active && !(v == _ws && (t.PoppedOut || ShownHere(t)))) HideWindow(t);",
            Body(Read("ViewWindow.xaml.cs"), "void Resume()"));

    [Theory]
    [InlineData("ViewManager.Park.cs", "bool PutClosedInPlace(", "ShownRules.ShowWhereShown(host!, ws, closed, \"parked\")")]
    [InlineData("ViewManager.RestoreApps.cs", "bool Adopt(", "ShowRestored(host, ws, fresh, \"restore\")")]
    [InlineData("ViewManager.Restore.cs", "void JoinAt(", "ShowRestored(host!, ws, f.Tab, \"restore\")")]
    [InlineData("ViewManager.cs", "if (!TakePlaceholder(target, tab,", "ShowRestored(host, target, tab, cause)")]
    [InlineData("ViewManager.RestoreApps.cs", "void ShowRestored(", "ShownRules.ShowWhereShown(host, ws, tab, ")] // the quiet restores' one way in (PR 285)
    public void ShownElsewhere_IsShownInItsOwnPane(string file, string start, string call)
    {
        var body = Body(Read(file), start);
        Assert.Contains(call, body);
        Assert.DoesNotContain(".ShowTab(", body);
    }

    [Fact]
    public void ShowWhereShown_KeepsTheFocusedPaneForAnotherPanesTab()
    {
        var body = Body(Read("ShownRules.Views.cs"), "public static void ShowWhereShown(");
        Assert.Contains("if (ShowsInOtherPane(ws, tab)) host.PlaceShown();\n        else host.ShowTab(ws, tab, cause);", body);
    }

    [Fact]
    public void ShownRules_OnScreenFormsUseTheShownLayout()
    {
        var views = Read("ShownRules.Views.cs");
        Assert.Contains("PanePlacement.Effective(Settings.Current.SplitPanes, ws.Layout, ws.FocusedPane)", views);
        foreach (var start in new[] { "public static bool Shows(Workspace", "public static IEnumerable<TabBase> ShownTabs(",
            "public static Guid? OtherPaneOf(Workspace", "public static bool HostShows(" })
        {
            var line = views[views.IndexOf(start, StringComparison.Ordinal)..];
            line = line[..line.IndexOf(';')];
            Assert.Contains("LayoutOf(ws)", line);
            Assert.DoesNotContain("ws.Layout", line);
        }
    }

    // ── The placement path (review-250 Must 2: P1, P2, P3, P4, P8, P9) ──

    [Fact]
    public void PositionActive_OnePaneIsTodaysPlacement()
    {
        var code = Read("ViewWindow.xaml.cs");
        var body = Body(code, "void PositionActive(bool activate, bool focusedOnly)");
        Assert.Contains("if (bodies == null) { RemovePaneEdges(); PlaceShown(_active, tl, br, null, activate); return; }", body);
        Assert.Contains("PlaceShown(_active, Corner(focused.Left, focused.Top), Corner(focused.Right, focused.Bottom), focused, activate);", body);
        // Every shown window gets its edge blockers: an unconditional statement of PlaceShown, never inside an if (P3).
        var place = Body(code, "void PlaceShown(TabBase? tab,").Split('\n');
        var at = Array.FindIndex(place, l => l == "        PlaceEdges(win, tl, br, CropRules.TopEdgeCovered(cropped, _asked?.How, _noBar), regionOnly: clip != null && _asked?.How == FramelessHow);");
        Assert.True(at > 0, "PlaceEdges is not a statement of its own in PlaceShown");
        Assert.DoesNotMatch(@"^\s*(if|else|for|foreach|while)\b.*\)\s*$|^\s*else\s*$", place[at - 1]);
        Assert.Contains("void RaiseShown() { foreach (var w in ShownWindowsHere()) RaiseActive(w); }", code); // P9
        var panes = Read("ViewWindow.Panes.cs");
        Assert.Contains("ShownLayout() is Pane ? null", panes);
        Assert.Contains("if (win == _active) return _edges;", Body(panes, "EdgeBlockers EdgesFor("));
        Assert.Contains("ShownRules.ShownFocusedLast(ShownLayout(), _ws?.FocusedPane ?? Guid.Empty, _active, _ws?.PaneShown ?? NoPanes)\n"
            + "            .OfType<WindowTab>().Where(t => !t.Released).ToList();", panes); // P4
        // Each other pane's own window, clipped to its body, never taking the keyboard (P1, P2).
        Assert.Contains("PlaceShown(w, Corner(body.Left, body.Top), Corner(body.Right, body.Bottom), body, activate: false);",
            Body(panes, "void PlaceOtherPanes("));
    }

    [Fact]
    public void AdminWindows_GoIntoAPaneBodyInASplit() // P8
    {
        var body = Body(Read("ViewWindow.xaml.cs"), "void PlaceShownAdminWindows(");
        Assert.Contains("if (ShownHere(t) ||", body);
        Assert.Contains("if (bodies != null)\n                {\n                    var body = bodies[PanePlacement.AdminPane(ShownLayout(), bodies, v == _ws, t.PaneId)];\n"
            + "                    r = LayoutRect(t, Corner(body.Left, body.Top), Corner(body.Right, body.Bottom), body);\n                }\n                if (IsEmpty(r)) continue;", body);
    }

    [Fact]
    public void SourceText_DropsCommentsButNotStrings()
    {
        var code = "a(); // gone\nb(\"// kept\", '/', @\"x \"\" // kept\", $\"{c(\"/* kept */\") /* gone */}\"); /* gone\n */ d();\n";
        Assert.Equal("a(); \nb(\"// kept\", '/', @\"x \"\" // kept\", $\"{c(\"/* kept */\")  }\");   d();\n", SourceText.StripComments(code));
    }
}
