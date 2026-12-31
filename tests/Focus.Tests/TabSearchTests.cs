using FocusApp;
using Xunit;
using static FocusApp.TabSearch;

namespace Focus.Tests;

public class TabSearchTests
{
    sealed record T(string Name, string? Title, string View, params string?[] Others);

    static List<string> Names(IEnumerable<T> tabs, string q, string current = "", int max = MaxRows) =>
        Find(tabs, t => t.Title, t => t.Others, t => t.View == current, q, max).Select(t => t.Name).ToList();

    [Fact]
    public void RanksTitleStartBeforeContainsBeforeOtherNames()
    {
        Assert.Equal(TitleStarts, Rank("Budget 2027.xlsx - Excel", [], "budget"));
        Assert.Equal(TitleContains, Rank("Q3 Budget - Excel", [], "BUDGET"));
        Assert.Equal(OtherContains, Rank("Inbox", ["https://mail.example.com/budget"], "budget"));
        Assert.Equal(NoMatch, Rank("Inbox", ["https://example.com", null, ""], "budget"));
    }

    [Fact]
    public void EmptyOrBlankQueryMatchesNothing()
    {
        Assert.Equal(NoMatch, Rank("Anything", [], ""));
        Assert.Equal(NoMatch, Rank("Anything", [], "   "));
        Assert.Empty(Names([new("a", "Anything", "V")], " "));
    }

    [Fact]
    public void QueryAndTitleAreTrimmed()
    {
        Assert.Equal(TitleStarts, Rank("  Report", [], " rep "));
        Assert.Equal(NoMatch, Rank(null, [], "x"));
    }

    [Fact]
    public void BestRankFirstThenCurrentViewThenGivenOrder()
    {
        var tabs = new List<T>
        {
            new("contains-other", "My report", "Other"),
            new("other-name", "Sheet1", "Work", @"C:\docs\report.xlsx"),
            new("starts-other", "Report A", "Other"),
            new("contains-work", "Weekly report", "Work"),
            new("starts-work", "Report B", "Work"),
            new("starts-other-2", "report C", "Other"),
            new("none", "Inbox", "Work"),
        };
        Assert.Equal(["starts-work", "starts-other", "starts-other-2", "contains-work", "contains-other", "other-name"],
            Names(tabs, "report", current: "Work"));
        // No current view: just rank, then the given order.
        Assert.Equal(["starts-other", "starts-work", "starts-other-2", "contains-other", "contains-work", "other-name"],
            Names(tabs, "report"));
    }

    [Fact]
    public void CapsTheRows()
    {
        var tabs = Enumerable.Range(0, 50).Select(i => new T($"t{i}", $"Tab {i}", "V")).ToList();
        Assert.Equal(MaxRows, Names(tabs, "tab").Count);
        Assert.Equal(["t0", "t1", "t2"], Names(tabs, "tab", max: 3));
        Assert.Empty(Names(tabs, "tab", max: -1));
    }

    [Fact]
    public void StepSkipsRowsThatCantBePicked()
    {
        bool[] rows = [true, false, true, true];          // a view, the heading, two tabs
        Assert.Equal(2, Step(0, 1, rows));                 // down from the view: past the heading
        Assert.Equal(0, Step(2, -1, rows));                // up from the first tab: past the heading
        Assert.Equal(0, Step(3, 1, rows));                 // wraps round
        Assert.Equal(3, Step(0, -1, rows));
    }

    [Fact]
    public void StepFromNoneStartsAtTheFirstOrLastPickable()
    {
        bool[] headingFirst = [false, true, true];
        Assert.Equal(1, Step(-1, 1, headingFirst));        // no view matched: the first tab, not the heading
        Assert.Equal(2, Step(-1, -1, headingFirst));
        Assert.Equal(1, Step(7, 1, headingFirst));         // a stale index counts as none
    }

    [Fact]
    public void StepWithNothingPickableIsNone()
    {
        Assert.Equal(-1, Step(0, 1, []));
        Assert.Equal(-1, Step(0, 1, [false, false]));
        Assert.Equal(0, Step(0, 1, [true]));               // a single row stays
    }

    [Fact]
    public void ProcessAndAppNamesMatchEvenWhenTitleDoesNot()
    {
        string[] others = ["AI", "T3 Code (Beta)", "T3 Code (Beta).exe"];
        Assert.Equal(OtherContains, Rank("No project / Finding new things to build", others, "t3"));
        Assert.Equal(OtherContains, Rank("No project / Finding new things to build", others, "T3 Code"));
    }

    [Fact]
    public void MultiWordCrossFieldQueriesMatchAllTokens()
    {
        Assert.Equal(AllTokens, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3 build"));
        Assert.Equal(AllTokens, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "ai t3"));
        Assert.Equal(AllTokens, Rank("General Chat", ["Maple", "Discord", "Discord.exe"], "maple chat"));
        Assert.Equal(AllTokens, Rank("Inbox - Gmail", ["Work", "brave", "Brave"], "brave gmail"));
        Assert.Equal(NoMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3 missing"));
    }

    [Fact]
    public void CompactMatchFindsSpaceAndSeparatorStrippedQueries()
    {
        Assert.Equal(CompactMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3code"));
        Assert.Equal(CompactMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3-code"));
        Assert.Equal(CompactMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3code build"));
        Assert.Equal(CompactMatch, Rank("Program.cs", ["Work", "Code", "VS Code"], "vscode"));
        Assert.Equal(CompactMatch, Rank("Standup", ["Work", "ms-teams", "Teams"], "msteams"));
        Assert.Equal(CompactMatch, Rank("Alpha", ["T3 Code (Beta)"], "a t3code"));
        Assert.Equal(NoMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3code nope"));
        Assert.Equal(NoMatch, Rank("Anything", ["Other"], "---"));
        Assert.Equal(NoMatch, Rank("Inbox - Gmail", ["Work", "brave", "Brave"], "-a"));
        Assert.Equal(NoMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "a -"));
        Assert.Equal(NoMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3 ---"));
        Assert.Equal(NoMatch, Rank("No project / Finding new things to build", ["AI", "T3 Code (Beta)"], "t3 -a"));
    }

    [Theory]
    [InlineData("WINWORD.EXE", "Word")]
    [InlineData("winword", "Word")]
    [InlineData("EXCEL", "Excel")]
    [InlineData("EXCEL.EXE", "Excel")]
    [InlineData("POWERPNT.EXE", "PowerPoint")]
    [InlineData("OUTLOOK.EXE", "Outlook")]
    [InlineData("msedge.exe", "Edge")]
    [InlineData("Code.exe", "VS Code")]
    [InlineData("brave.exe", "Brave")]
    [InlineData("chrome", "Chrome")]
    [InlineData("firefox.exe", "Firefox")]
    [InlineData("WindowsTerminal.exe", "Terminal")]
    [InlineData("wt", "Terminal")]
    [InlineData("explorer.exe", "File Explorer")]
    [InlineData("ms-teams.exe", "Teams")]
    [InlineData("Teams", "Teams")]
    [InlineData("Slack.exe", "Slack")]
    [InlineData("Discord.exe", "Discord")]
    [InlineData("Notion.exe", "Notion")]
    [InlineData("Obsidian.exe", "Obsidian")]
    [InlineData("Spotify.exe", "Spotify")]
    [InlineData(@"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE", "Word")]
    [InlineData("T3 Code (Beta).exe", null)]
    [InlineData("?", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void FriendlyAppNameMapsKnownExecutablesAndReturnsNullForUnknown(string? input, string? expected) =>
        Assert.Equal(expected, FriendlyAppName(input));

    [Fact]
    public void RankOrderingPrefersExactOverTokensOverCompact()
    {
        Assert.True(TitleStarts < TitleContains
            && TitleContains < OtherContains
            && OtherContains < AllTokens
            && AllTokens < CompactMatch);

        var tabs = new List<T>
        {
            new("compact", "Beta notes", "V", "T3 Code"),
            new("tokens", "Beta notes", "V", "t3code"),
            new("other", "Notes", "V", "t3code beta app"),
            new("contains", "My t3code beta notes", "V"),
            new("starts", "T3code beta notes", "V"),
            new("none", "Unrelated", "V", "Other"),
        };
        Assert.Equal(["starts", "contains", "other", "tokens", "compact"], Names(tabs, "t3code beta"));
    }

    [Fact]
    public void QuickSwitcherWiresAppMetadataViewNameAndSafeBackgroundTitleRefresh()
    {
        var src = SourceText.Read("QuickSwitcher.xaml.cs");

        var otherNames = SourceText.Body(src, "static IEnumerable<string?> OtherNames(TabBase t, Workspace ws)");
        Assert.Contains("ViewName(ws)", otherNames);
        Assert.Contains("w.Process", otherNames);
        Assert.Contains("w.ExeFile", otherNames);
        Assert.Contains("TabSearch.FriendlyAppName(", otherNames);
        Assert.Contains("c.App", otherNames);
        Assert.Contains("RestoreListed.Tab(Settings.Current.HandsOffApps, c.Window?.Exe, c.App)", otherNames);
        Assert.Contains("c.AppName", otherNames);
        Assert.Contains("TabSearch.FriendlyAppName(c.Window?.Exe)", otherNames);
        Assert.True(otherNames.IndexOf("RestoreListed.Tab(Settings.Current.HandsOffApps, c.Window?.Exe, c.App)", StringComparison.Ordinal)
            < otherNames.IndexOf("c.AppName", StringComparison.Ordinal));

        var tabRows = SourceText.Body(src, "List<SwitcherItem> TabRows(string q)");
        Assert.Contains("OtherNames(m.Tab, m.Ws)", tabRows);

        var refresh = SourceText.Body(src, "void RefreshBackgroundTabTitles()");
        Assert.Contains("w.Released", refresh);
        Assert.Contains("w.GivenBack", refresh);
        Assert.Contains("w.HelperStopped", refresh);
        Assert.Contains("w.Saved.ViaHelper", refresh);
        Assert.Contains("Settings.Current.HandsOffApps", refresh);
        Assert.Contains("Native.GetPid(w.Hwnd)", refresh);
        Assert.Contains("pid != w.Saved.Pid", refresh);
        Assert.Contains("HandsOff.LookPid(pid, w.Saved.Pid) != ZSeen.Fine", refresh);
        Assert.Contains("Native.IsWindow(w.Hwnd)", refresh);
        Assert.Contains("w.RefreshTitle()", refresh);
        // Hands-off and live PID ownership checks must run before Native.IsWindow / RefreshTitle.
        Assert.True(refresh.IndexOf("Settings.Current.HandsOffApps", StringComparison.Ordinal)
            < refresh.IndexOf("Native.GetPid(w.Hwnd)", StringComparison.Ordinal));
        Assert.True(refresh.IndexOf("HandsOff.LookPid(pid, w.Saved.Pid) != ZSeen.Fine", StringComparison.Ordinal)
            < refresh.IndexOf("Native.IsWindow(w.Hwnd)", StringComparison.Ordinal));

        // Called once on search open and cycle->search transition, never on every keystroke in Rebuild or Filter_TextChanged.
        var ctor = SourceText.Body(src, "public QuickSwitcher(ViewManager views, List<Workspace>? order");
        Assert.Contains("if (!Cycling) RefreshBackgroundTabTitles();", ctor);
        Assert.True(ctor.IndexOf("RefreshBackgroundTabTitles()", StringComparison.Ordinal)
            < ctor.IndexOf("Rebuild()", StringComparison.Ordinal));

        var startSearch = SourceText.Body(src, "void StartSearch(string text)");
        Assert.Contains("RefreshBackgroundTabTitles();", startSearch);
        Assert.True(startSearch.IndexOf("RefreshBackgroundTabTitles()", StringComparison.Ordinal)
            < startSearch.IndexOf("Insert(text)", StringComparison.Ordinal));

        var rebuild = SourceText.Body(src, "void Rebuild()");
        Assert.DoesNotContain("RefreshBackgroundTabTitles", rebuild);
        var filterChanged = SourceText.Body(src, "void Filter_TextChanged(");
        Assert.DoesNotContain("RefreshBackgroundTabTitles", filterChanged);
    }
}
