using Xunit;
using static Focus.Tests.RestoreListedTests;

namespace Focus.Tests;

/// review-261 L1: restore's pane-aware "on screen" survives later merges of main into feat/fractal.
public class MergePaneOnScreenTests
{
    // A merge of main into feat/fractal must keep restore's pane-aware "on screen" (main's own lines read only the
    // focused pane's tab: a restored window in another pane would stay hidden).
    [Theory]
    [InlineData("bool Adopt(", "var onScreen = ShownRules.HostShows(host, ws, tab);")]
    [InlineData("bool TakePlaceholder(", "onScreen = waiting.Any(t => ShownRules.HostShows(host, ws, t));")]
    public void RestoreOnScreen_IsPaneAware(string start, string line)
    {
        var body = Body(Read("ViewManager.RestoreApps.cs"), start);
        Assert.Contains(line, body);
        Assert.DoesNotContain("host.ActiveTab", body);
        Assert.DoesNotContain("host?.ActiveTab", body);
    }
}
