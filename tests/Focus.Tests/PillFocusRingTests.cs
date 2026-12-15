using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// The view-name pill must not show its keyboard focus ring after a rename (owner report, build fractal-c), while Tab
/// navigation and an F2 rename keep it.
public class PillFocusRingTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Ring_ShowsOnlyAfterAKeyboardStartedRename(bool byKeyboard, bool ring) =>
        Assert.Equal(ring, PillFocusRule.ShowRing(byKeyboard));

    [Fact]
    public void FocusGoesBackToThePill_OnlyIfItWasInTheRenameBox()
    {
        Assert.True(PillFocusRule.HandBackToPill(true));
        Assert.False(PillFocusRule.HandBackToPill(false)); // a click elsewhere already moved it
    }

    [Fact]
    public void EndRename_NeverFocusesThePillBare_AndOnlyF2StartsAKeyboardRename()
    {
        var src = Read("ViewWindow.xaml.cs");
        var end = Body(src, "void EndRename(bool commit)");
        Assert.Contains("FocusPillQuietly(PillFocusRule.ShowRing(_renameByKeyboard))", end);
        Assert.DoesNotContain("Pill.Focus()", end);
        // The one Pill.Focus() lives in the helper, with the ring style off unless the rule says show it.
        var quiet = Body(src, "void FocusPillQuietly(bool showRing)");
        Assert.Contains("if (!showRing) Pill.FocusVisualStyle = null;\n        try { Pill.Focus(); }\n        finally { if (!showRing) Pill.FocusVisualStyle = ring; }", quiet); // back for the next Tab, at once
        Assert.DoesNotContain("InvokeAsync", quiet);
        Assert.Equal(1, Count(src, "Pill.Focus()"));
        // F2 is the only keyboard start; menu, double-click, + New view and the tray use BeginRename().
        Assert.Equal(1, Count(src, "BeginRename(true)"));
        Assert.Contains("public void BeginRename() => BeginRename(false);", src);
        // The ring itself stays in the XAML (Tab).
        Assert.Contains("FocusVisualStyle=\"{StaticResource FocusRingRound}\"", Read("ViewWindow.xaml"));
    }

    static int Count(string s, string needle)
    {
        int n = 0, i = 0;
        while ((i = s.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
