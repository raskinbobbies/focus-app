using FocusApp;
using Xunit;

namespace Focus.Tests;

public class CropRuleTests
{
    [Theory]
    [InlineData("Chrome_WidgetWin_1", 220, 220, true)]   // T3 Code, Brave: client reaches the top
    [InlineData("Chrome_WidgetWin_0", 100, 100, true)]
    [InlineData("Chrome_WidgetWin_1", 251, 220, false)]  // Electron with a native frame: DWM's caption above the client
    [InlineData("Notepad", 220, 220, false)]             // DWM draws its caption buttons
    [InlineData("CabinetWClass", 220, 220, false)]       // Explorer
    [InlineData("WindowsForms10.Window", 251, 220, false)]
    public void Only_chromium_windows_that_draw_their_own_bar_lose_the_frame(string cls, int clientTop, int visibleTop, bool expected) =>
        Assert.Equal(expected, CropRules.DrawsOwnFrame(cls, clientTop, visibleTop));

    static CropRules.Box R(int l, int t, int r, int b) => new(l, t, r, b);

    [Fact]
    public void Visible_region_cuts_the_invisible_borders()
    {
        // T3 Code at 120 DPI: borders 8/0/8/8 round a 1372 x 1406 frame.
        var rgn = CropRules.VisibleRegion(R(2614, 220, 4002, 1634), R(8, 0, 8, 8));
        Assert.Equal(R(8, 0, 1380, 1406), rgn);
    }

    [Fact]
    public void Visible_region_follows_a_window_cut_back_on_a_side()
    {
        // KeepOffResizeBorder took 8 px off the right: the app lays its frame out inside the smaller window, so its
        // right border moves in with it and is cut too.
        var rgn = CropRules.VisibleRegion(R(92, 50, 900, 658), R(8, 0, 8, 8));
        Assert.Equal(R(8, 0, 800, 600), rgn);
    }

    [Theory]
    [InlineData(100, 50, 52, 658)]    // width -48: the owner's crash (Focus being minimised, 2026-11-28)
    [InlineData(100, 50, 900, 10)]    // height -40
    [InlineData(100, 50, 52, 10)]     // both
    [InlineData(100, 50, 100, 658)]   // width 0
    [InlineData(100, 50, 900, 50)]    // height 0
    [InlineData(100, 50, 104, 658)]   // narrower than its borders
    public void Visible_region_of_a_window_with_no_room_is_empty_and_never_throws(int l, int t, int r, int b)
    {
        var rgn = CropRules.VisibleRegion(R(l, t, r, b), R(8, 0, 8, 8));
        Assert.True(rgn.IsEmpty);
        Assert.InRange(rgn.Left, 0, int.MaxValue);
        Assert.InRange(rgn.Top, 0, int.MaxValue);
    }

    [Fact]
    public void A_box_with_room_is_not_empty() => Assert.False(R(8, 0, 800, 600).IsEmpty);

    const long Now = 1_000_000;

    [Fact]
    public void A_no_crop_record_may_crop_again_once_the_region_is_gone() =>
        Assert.True(CropRules.MayCropAgain(canCrop: false, viaHelper: false, live: true, clearPending: false,
            frameOff: false, regionNow: false, now: Now, lastAt: 0));

    [Fact]
    public void Each_time_the_region_goes_but_not_more_often_than_the_gap()
    {
        // A Chromium app maximized while held, twice: the second give-up may crop again too...
        Assert.True(CropRules.MayCropAgain(false, false, true, false, false, false, Now, Now - CropRules.RecropGapMs));
        // ...but an app that sets its own region again straight away isn't cropped on and off at every layout.
        Assert.False(CropRules.MayCropAgain(false, false, true, false, false, false, Now, Now - CropRules.RecropGapMs + 1));
    }

    [Theory]
    [InlineData(true, false, true, false, false, false)]   // can crop already
    [InlineData(false, true, true, false, false, false)]   // admin window
    [InlineData(false, false, false, false, false, false)] // read back from disk
    [InlineData(false, false, true, true, false, false)]   // removal pending
    [InlineData(false, false, true, false, true, false)]   // frame still to set back
    [InlineData(false, false, true, false, false, true)]   // the app's region is on it
    public void Otherwise_it_stays_uncropped(bool canCrop, bool viaHelper, bool live, bool pending, bool frameOff, bool region) =>
        Assert.False(CropRules.MayCropAgain(canCrop, viaHelper, live, pending, frameOff, region, Now, 0));

    // ── Frame off with an unwritable attached-windows.json (AttachedWindow.TurnFrameOff) ──

    [Theory]
    [InlineData(0L, 0L, 100L, true)]          // never failed
    [InlineData(1000L, 0L, 1500L, false)]     // failed just now, nothing saved since: no flicker on every layout
    [InlineData(1000L, 1200L, 1500L, true)]   // a save worked since
    [InlineData(1000L, 900L, 11_000L, true)]  // FrameRetryMs later
    [InlineData(1000L, 900L, 10_999L, false)]
    public void FrameOffIsTriedAgainOnlyAfterASaveOrAWhile(long failedAt, long lastSavedAt, long now, bool tries) =>
        Assert.Equal(tries, CropRules.MayTryFrameOff(failedAt, lastSavedAt, now));

    // ── attached-windows.json after the start's restore (WindowGuard.RestoreFromFile) ──

    [Fact]
    public void StartKeepsTheFileForHiddenAdminWindowsWithoutRewritingIt() =>
        Assert.Equal(StartRecords.FileStep.KeepForHiddenAdmin, StartRecords.AfterRestore(false, 3, () => throw new Exception("not called")));

    [Fact]
    public void StartDeletesTheFileWithNothingToKeep() =>
        Assert.Equal(StartRecords.FileStep.Delete, StartRecords.AfterRestore(true, 0, () => throw new Exception("not called")));

    [Theory]
    [InlineData(true, StartRecords.FileStep.Keep)]
    [InlineData(false, StartRecords.FileStep.KeepStale)] // the old file still holds the kept records: deleted, a kill would orphan their windows
    public void StartKeepsTheFileWhenItHasRecordsToKeep(bool rewritten, StartRecords.FileStep step)
    {
        var tried = false;
        Assert.Equal(step, StartRecords.AfterRestore(true, 2, () => { tried = true; return rewritten; }));
        Assert.True(tried);
    }
}
