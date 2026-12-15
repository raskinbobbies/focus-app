using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// A window whose content reaches its top (File Explorer's tab row) has no title bar to cut: it is never cropped, so
/// DWM's frame stays on and Windows' basic caption is never painted over it (owner, build fractal-i).
public class NoBarToCutTests
{
    [Theory]
    [InlineData(3, 3, true)]    // Explorer in the owner's log: crop 9,3,1358,1813 cut only its invisible borders
    [InlineData(0, 0, true)]    // no invisible top border, content from the first row
    [InlineData(1, 1, true)]
    [InlineData(34, 3, false)]  // a classic title bar below the border: cut as before
    [InlineData(4, 3, false)]   // one caption row: still a bar to cut
    public void Only_a_crop_that_cuts_more_than_the_invisible_top_border_has_a_bar(int cropTop, int bordersTop, bool none) =>
        Assert.Equal(none, CropRules.NoBarToCut(cropTop, bordersTop));

    [Theory]
    [InlineData(true, "cropped", true)]
    [InlineData(false, CropRules.NoBarHow, true)]  // its invisible top border lies under Focus's strip (review-288 M1)
    [InlineData(false, "title bar", false)]        // its top border lies past the body, its title bar shown
    [InlineData(false, "frameless", false)]
    [InlineData(false, null, false)]
    public void The_top_edge_is_blocked_when_cut_or_there_is_no_bar(bool cropped, string? how, bool covered) =>
        Assert.Equal(covered, CropRules.TopEdgeCovered(cropped, how));

    [Theory]
    [InlineData(null, true, true)]                 // its move posted (hung or in its tail): the ask was reset (sweep 3, 3)
    [InlineData(null, false, false)]
    [InlineData("title bar", true, false)]         // a how of its own wins
    [InlineData(CropRules.NoBarHow, false, true)]
    public void A_posted_no_bar_layout_keeps_its_top_edge_covered(string? how, bool noBar, bool covered) =>
        Assert.Equal(covered, CropRules.TopEdgeCovered(false, how, noBar));

    [Theory]
    [InlineData(false, false, false)]  // any other refusal: laid out with its bar, measured again
    [InlineData(true, false, true)]    // an earlier removal under way (issue #25)
    [InlineData(false, true, true)]    // refused for the hang only: WatchPosted's re-layout cuts it again (sweep 3, 1)
    [InlineData(true, true, true)]
    public void A_refused_crop_keeps_its_measurement_only_while_clearing_or_hung(bool clearPending, bool refusedHung, bool keeps) =>
        Assert.Equal(keeps, CropRules.KeepsMeasurement(clearPending, refusedHung));

    [Fact]
    public void The_layout_passes_the_top_edge_rule_to_the_edge_blockers()
    {
        var src = Read("ViewWindow.xaml.cs");
        Assert.Contains("PlaceEdges(win, tl, br, CropRules.TopEdgeCovered(cropped, _asked?.How, _noBar), regionOnly:", src);
        Assert.DoesNotContain("PlaceEdges(win, tl, br, cropped,", src);
        // EdgeBlockers probes and covers the top edge only for that flag.
        var edges = Read("EdgeBlockers.cs");
        Assert.Contains("Set(Top, visible.Left, visible.Top, visible.Right, cropped ? visible.Top + i.Top : visible.Top, z);", edges);
        Assert.Contains("Top = cropped ? Edge(", edges);
    }

    [Fact]
    public void The_logs_say_which_path_it_took()
    {
        Assert.Equal("pane layout [explorer] pane d6a02fc9 no title bar to cut, frame on, inside its body, one pane",
            "pane layout [explorer] pane d6a02fc9 " + PanePlacement.How(CropRules.NoBarHow, onePane: true, regionHides: true));
        Assert.Equal("frame on [explorer]: no title bar to cut (its content reaches its top): no region, placed inside its body",
            CropRules.FrameOnLine("explorer", CropRules.NoBarWhy));
    }

    static string Method(string src, string signature)
    {
        var start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature);
        var next = src.IndexOf("\n    bool ", start + signature.Length, StringComparison.Ordinal);
        return src[start..(next < 0 ? src.Length : next)];
    }

    [Fact]
    public void PlaceCropped_gives_up_before_any_frame_change_or_region()
    {
        var m = Method(Read("ViewWindow.xaml.cs"), "bool PlaceCropped(");
        var check = m.IndexOf("CropRules.NoBarToCut(c.Top, win.Saved.Borders().Top)) { _noBar = true; return false; }", StringComparison.Ordinal);
        Assert.True(check >= 0);
        Assert.True(check < m.IndexOf("win.Saved.ApplyCrop(", StringComparison.Ordinal));
        Assert.True(check < m.IndexOf("WindowOps.Place(", StringComparison.Ordinal)); // the move (review-290: posted when hung)
    }

    [Fact]
    public void PlaceActiveTab_keeps_the_frame_on_and_places_it_inside_its_area()
    {
        var m = Method(Read("ViewWindow.xaml.cs"), "bool PlaceActiveTab(");
        Assert.Contains("_noBar = false;", m);
        Assert.Contains("mayCrop && !_noBar && PlaceFrameless(win, tl, br, clip)", m);
        Assert.Contains("_noBar ? CropRules.NoBarWhy : _frameOnWhy", m);
        Assert.Contains("clip ?? (win.RegionHides && !_noBar ? null : AreaOf(tl, br))", m);
        Assert.Contains("_noBar ? CropRules.NoBarHow : \"title bar\"", m);
        Assert.True(m.IndexOf("_noBar = false;", StringComparison.Ordinal) < m.IndexOf("PlaceCropped(", StringComparison.Ordinal));
    }
}
