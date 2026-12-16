using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Which pane a tab joining a view goes to (fractal PR 6, review M2). With one pane every choice is that pane, so
/// joins behave as before; with a split, a new window takes its opener's pane, everything else the focused pane, and
/// restore and pop-in their own pane while it is still there.
public class PaneChoiceTests
{
    sealed record T(string Name);
    static readonly T A = new("a"), B = new("b");
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003"), Gone = new("00000000-0000-0000-0000-0000000000ff");
    static readonly SplitNode One = new Pane(P1);
    static readonly SplitNode Three = new Split(SplitDir.Horizontal, 0.5, new Pane(P1),
        new Split(SplitDir.Vertical, 0.5, new Pane(P2), new Pane(P3)));
    static readonly Guid[] Any = [Guid.Empty, P1, P2, P3, Gone];

    [Fact]
    public void OnePane_EveryChoiceIsThatPane()
    {
        foreach (var focused in Any)
        {
            Assert.Equal(P1, PaneChoice.Focused(One, focused));
            Assert.Equal(P1, PaneChoice.Back(One, focused));
            Assert.Equal(P1, PaneChoice.NewWindow(One, focused, null));
            foreach (var opener in Any) Assert.Equal(P1, PaneChoice.NewWindow(One, focused, opener));
            var map = new Dictionary<Guid, T>();
            Assert.Equal(P1, PaneChoice.EmailPicked(One, focused, map, A));
            Assert.Empty(map);
        }
    }

    [Fact]
    public void NewWindow_JoinsItsOpenersPane()
    {
        Assert.Equal(P3, PaneChoice.NewWindow(Three, P2, P3));
        Assert.Equal(P1, PaneChoice.NewWindow(Three, P2, P1));
        Assert.Equal(P2, PaneChoice.NewWindow(Three, P2, P2));
    }

    [Fact]
    public void NewWindow_NoOpenerOrItsPaneGone_JoinsTheFocusedPane()
    {
        Assert.Equal(P2, PaneChoice.NewWindow(Three, P2, null));
        Assert.Equal(P3, PaneChoice.NewWindow(Three, P3, Gone));
        Assert.Equal(P3, PaneChoice.NewWindow(Three, P3, Guid.Empty));
        Assert.Equal(P1, PaneChoice.NewWindow(Three, Gone, null)); // the focused pane is gone too: the first
    }

    [Fact]
    public void Opener_IsTheFocusedPanesTabFirst_ElseAnotherShownTabOfThatApp()
    {
        bool App(T t) => t != B;
        Assert.Equal(A, PaneChoice.Opener(A, [B, A], App)); // the active tab is the app's
        Assert.Equal(A, PaneChoice.Opener(B, [B, A], App)); // it isn't: another pane's
        Assert.Equal(A, PaneChoice.Opener(null, [A], App));
        Assert.Null(PaneChoice.Opener(B, [B], App)); // no shown tab is that app's
        Assert.Null(PaneChoice.Opener<T>(null, [], App));
        // Two shown tabs of the app: the focused pane's (active) wins over the first (review-249b Low 2).
        Assert.Equal(B, PaneChoice.Opener(B, [A, B], _ => true));
    }

    [Fact]
    public void Focused_IsTheFocusedPaneElseTheFirst()
    {
        Assert.Equal(P2, PaneChoice.Focused(Three, P2));
        Assert.Equal(P3, PaneChoice.Focused(Three, P3));
        Assert.Equal(P1, PaneChoice.Focused(Three, Gone));
        Assert.Equal(P1, PaneChoice.Focused(Three, Guid.Empty));
    }

    [Fact]
    public void Back_IsTheSavedPaneElseTheFirst_NeverTheFocused()
    {
        Assert.Equal(P3, PaneChoice.Back(Three, P3));
        Assert.Equal(P2, PaneChoice.Back(Three, P2));
        Assert.Equal(P1, PaneChoice.Back(Three, Gone));
        Assert.Equal(P1, PaneChoice.Back(Three, Guid.Empty));
    }

    [Fact]
    public void EmailPicked_GoesToTheFocusedPane_AndLeavesAnyOther()
    {
        var map = new Dictionary<Guid, T> { [P1] = A, [P3] = B };
        Assert.Equal(P2, PaneChoice.EmailPicked(Three, P2, map, A));
        Assert.Equal([P3], map.Keys.ToArray()); // P1 showed the email: it shows nothing now; P3's tab stays
        Assert.Equal(B, map[P3]);
        map = new Dictionary<Guid, T> { [P1] = A };
        Assert.Equal(P1, PaneChoice.EmailPicked(Three, Gone, map, A)); // the focused pane is gone: the first
        Assert.Single(map); // its own pane's entry is not another pane's
    }

    // ── The join paths need WPF: their source is checked for the rule each one uses.

    static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");
    // Comments go first: a commented-out call must not count as wired (review-249 B1, B6).
    static string Read(string file) => Regex.Replace(Regex.Replace(
        File.ReadAllText(Path.Combine(Src(), file)).Replace("\r\n", "\n"), @"/\*.*?\*/", "", RegexOptions.Singleline), "//.*", "");

    /// The body of the first member whose declaration line starts with head, up to the next member at its indentation.
    static string Body(string file, string head)
    {
        var text = Read(file);
        var m = Regex.Match(text, $@"\n([ \t]*){head}[^\n]*\n");
        Assert.True(m.Success, $"{head} not found in {file}");
        // An expression-bodied member has no closing brace: up to the next ';' that ends a line.
        var end = Regex.Match(text[(m.Index + m.Length)..], m.Value.TrimEnd().EndsWith("=>") ? @";\n" : $@"\n{m.Groups[1].Value}\}}");
        Assert.True(end.Success);
        return text.Substring(m.Index, m.Length + end.Index);
    }

    [Theory]
    [InlineData("ViewManager.cs", @"void AddWindowNow\(", "ShownRules.JoinedFrom(target, tab, opener);")]
    [InlineData("ViewManager.cs", @"public bool AddWindow\(", "AddWindowNow(hwnd, target, tagEmail, area, viaHelper, quiet, cause, opener)")]
    [InlineData("ViewManager.NewWindows.cs", @"void NoteCreated\(", "Opener = OpenerIn(front, pid)")]
    [InlineData("ViewManager.NewWindows.cs", @"void NoteShownByOther\(", "Opener = _crossOpener")]
    [InlineData("ViewManager.NewWindows.cs", @"async Task JoinCross\(", "opener: b.Opener")]
    [InlineData("ViewManager.TabMoves.cs", @"public void AddTab\(", "ShownRules.MovedIn(to, tab);")]
    [InlineData("ViewManager.Restore.cs", @"void JoinAt\(", "ShownRules.Back(ws, f.Tab, tab.PaneId);")]
    [InlineData("ViewManager.Outlook.cs", @"void ShowFound\(", "ShownRules.EmailPicked(f.Ws, f.Tab);")]
    [InlineData("ViewWindow.PopOut.cs", @"void PopIn\(", "ShownRules.Back(ws, t, t.PaneId);")]
    [InlineData("ViewWindow.xaml.cs", @"void OpenWebTab\(", "ShownRules.JoinedFrom(ws, t, opener);")]
    // The opener's wiring (review-249 B7, B8, B9 and Low 2): with one pane none of it changes what you see.
    [InlineData("ViewManager.NewWindows.cs", @"void NoteForeground\(", "if (held != null) _crossOpener = heldTab;")]
    // review-249b Low 1 and 3: a stale opener goes, and an admin opener lasts 5 minutes.
    [InlineData("ViewManager.NewWindows.cs", @"void NoteForeground\(",
        "else if (_crossOpener != null && !Views.Any(v => v.Tabs.Contains(_crossOpener))) _crossOpener = null;")]
    [InlineData("ViewManager.NewWindows.cs", @"TabBase\? TakeAdminOpener\(",
        "_adminOpeners.Remove(hwnd, out var o) && Environment.TickCount64 - o.At < AdminOpenerMs ? o.Tab : null")]
    [InlineData("ViewManager.NewWindows.cs", @"async void JoinLater\(", "OfferAdminJoin(hwnd, b.Pid, target, b.Opener);")]
    [InlineData("ViewManager.NewWindows.cs", @"void OfferAdminJoin\(", "if (opener != null) _adminOpeners[hwnd] = (opener, now);")]
    [InlineData("ViewManager.Helper.cs", @"async void OnHelperDropped\(", "manual: true, opener: TakeAdminOpener(hwnd));")]
    [InlineData("ShownRules.Views.cs", @"public static void JoinedFrom\(", "opener != null && ws.Tabs.Contains(opener) ? PaneOf(ws.Layout, opener.PaneId) : null")]
    public void EachJoinPath_SetsItsPane(string file, string member, string call) =>
        Assert.Contains(call, Body(file, member));

    [Fact]
    public void OpenerIn_IsTheOpenerRule() => // review-249 B7: the whole body is the pure rule, tested above
        Assert.Matches(@"static TabBase\? OpenerIn\(Workspace ws, uint pid\) =>\s*PaneChoice\.Opener\(ws\.ActiveTab, ShownRules\.ShownTabs\(ws\),",
            Read("ViewManager.NewWindows.cs"));

    [Fact]
    public void NewWindowJoin_PassesItsOpener_AndASortRuleStillComesFirst()
    {
        var text = Read("ViewManager.NewWindows.cs");
        var rule = text.IndexOf("if (await SortByRule(hwnd, b) || b.RuleOnly) return;", StringComparison.Ordinal);
        var join = text.IndexOf("AddWindow(hwnd, target, cause: \"new window joined\", opener: b.Opener);", StringComparison.Ordinal);
        Assert.True(rule > 0 && join > rule);
        Assert.DoesNotContain("opener:", Read("ViewManager.SortRules.cs")); // a rule's join takes the focused pane
        Assert.DoesNotContain("opener:", Read("ViewManager.BrowserTabs.cs"));
    }

    [Fact]
    public void EmailPanel_PickTakesTheFocusedPane()
    {
        var text = Read("ViewWindow.xaml.cs");
        var pick = text.IndexOf("if (list == Emails && _ws != null && !IsPopped(t)) ShownRules.EmailPicked(_ws, t);", StringComparison.Ordinal);
        Assert.True(pick > 0 && pick < text.IndexOf("Activate(t);", pick, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("win")]
    [InlineData("closed")]
    [InlineData("web")]
    public void MoveToView_TakesTheTargetsFocusedPane_AfterTheSourceLetsGo(string tab)
    {
        // review-248 Low 1. After TabGone: the source picks the neighbour in the pane the tab left.
        var body = Body("ViewManager.cs", @"void MoveTab\(TabBase tab");
        var gone = body.IndexOf($"TabGone(from, {tab});", StringComparison.Ordinal);
        var moved = body.IndexOf($"ShownRules.MovedIn(to, {tab});", StringComparison.Ordinal);
        var added = body.IndexOf($"to.Tabs.Add({tab});", StringComparison.Ordinal);
        Assert.True(gone > 0 && moved > gone && added > moved, $"{gone} {moved} {added}");
    }

    [Fact]
    public void ReopenedView_PutsEachTabBackInItsPane()
    {
        var text = Read("ViewManager.cs");
        var back = text.IndexOf("ShownRules.Back(ws, tab, tab.PaneId);", StringComparison.Ordinal);
        Assert.True(back > 0 && back < text.IndexOf("ws.Tabs.Add(tab);", back, StringComparison.Ordinal));
    }
}
