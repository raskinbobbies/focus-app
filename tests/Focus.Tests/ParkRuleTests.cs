using System.Text.Json;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Decision 17: what Park may close, its toast, the order Resume reopens in, and the saved flag.
public class ParkRuleTests
{
    // ── What may be closed ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APageIsNeverClosedOnlySuspended(bool restorable) =>
        Assert.Equal(ParkStep.SuspendPage, ParkRule.StepFor(ParkTabKind.Web, elevated: false, restorable));

    [Theory]
    [InlineData(ParkTabKind.OfficeFile)]
    [InlineData(ParkTabKind.Email)]
    public void AFileOrEmailFocusCanReopenClosesOnlyIfSaved(ParkTabKind kind) =>
        Assert.Equal(ParkStep.CloseIfSaved, ParkRule.StepFor(kind, elevated: false, restorable: true));

    [Theory]
    [InlineData(ParkTabKind.OfficeFile)]
    [InlineData(ParkTabKind.Email)]
    public void AnAdminWindowIsNeverClosed(ParkTabKind kind) =>
        Assert.Equal(ParkStep.Keep, ParkRule.StepFor(kind, elevated: true, restorable: true));

    [Fact]
    public void AWorkbookWithNoPathFocusMayOpenStaysOpen() =>
        Assert.Equal(ParkStep.Keep, ParkRule.StepFor(ParkTabKind.OfficeFile, elevated: false, restorable: false));

    [Fact]
    public void AFileShownInTwoTabsStaysOpen() =>
        Assert.Equal(ParkStep.Keep, ParkRule.StepFor(ParkTabKind.OfficeFile, elevated: false, restorable: true, sharedPath: true));

    [Theory]
    [InlineData(ParkTabKind.Compose)]
    [InlineData(ParkTabKind.Other)]
    public void ComposeWindowsAndOtherAppsStayHeld(ParkTabKind kind) =>
        Assert.Equal(ParkStep.Keep, ParkRule.StepFor(kind, elevated: false, restorable: true));

    // ── Toast ──

    [Fact]
    public void ToastNamesTheView() => Assert.Equal("Parked “Work”.", ParkRule.Toast("Work", 0, 0, 0));

    [Fact]
    public void ToastSaysWhatStayedOpen() =>
        Assert.Equal("Parked “Work”. Kept 2 unsaved files and 1 unsent email open.", ParkRule.Toast("Work", 2, 1, 0));

    [Fact]
    public void ToastSaysWhatCouldntBeClosed() =>
        Assert.Equal("Parked “Work”. Kept 1 unsaved file open. 2 tabs couldn't be closed, so they stay open.",
            ParkRule.Toast("Work", 1, 0, 2));

    [Fact]
    public void AskedTextSaysWhereTheWindowWent() =>
        Assert.Equal("Excel asked about “Book2.xlsx” before closing, so it's on the desktop to answer. Its tab in “Work” brings it back.",
            ParkRule.AskedText("Excel", "Book2.xlsx", "Work"));

    // ── Resume ──

    [Fact]
    public void ResumeReopensInTabOrderActiveFirst() =>
        Assert.Equal([3, 0, 1], ParkRule.ResumeOrder([true, true, false, true], activeIndex: 3));

    [Fact]
    public void ResumeWithAnActiveTabThatWasntParkedKeepsTabOrder() =>
        Assert.Equal([0, 3], ParkRule.ResumeOrder([true, false, false, true], activeIndex: 1));

    [Fact]
    public void ResumeWithNoActiveTabKeepsTabOrder() =>
        Assert.Equal([1, 2], ParkRule.ResumeOrder([false, true, true], activeIndex: -1));

    [Theory]
    [InlineData(false, 1, true)]
    [InlineData(false, 0, false)] // nowhere to switch to
    [InlineData(true, 3, false)] // already parked
    public void ParkNeedsAnotherViewThatIsntParked(bool parked, int others, bool can) =>
        Assert.Equal(can, ParkRule.CanPark(parked, others));

    // ── Saved flag ──

    // The shape Store and SavedTab use: an optional bool? written only when parked.
    sealed record Saved(string Name, bool? Parked = null);

    static bool RoundTrip(bool parked) =>
        ParkRule.LoadFlag(JsonSerializer.Deserialize<Saved>(JsonSerializer.Serialize(new Saved("v", ParkRule.SaveFlag(parked))))!.Parked);

    [Fact]
    public void ParkedSurvivesASaveAndLoad()
    {
        Assert.True(RoundTrip(true));
        Assert.False(RoundTrip(false));
    }

    [Fact]
    public void NotParkedIsntWrittenSoOlderFilesStayAsTheyWere()
    {
        Assert.Null(ParkRule.SaveFlag(false));
        Assert.False(ParkRule.LoadFlag(JsonSerializer.Deserialize<Saved>("""{"Name":"v"}""")!.Parked));
    }

    // ── A workspaces.json read late (#127): the flag goes with its view ──

    sealed record View(Guid Id, bool Parked, List<AppWindowKey?> Tabs, bool Default = false);

    static List<View> Merge(List<View> mine, List<View> late) =>
        LateViews.Merge(mine, late, v => v.Id, v => v.Default, v => v.Tabs, (v, t) => v with { Tabs = t }, t => t, _ => false);

    [Fact]
    public void LateMergeKeepsEachViewsParkedFlag()
    {
        var notepad = new AppWindowKey(@"C:\Windows\notepad.exe", "Notepad", "a.txt", null, null, null);
        var mine = new View(Guid.NewGuid(), Parked: false, [notepad]);
        var late = new View(Guid.NewGuid(), Parked: true, [notepad, null]); // null: a web tab
        var merged = Merge([mine], [late]);
        // The late view loses its gone look-alike of my window, but not its flag; mine stays unparked.
        Assert.Equal([(mine.Id, false, 1), (late.Id, true, 1)], merged.Select(v => (v.Id, v.Parked, v.Tabs.Count)));
    }

    [Fact]
    public void LateViewWithMyIdIsMineSoMyParkedFlagWins()
    {
        var id = Guid.NewGuid();
        var merged = Merge([new View(id, Parked: false, [])], [new View(id, Parked: true, [])]);
        Assert.False(Assert.Single(merged).Parked);
    }

    [Theory]
    [InlineData(40u, 1000L, 40u, 1000L, true)]   // the same process
    [InlineData(40u, 1000L, 40u, 2000L, false)]  // the pid was reused by a newer process
    [InlineData(40u, 1000L, 41u, 1000L, false)]  // the window moved to another process (a reused handle)
    [InlineData(40u, 0L, 40u, 0L, false)]        // start time unknown: not trusted
    [InlineData(40u, 1000L, 40u, 0L, false)]     // can't read it now (quit, or on the Hands off list)
    public void AGivenBackWindowIsTakenOnlyFromTheSameProcess(uint pid, long start, uint pidNow, long startNow, bool same) =>
        Assert.Equal(same, ParkRule.SameGivenBack(pid, start, pidNow, startNow));

    // ── After its app answered, and the close itself ──

    [Theory]
    [InlineData(true, ParkNext.Close)]
    [InlineData(false, ParkNext.Unsaved)]
    [InlineData(null, ParkNext.Failed)]
    public void AWindowThatPassesItsChecksGoesByItsAnswer(bool? saved, ParkNext next) =>
        Assert.Equal(next, ParkRule.AfterAnswer(CloseEnd.Ready, saved));

    [Fact]
    public void ARefusedWindowIsNeverClosedWhateverTheAnswer()
    {
        foreach (var end in Enum.GetValues<CloseEnd>().Except([CloseEnd.Ready, CloseEnd.Asked]))
            foreach (var saved in new bool?[] { true, false, null })
                // With no pid, or with its tab gone from the view, nothing says that it's still open.
                Assert.Equal(end is CloseEnd.NoPid or CloseEnd.NotInView ? ParkNext.Skip : ParkNext.Failed, ParkRule.AfterAnswer(end, saved));
    }

    /// Close with the real checks. The pid reads OK until read failAt, then another app's. saves: what each save returns.
    static (CloseEnd? End, bool UndoSaved, string Calls) Close(int failAt, params bool[] saves)
    {
        var (calls, pids, marked) = (new List<string>(), 0, false);
        var reads = new CloseReads(() => false, () => true, 50, 7, () => ++pids >= failAt ? 60u : 50u, (_, _, _) => ZSeen.Fine, _ => 7);
        var n = 0;
        var (end, undoSaved) = ParkRule.Close(() => { marked = true; calls.Add("mark"); },
            () => { calls.Add(marked ? "save parked" : "save open"); return saves[n++]; },
            () => CloseRule.Run(reads, () => { }, () => calls.Add("post")),
            () => { marked = false; calls.Add("undo"); });
        return (end, undoSaved, string.Join(",", calls));
    }

    [Fact]
    public void ItsGreyedTabIsSavedBeforeItIsAskedToClose() =>
        Assert.Equal((CloseEnd.Asked, true, "mark,save parked,post"), Close(99, true));

    [Fact]
    public void IfItsGreyedTabCantBeSavedItIsNeverAsked() =>
        Assert.Equal((null, true, "mark,save parked,undo"), Close(99, false));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void IfTheCheckAfterTheSaveFailsTheSaveIsUndone(int failAt) =>
        Assert.Equal((CloseEnd.OtherPid, true, "mark,save parked,undo,save open"), Close(failAt, true, true));

    [Fact]
    public void AFailedSaveOfTheUndoIsReportedAndItIsNeverAsked() =>
        Assert.Equal((CloseEnd.OtherPid, false, "mark,save parked,undo,save open"), Close(1, true, false));

    [Theory]
    [InlineData("earlier", true, "earlier")] // an earlier Park of this tab
    [InlineData("earlier", false, null)] // another tab's, with the same handle
    [InlineData(null, false, null)]
    [InlineData(null, true, null)]
    public void AnUndoOnlyPutsBackThisTabsOwnEntry(string? was, bool wasClosing, string? back) =>
        Assert.Equal(back, ParkRule.PutsBack(was, wasClosing));
}
