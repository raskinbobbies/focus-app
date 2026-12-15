using System.Text.Json;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// A saved file that couldn't be read at start and is read later: the crash records, the views and the settings
/// it holds join this run's without losing or doubling anything.
public class LateReadTests
{
    // ── Crash records (WindowGuard.TryReadLate, Persist) ──

    sealed record Rec(long Hwnd, string Who);

    [Fact]
    public void LateRecordOfAWindowHeldNowIsTakenOverNotGivenBack() =>
        Assert.Equal(LateRecords.Fate.Inherit, LateRecords.FateOf(5, new HashSet<long> { 5 }, new HashSet<long> { 5 }));

    [Fact]
    public void LateRecordOfAWindowGivenBackThisRunOnlyFinishes() =>
        Assert.Equal(LateRecords.Fate.Finish, LateRecords.FateOf(5, new HashSet<long>(), new HashSet<long> { 5 }));

    [Fact]
    public void LateRecordOfAWindowThisRunNeverHeldIsGivenBack() =>
        Assert.Equal(LateRecords.Fate.GiveBack, LateRecords.FateOf(5, new HashSet<long> { 6 }, new HashSet<long> { 6 }));

    // ── A window given back whose record is kept for clean-up (WindowGuard.SaveGivenBack) ──

    static bool MaySaveGiven((long, bool, bool)[] saved, long[] everOwned, params long[] ownedNow) =>
        GivenRecords.MaySave(saved, everOwned, ownedNow.Contains);

    [Fact]
    public void AGiveBackIsSavedWhileOtherWindowsAreStillHeld() =>
        Assert.True(MaySaveGiven([(1, true, true), (2, false, false)], [1, 2], 2));

    [Theory]
    [InlineData(true, true)]   // the owner change didn't take
    [InlineData(false, true)]  // partway: not un-owned yet
    [InlineData(false, false)] // partway or it threw: un-owned, but its place isn't back yet
    public void AGiveBackThatMayNotBeFinishedIsntSaved(bool settled, bool owned) =>
        Assert.False(MaySaveGiven([(1, true, settled)], [1], owned ? [1] : []));

    [Fact]
    public void AGiveBackIsntSavedWhileAnothersOwnerChangeFailed() =>
        Assert.False(MaySaveGiven([(1, true, true), (2, true, true)], [1, 2], 2));

    [Fact]
    public void AGiveBackIsntSavedWhileAnothersIsntFinished() =>
        Assert.False(MaySaveGiven([(1, true, true), (2, true, false)], [1, 2]));

    [Fact]
    public void AGivenRecordIsCheckedEvenIfItsWindowIsntKnownAsOwned() =>
        Assert.False(MaySaveGiven([(1, true, true)], [], 1));

    [Fact]
    public void AGiveBackIsntSavedWhileFocusOwnsAWindowWithNoRecord() =>
        Assert.False(MaySaveGiven([(1, true, true)], [1, 2], 2));

    [Fact]
    public void AGiveBackIsSavedOnceAWindowWithNoRecordIsUnowned() =>
        Assert.True(MaySaveGiven([(1, true, true)], [1, 2]));

    [Fact]
    public void PersistWritesThisRunsRecordOverALateOneOfTheSameWindow()
    {
        var all = LateRecords.ToSave([new Rec(1, "now")], [], [new Rec(1, "late"), new Rec(2, "late")], r => r.Hwnd);
        Assert.Equal([new Rec(1, "now"), new Rec(2, "late")], all);
    }

    [Fact]
    public void PersistWritesEachWindowOnceCarriedFirst()
    {
        var all = LateRecords.ToSave([], [new Rec(3, "carried")], [new Rec(3, "late"), new Rec(4, "late")], r => r.Hwnd);
        Assert.Equal([new Rec(3, "carried"), new Rec(4, "late")], all);
    }

    [Fact]
    public void PersistWithNothingLateWritesTheSnapshotAsItIs()
    {
        Rec[] snapshot = [new Rec(1, "now")];
        Assert.Same(snapshot, LateRecords.ToSave(snapshot, [], [], r => r.Hwnd));
    }

    // ── Views (Store.Save) ──

    sealed record Tab(string Kind, AppWindowKey? Key = null, string? Url = null);
    sealed record View(Guid Id, string Name, List<Tab> Tabs, bool Default = false);

    /// alive: the late tabs' windows still there (by handle); by default none is.
    static List<View> Merge(List<View> mine, List<View> late, params long[] alive) =>
        LateViews.Merge(mine, late, v => v.Id, v => v.Default, v => v.Tabs, (v, t) => v with { Tabs = t }, t => t.Key,
            k => k.Hwnd is { } h && alive.Contains(h));

    static AppWindowKey Brave(string title, long? hwnd = null) =>
        new(@"C:\Brave\brave.exe", "Chrome_WidgetWin_1", title, hwnd, hwnd == null ? null : 10u, hwnd == null ? null : 99L);

    [Fact]
    public void UntouchedDefaultViewIsDroppedWhenLateViewsCome()
    {
        var general = new View(Guid.NewGuid(), "General", [], Default: true);
        var work = new View(Guid.NewGuid(), "Work", [new Tab("web", Url: "https://example.com")]);
        Assert.Equal([work], Merge([general], [work]).ToArray());
    }

    [Fact]
    public void ViewsMadeThisRunAreKeptBesideTheLateOnes()
    {
        var mine = new View(Guid.NewGuid(), "Mail", [new Tab("web", Url: "https://example.org")]);
        var late = new View(Guid.NewGuid(), "Work", []);
        Assert.Equal([mine, late], Merge([mine], [late]).ToArray());
    }

    [Fact]
    public void AppWindowInALateViewIsNotSavedTwice()
    {
        // Re-attached this run (a newer handle, the same exe, class and title) and the late tab's window is gone:
        // it comes back in my view only, the one holding the live handle.
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Brave("Docs - Brave", hwnd: 77)), new Tab("web", Url: "https://a.example")]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Brave("Docs - Brave", hwnd: 12)), new Tab("web", Url: "https://b.example")]);
        var saved = Merge([mine], [late]);
        Assert.Equal(2, saved.Count);
        Assert.Same(mine, saved[0]);
        Assert.Equal([new Tab("web", Url: "https://b.example")], saved[1].Tabs);
    }

    [Fact]
    public void NewLookAlikeWindowAddedThisRunIsKeptOverTheGoneLateTab()
    {
        // Review 2026-11-28: last run had "notes.txt - Notepad", since closed; this run the user added a new one.
        // Dropping mine would leave it in no view (the next start can't match it to the late tab's dead handle).
        var notes = (long h) => new AppWindowKey(@"C:\Windows\notepad.exe", "Notepad", "notes.txt - Notepad", h, (uint)h, 5L);
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", notes(77))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", notes(12))]);
        // The late view, left with no tabs, goes too: it would come back empty and stay.
        Assert.Same(mine, Assert.Single(Merge([mine], [late])));
    }

    [Fact]
    public void LateViewEmptyInTheFileStaysWhenNothingIsDropped()
    {
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Notepad(77))]);
        var empty = new View(Guid.NewGuid(), "Empty", []);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(12))]);
        Assert.Equal([mine, empty], Merge([mine], [empty, late]).ToArray());
    }

    [Fact]
    public void SameWindowHandleCountsAsTheSameAppWindowWhateverItsTitle()
    {
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Brave("New title", hwnd: 12))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Brave("Old title", hwnd: 12))]);
        Assert.Empty(Merge([mine], [late])[0].Tabs);
    }

    static AppWindowKey Notepad(long hwnd) => new(@"C:\Windows\notepad.exe", "Notepad", "Untitled - Notepad", hwnd, (uint)hwnd, 5L);

    [Fact]
    public void OneOfMineTakesOnlyOneOfTwoGoneLookAlikeLateTabs()
    {
        // One "Untitled - Notepad" window this run, two gone ones in the late view: one late tab goes, one stays.
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Notepad(77))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(12)), new Tab("app", Notepad(13))]);
        var saved = Merge([mine], [late]);
        Assert.Same(mine, saved[0]);
        Assert.Equal([new Tab("app", Notepad(13))], saved[1].Tabs);
    }

    [Fact]
    public void TwoOfMineAgainstOneGoneLookAlikeKeepBoth()
    {
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Notepad(77)), new Tab("app", Notepad(78))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(12))]);
        Assert.Same(mine, Assert.Single(Merge([mine], [late])));
    }

    [Fact]
    public void TheSameWindowIsMatchedBeforeALookAlike()
    {
        // The late tab is window 78 itself: 78 is the one left out, though 77 comes first and looks the same.
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Notepad(77)), new Tab("app", Notepad(78))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(78))]);
        Assert.Equal([new Tab("app", Notepad(77))], Merge([mine], [late])[0].Tabs);
    }

    [Fact]
    public void ExactMatchInALaterViewWinsOverAnEarlierLookAlike()
    {
        var a = new View(Guid.NewGuid(), "A", [new Tab("app", Notepad(77))]);
        var b = new View(Guid.NewGuid(), "B", [new Tab("app", Notepad(12))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(12))]);
        var saved = Merge([a, b], [late]);
        Assert.Same(a, saved[0]);
        Assert.Empty(saved[1].Tabs);
    }

    [Fact]
    public void GoneLateLookAlikeGoesAndAnotherAppInTheSameLateViewStays()
    {
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Notepad(77))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(12)), new Tab("app", Brave("Mail - Brave", hwnd: 40))]);
        var saved = Merge([mine], [late]);
        Assert.Same(mine, saved[0]);
        Assert.Equal([new Tab("app", Brave("Mail - Brave", hwnd: 40))], saved[1].Tabs);
    }

    [Fact]
    public void LookAlikeStaysWhileTheLateTabsOwnWindowIsStillThere()
    {
        // The late tab comes back to window 12 itself; 77 only looks like it and is another window of mine.
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Notepad(77))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(12))]);
        Assert.Same(mine, Merge([mine], [late], alive: 12)[0]);
    }

    [Fact]
    public void EachLateLookAlikeTakesOneWindowAcrossViews()
    {
        var a = new View(Guid.NewGuid(), "A", [new Tab("app", Notepad(77))]);
        var b = new View(Guid.NewGuid(), "B", [new Tab("app", Notepad(78)), new Tab("app", Notepad(79))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Notepad(12)), new Tab("app", Notepad(13))]);
        var saved = Merge([a, b], [late]);
        Assert.Equal([a, b], saved.ToArray());
    }

    [Fact]
    public void AnotherAppWindowStays()
    {
        var mine = new View(Guid.NewGuid(), "Mine", [new Tab("app", Brave("Mail - Brave"))]);
        var late = new View(Guid.NewGuid(), "Work", [new Tab("app", Brave("Docs - Brave"))]);
        Assert.Same(mine, Merge([mine], [late])[0]);
    }

    [Fact]
    public void LateViewWithTheIdOfOneOfMineIsMineNow()
    {
        var id = Guid.NewGuid();
        var mine = new View(id, "Renamed", [new Tab("app", Brave("Docs - Brave"))]);
        var late = new View(id, "Work", [new Tab("app", Brave("Docs - Brave"))]);
        Assert.Equal([mine], Merge([mine], [late]).ToArray());
    }

    [Fact]
    public void NothingLateLeavesTheDefaultViewAlone()
    {
        var general = new View(Guid.NewGuid(), "General", [], Default: true);
        Assert.Equal([general], Merge([general], []).ToArray());
    }

    // ── Attach while the crash records are read late (WindowGuard.Add) ──

    [Fact]
    public void NewAttachWaitsForTheLateReadToSettle()
    {
        Assert.False(LateRecords.MayPublish(mustSave: true, lateSettled: false));
        Assert.True(LateRecords.MayPublish(mustSave: true, lateSettled: true));
        Assert.True(LateRecords.MayPublish(mustSave: false, lateSettled: false)); // a kept record stays in memory
    }

    [Fact]
    public void WindowGivenBackByTheLateReadIsCapturedAgain()
    {
        var touched = new HashSet<long> { 12 };
        Assert.True(LateRecords.CaptureAgain(true, touched, 12));
        Assert.False(LateRecords.CaptureAgain(true, touched, 77)); // not one the read dealt with
        Assert.False(LateRecords.CaptureAgain(false, touched, 12)); // captured after the read
        Assert.False(LateRecords.CaptureAgain(true, null, 12)); // read not done
    }

    [Fact]
    public void UiThreadWaitsOnceBrieflyForALateReadAnotherThreadRuns()
    {
        Assert.Equal(LateRecords.WaitMs, LateRecords.WaitFor(uiThread: false, msSinceUiGaveUp: 0));
        Assert.Equal(LateRecords.UiWaitMs, LateRecords.WaitFor(uiThread: true, msSinceUiGaveUp: long.MaxValue));
        Assert.Equal(0, LateRecords.WaitFor(uiThread: true, msSinceUiGaveUp: 150)); // the same attach gave up just now
        Assert.Equal(LateRecords.UiWaitMs, LateRecords.WaitFor(uiThread: true, msSinceUiGaveUp: LateRecords.UiGaveUpMs));
        Assert.True(LateRecords.UiWaitMs <= 250);
    }

    // ── Re-attach while an older record's crop is on the window (WindowGuard.Publish) ──

    [Fact]
    public void ReattachTakesOverACropLeftByAGivenBackRecord() =>
        Assert.True(CropRules.TakesOverCrop(oldPending: false, oldGiven: true, oldCanCrop: true, oldRemoved: false,
            regionNow: true, oldOwnsRegion: true));

    [Fact]
    public void ReattachTakesOverAPendingRemovalWhateverIsOnTheWindow() =>
        Assert.True(CropRules.TakesOverCrop(oldPending: true, oldGiven: false, oldCanCrop: true, oldRemoved: false,
            regionNow: false, oldOwnsRegion: false));

    [Fact]
    public void ReattachLeavesTheAppsOwnRegionAlone()
    {
        // Focus's region was removed since: the one on the window now is the app's.
        Assert.False(CropRules.TakesOverCrop(false, true, true, oldRemoved: true, regionNow: true, oldOwnsRegion: true));
        // Not the region the old record set.
        Assert.False(CropRules.TakesOverCrop(false, true, true, false, regionNow: true, oldOwnsRegion: false));
        // Disowned: the old record never crops or removes that region.
        Assert.False(CropRules.TakesOverCrop(false, true, oldCanCrop: false, false, regionNow: true, oldOwnsRegion: true));
    }

    [Fact]
    public void ReattachTakesNothingOverWithoutACropLeft()
    {
        // No region on the window now: the new record can crop already.
        Assert.False(CropRules.TakesOverCrop(false, true, true, false, regionNow: false, oldOwnsRegion: false));
        // Not given back: still this run's held record, not one kept for its crop.
        Assert.False(CropRules.TakesOverCrop(false, oldGiven: false, true, false, regionNow: true, oldOwnsRegion: true));
    }

    // ── Settings (Settings.MergeFrom) ──

    [Fact]
    public void SettingSetThisRunKeepsThisRunsValueEvenWhenItIsTheDefault()
    {
        var mine = new Dictionary<string, object> { ["NewWindowsJoin"] = true, ["SidebarWidth"] = 272.0, ["TrayHintShown"] = false };
        var file = new Dictionary<string, object> { ["NewWindowsJoin"] = false, ["SidebarWidth"] = 300.0, ["TrayHintShown"] = true };
        // The user turned NewWindowsJoin off and on again (back to its default): still set this run.
        var n = SettingsMerge.Merge(mine.Keys.ToList(), new HashSet<string> { "NewWindowsJoin" }, k => mine[k] = file[k]);
        Assert.Equal(2, n);
        Assert.Equal(true, mine["NewWindowsJoin"]);
        Assert.Equal(300.0, mine["SidebarWidth"]);
        Assert.Equal(true, mine["TrayHintShown"]);
    }

    [Fact]
    public void NothingSetThisRunTakesEveryValueFromTheFile()
    {
        var taken = new List<string>();
        Assert.Equal(2, SettingsMerge.Merge(["A", "B"], new HashSet<string>(), taken.Add));
        Assert.Equal(["A", "B"], taken);
    }

    [Fact]
    public void PerViewFlagsKeepGuidKeyedBoolsAndSkipTheRest()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var map = System.Text.Json.Nodes.JsonNode.Parse(
            $$"""{ "{{id}}": true, "{{other}}": false, "Work": true, "{{Guid.NewGuid()}}": "yes", "{{Guid.NewGuid()}}": null }""")!.AsObject();
        var flags = SettingsMerge.ViewFlags(map);
        Assert.Equal(2, flags.Count);
        Assert.True(flags[id]);
        Assert.False(flags[other]);
        Assert.Empty(SettingsMerge.ViewFlags(null)); // an older file without the map: every view collapsed
    }

    // ── How a read is classified (Store.Load) ──

    [Fact]
    public void ConversionBugIsUnreadableNotBadWhenOnlyJsonErrorsAreBad()
    {
        var r = SafeFile.Read<int>(() => true, () => "{}", _ => throw new NullReferenceException("a bug"), isBad: SafeFile.IsBadJson);
        Assert.Equal(ReadOutcome.Unreadable, r.Outcome);
        Assert.Contains("NullReferenceException", r.Error);
    }

    [Fact]
    public void JsonErrorsAreStillBad()
    {
        Assert.Equal(ReadOutcome.Bad, SafeFile.Read(() => true, () => "{not json", t => JsonSerializer.Deserialize<int[]>(t), isBad: SafeFile.IsBadJson).Outcome);
        Assert.Equal(ReadOutcome.Bad, SafeFile.Read<int>(() => true, () => "1", _ => throw new NotSupportedException(), isBad: SafeFile.IsBadJson).Outcome);
    }
}
