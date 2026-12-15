using FocusApp;
using Xunit;
using static FocusApp.PlacementRules;

namespace Focus.Tests;

public class PlacementRulesTests
{
    static readonly Edges Outer = new(100, 100, 900, 700);

    [Fact]
    public void BordersOfAnOrdinaryWindow()
    {
        // Windows 11 at 100%: 7 px invisible borders left, right and bottom, none at the top.
        Assert.Equal(new Edges(7, 0, 7, 7), Borders(Outer, new(107, 100, 893, 693), 96));
        // A window without invisible borders (DWM frame matches): none.
        Assert.Equal(new Edges(0, 0, 0, 0), Borders(Outer, Outer, 96));
    }

    [Fact]
    public void EmptyRectanglesGiveNone()
    {
        Assert.Null(Borders(Outer, new(0, 0, 0, 0), 96));            // DWM frame not there yet (never shown)
        Assert.Null(Borders(new(0, 0, 0, 0), new(107, 100, 893, 693), 96));
        Assert.Null(Borders(Outer, new(500, 400, 500, 400), 96));    // zero size
        Assert.Null(Borders(Outer, new(893, 693, 107, 100), 96));    // upside down
    }

    [Fact]
    public void NegativeBordersGiveNone()
    {
        // A stale frame from before a move: it sits outside the window rectangle.
        Assert.Null(Borders(Outer, new(50, 100, 893, 693), 96));
        Assert.Null(Borders(Outer, new(107, 100, 950, 693), 96));
        Assert.Null(Borders(Outer, new(107, 90, 893, 693), 96));
        Assert.Null(Borders(Outer, new(107, 100, 893, 750), 96));
    }

    [Fact]
    public void BordersOverTheCapGiveNone()
    {
        // 64 px at 96 DPI, 128 px at 192 DPI.
        Assert.NotNull(Borders(Outer, new(164, 100, 836, 636), 96));   // exactly the cap is allowed
        Assert.Null(Borders(Outer, new(165, 100, 893, 693), 96));
        Assert.Null(Borders(Outer, new(107, 165, 893, 693), 96));
        Assert.Null(Borders(Outer, new(107, 100, 835, 693), 96));
        Assert.Null(Borders(Outer, new(107, 100, 893, 635), 96));
        Assert.NotNull(Borders(Outer, new(165, 100, 893, 693), 192));
        Assert.Null(Borders(Outer, new(229, 100, 893, 693), 192));
        // A frame from a different (stale) spot of the same size, far away: none.
        Assert.Null(Borders(Outer, new(-31993, -32000, -31207, -31407), 96));
    }

    [Fact]
    public void TinyWindowsKeepTheirBorders()
    {
        // 40 x 20 px, borders wider than a quarter of it: still real.
        Assert.Equal(new Edges(8, 0, 8, 8), Borders(new(0, 0, 40, 20), new(8, 0, 32, 12), 96));
        Assert.Equal(new Edges(0, 0, 0, 0), Borders(Outer, Outer, 0)); // DPI unknown: read as 96
    }

    [Fact]
    public void OnlyAnAddedButtonCoversLaterJobs()
    {
        var last = new Dictionary<IntPtr, (long At, string Note)>();
        var h = new IntPtr(0x1234);
        // Job 1 runs while the window is hidden; job 2 (the recheck when it shows) was posted meanwhile.
        Record(last, h, at: 2, "taskbar: added when it shows", added: false);
        Assert.False(Covered(last, h, seq: 2, out _)); // job 2 runs: it adds the button
        Record(last, h, at: 3, "taskbar: button re-added", added: true);
        Assert.True(Covered(last, h, seq: 3, out var note)); // a duplicate queued before that AddTab started
        Assert.Equal("taskbar: button re-added", note);
        Assert.False(Covered(last, h, seq: 4, out _)); // one posted after it started runs
    }

    [Fact]
    public void AFailureForgetsAnEarlierAdd()
    {
        var last = new Dictionary<IntPtr, (long At, string Note)>();
        var h = new IntPtr(0x1234);
        Record(last, h, at: 5, "taskbar: button re-added", added: true);
        Record(last, h, at: 6, "taskbar: AddTab failed 0x80004005", added: false);
        Assert.Empty(last);
        Assert.False(Covered(last, h, seq: 6, out _));
        Assert.False(Covered(last, new IntPtr(0x9999), seq: 1, out _));
    }

    [Fact]
    public void CheapOwnerCheckOpensTheProcessOnlyNowAndThen()
    {
        Assert.Equal(false, SameOwnerCheap(42, 43, checkedAt: 0, now: 10));   // another pid: no need to ask
        Assert.Equal(true, SameOwnerCheap(42, 42, checkedAt: 0, now: OwnerCheckMs - 1));
        Assert.Null(SameOwnerCheap(42, 42, checkedAt: 0, now: OwnerCheckMs)); // read the start time again
    }

    // ───── A hidden view window whose monitor went away (sweep3 finding 3) ─────

    [Fact]
    public void OnlyAWindowShownFromHiddenOffEveryMonitorIsPlacedAgain()
    {
        Assert.True(ReplaceOnShow(wasHidden: true, minimised: false, onAMonitor: false));
        Assert.False(ReplaceOnShow(wasHidden: true, minimised: false, onAMonitor: true));
        Assert.False(ReplaceOnShow(wasHidden: false, minimised: false, onAMonitor: false)); // shown: Windows moved it
        Assert.False(ReplaceOnShow(wasHidden: true, minimised: true, onAMonitor: false));   // its restore place counts
    }

    static readonly Edges Work = new(0, 0, 1920, 1040), NoBorders = new(0, 0, 0, 0), Win11 = new(7, 0, 7, 7);

    [Fact]
    public void AWindowFromAMonitorOnTheRightThatIsGoneLandsInsideThePrimary()
    {
        var c = Clamp(new(2500, 200, 3300, 800), Work, Win11);
        Assert.Equal(new Edges(1920 + 7 - 800, 200, 1920 + 7, 800), c);
    }

    [Fact]
    public void AWindowFromAMonitorOnTheLeftThatIsGoneLandsInsideThePrimary()
    {
        var c = Clamp(new(-1500, -300, -700, 300), Work, Win11);
        Assert.Equal(new Edges(-7, 0, -7 + 800, 600), c);
    }

    [Fact]
    public void AWindowBiggerThanTheWorkAreaShrinksToItAndKeepsItsTopLeftOnScreen()
    {
        var c = Clamp(new(-3000, -100, 0, 2000), Work, NoBorders);
        Assert.Equal(Work, c);
    }

    [Fact]
    public void AWindowAlreadyInsideStaysWhereItIs()
    {
        var b = new Edges(100, 100, 900, 700);
        Assert.Equal(b, Clamp(b, Work, Win11));
    }

    [Fact]
    public void SameOwnerNeedsPidAndStartTime()
    {
        Assert.True(SameOwner(42, 1000, 42, 1000));
        Assert.False(SameOwner(42, 1000, 43, 1000)); // the handle went to another process
        Assert.False(SameOwner(42, 1000, 42, 2000)); // the pid went to a newer process
    }
}
