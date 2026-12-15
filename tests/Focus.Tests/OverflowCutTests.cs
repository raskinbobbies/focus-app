using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Cut app overflow at the pane edge (owner 2026-12-04, "Cut the overflow"): crop ∩ pane, window coordinates.
public class OverflowCutTests
{
    // Telegram's pane from the owner's log: body 1284,844 1276x536, asked 1275,813 1294x576, cropped 9/31/9/9.
    static readonly PxRect PaneBody = new(1284, 844, 1284 + 1276, 844 + 536);
    static readonly PxRect Asked = new(1275, 813, 1275 + 1294, 813 + 576);
    static readonly CropRules.Box Crop = new(9, 31, 1294 - 9, 576 - 9);

    static PxRect Sized(PxRect at, int w, int h) => new(at.Left, at.Top, at.Left + w, at.Top + h);

    [Fact]
    public void Fits_KeepsThePlainCrop()
    {
        Assert.Equal(Crop, PanePlacement.OverflowCut(Crop, Asked, Asked, PaneBody));
        Assert.Equal((0, 0), PanePlacement.Hidden(Crop, Asked, Asked, Crop));
    }

    [Fact]
    public void Taller_IsCutAtThePaneBottom()
    {
        var now = Sized(Asked, 1294, 640); // Telegram kept 640 px
        var cut = PanePlacement.OverflowCut(Crop, Asked, now, PaneBody);
        Assert.Equal(Crop, cut); // same top-left: the cut is the asked crop, its bottom on the pane's
        Assert.Equal(PaneBody.Bottom, now.Top + cut.Bottom);
        Assert.Equal((0, 64), PanePlacement.Hidden(Crop, Asked, now, cut));
    }

    [Fact]
    public void Wider_IsCutAtThePaneRight()
    {
        var now = Sized(Asked, 1400, 576);
        var cut = PanePlacement.OverflowCut(Crop, Asked, now, PaneBody);
        Assert.Equal(PaneBody.Right, now.Left + cut.Right);
        Assert.Equal((106, 0), PanePlacement.Hidden(Crop, Asked, now, cut));
    }

    [Fact]
    public void Both_AreCut()
    {
        var now = Sized(Asked, 1400, 700);
        var cut = PanePlacement.OverflowCut(Crop, Asked, now, PaneBody);
        Assert.Equal(new CropRules.Box(9, 31, PaneBody.Right - now.Left, PaneBody.Bottom - now.Top), cut);
        Assert.Equal((106, 124), PanePlacement.Hidden(Crop, Asked, now, cut));
    }

    [Fact]
    public void Moved_IsCutToThePaneOnEverySide()
    {
        var now = new PxRect(Asked.Left - 20, Asked.Top - 40, Asked.Right - 20, Asked.Bottom - 40); // up and left
        var cut = PanePlacement.OverflowCut(Crop, Asked, now, PaneBody);
        Assert.Equal(new CropRules.Box(PaneBody.Left - now.Left, PaneBody.Top - now.Top, Crop.Right, Crop.Bottom), cut);
        Assert.Equal(PaneBody.Left, now.Left + cut.Left);
        Assert.Equal(PaneBody.Top, now.Top + cut.Top); // never over its strip
    }

    [Fact]
    public void Outside_IsEmptyNeverInsideOut()
    {
        var now = new PxRect(-5000, Asked.Top, -5000 + Asked.Width, Asked.Bottom);
        var cut = PanePlacement.OverflowCut(Crop, Asked, now, PaneBody);
        Assert.True(cut.IsEmpty);
        Assert.True(cut.Right >= cut.Left && cut.Bottom >= cut.Top);
    }

    [Fact]
    public void Frameless_RegionIsCutTheSameWay()
    {
        var borders = new PxRect(7, 0, 7, 7);
        var (w, region) = PanePlacement.Frameless(PaneBody, borders);
        Assert.Equal(region, PanePlacement.OverflowCut(region, w, w, PaneBody)); // fits: its visible frame is the body
        var now = Sized(w, w.Width, w.Height + 100);
        var cut = PanePlacement.OverflowCut(region, w, now, PaneBody);
        Assert.Equal(PaneBody.Bottom, now.Top + cut.Bottom);
        Assert.Equal((0, 100), PanePlacement.Hidden(region, w, now, cut));
    }

    [Fact]
    public void Smaller_KeepsThePlainCropAndHidesNothing() // a maximum size (review-283 N1)
    {
        var now = Sized(Asked, 1200, 500);
        var cut = PanePlacement.OverflowCut(Crop, Asked, now, PaneBody);
        Assert.Equal(Crop, cut);
        Assert.Equal((0, 0), PanePlacement.Hidden(Crop, Asked, now, cut));
    }

    [Fact]
    public void LogLine_OncePerChange_ProcessNameOnly()
    {
        Assert.Equal("overflow cut [Telegram]: 0 x 64 px hidden", PanePlacement.OverflowLine("Telegram", (0, 64)));
        Assert.True(PanePlacement.OverflowDue(null, (0, 64)));
        Assert.False(PanePlacement.OverflowDue((0, 64), (0, 64)));
        Assert.True(PanePlacement.OverflowDue((0, 64), (0, 80)));
        Assert.False(PanePlacement.OverflowDue((0, 64), (0, 0))); // fits again: nothing written
        Assert.False(PanePlacement.OverflowDue(null, (0, 0)));
        Assert.True(PanePlacement.OverflowDue((0, 0), (0, 64))); // and a later overflow is written again
    }

    [Fact]
    public void Wiring_CutAfterTheMoveInBothCropModes_TitleBarModeHasNone()
    {
        var src = Read("ViewWindow.xaml.cs");
        var cropped = Body(src, "bool PlaceCropped(");
        Assert.True(cropped.IndexOf("CutOverflow(", StringComparison.Ordinal) > cropped.IndexOf("KeepCropAfterMove()", StringComparison.Ordinal));
        Assert.Contains("ApplyCrop(before)", cropped);
        var frameless = Body(src, "bool PlaceFrameless(");
        Assert.True(frameless.IndexOf("CutOverflow(", StringComparison.Ordinal) > frameless.IndexOf("KeepCropAfterMove()", StringComparison.Ordinal));
        Assert.Contains("ApplyCrop(before, whole:", frameless);
        var active = Body(src, "bool PlaceActiveTab(");
        Assert.Contains("win.OverflowCut = null;", active);
        // Admin and Hands off windows: nothing read before the cut is asked.
        var cut = Body(src, "bool CutOverflow(");
        Assert.True(cut.IndexOf("HandsOff.Pid", StringComparison.Ordinal) < cut.IndexOf("GetWindowRect", StringComparison.Ordinal));
        Assert.Contains("win.Saved.ViaHelper", cut);
        // The glitch self-check doesn't report a window whose overflow is cut.
        Assert.Contains("tab.OverflowCut != null", Read("Glitch.cs"));
    }
}
