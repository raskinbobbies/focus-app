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
}
