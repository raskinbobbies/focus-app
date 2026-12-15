using FocusApp;
using Xunit;

namespace Focus.Tests;

public class OwnerRulesTests
{
    // ── WindowGuard.EnsureUnowned: given back, or still held (its view window mustn't be destroyed) ──

    [Theory]
    [InlineData(false, false, false, true)]  // un-owned: given back
    [InlineData(false, true, false, true)]   // an admin window no longer owned
    [InlineData(true, false, true, false)]   // the owner write didn't take (UIPI): still held, tab and record stay
    [InlineData(true, true, false, false)]   // admin window, no helper took the give-back: still held
    [InlineData(true, true, true, true)]     // admin window, the helper queued its give-back (async)
    public void AWindowIsGivenBackOnlyWhenNoLongerOwnedOrQueuedWithTheHelper(bool stillOwned, bool viaHelper, bool given, bool givenBack) =>
        Assert.Equal(givenBack, OwnerRules.GivenBack(stillOwned, viaHelper, given));

    // ── A browser tab's join: its window is still owned by its view's window ──

    [Theory]
    [InlineData(7, 100, 7, 100, true, true)]
    [InlineData(7, 200, 7, 100, false, true)]  // its owner changed after Attach
    [InlineData(8, 100, 7, 100, false, false)] // another process's window: its owner isn't read
    [InlineData(7, 0, 7, 100, false, true)]    // no owner, or it couldn't be read
    [InlineData(0, 0, 7, 100, false, false)]   // the window closed
    [InlineData(7, 0, 7, 0, false, false)]     // no view window: an unowned window isn't its
    [InlineData(0, 100, 0, 100, false, false)] // no process
    public void AJoinedWindowIsOwnedOnlyByItsOwnViewWindow(uint pid, int owner, uint appPid, int host, bool owned, bool ownerRead)
    {
        var read = false;
        Assert.Equal(owned, OwnerRules.OwnedBy(pid, appPid, host, () => { read = true; return owner; }));
        Assert.Equal(ownerRead, read);
    }

    // ── A browser tab's join that failed: may its tab go? ──

    [Theory]
    [InlineData(false, null, false, false)]  // given back, no record left
    [InlineData(false, true, false, false)]  // given back, its record kept only for crop or frame clean-up
    [InlineData(false, true, true, true)]    // marked given back, but the owner change didn't take
    [InlineData(false, null, true, true)]    // the same, with its record dropped
    [InlineData(false, false, false, true)]  // not given back, or the give-back threw partway
    [InlineData(false, false, true, true)]
    [InlineData(true, true, false, true)]    // still noted as attached
    [InlineData(true, null, false, true)]
    public void AFailedJoinHoldsItsWindowUntilItsGiveBackIsFinishedAndItIsUnowned(bool attached, bool? settled, bool owned, bool held) =>
        Assert.Equal(held, OwnerRules.JoinHeld(attached, settled, owned));

    [Theory]
    [InlineData(true, true, false, true)]    // given back
    [InlineData(true, true, true, false)]    // the owner change didn't take
    [InlineData(false, true, false, false)]  // the give-back threw partway: un-owned, but maybe still hidden
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, true)]  // its window is gone, so it's never settled: it must not get stuck
    [InlineData(false, false, true, false)]  // the pid read differed, but the owner check says Focus owns it
    public void AFailedJoinsRecordGoesOnceGivenBackOrGoneAndUnowned(bool settled, bool samePid, bool owned, bool done) =>
        Assert.Equal(done, OwnerRules.JoinRecordDone(settled, () => samePid, () => owned));

    [Theory]
    [InlineData(false, "same pid, owner")]
    [InlineData(true, "owner")]
    public void AFailedJoinsRecordReadsTheOwnerLast(bool settled, string asks)
    {
        var asked = new List<string>();
        bool Ask(string what) { asked.Add(what); return false; }
        OwnerRules.JoinRecordDone(settled, () => Ask("same pid"), () => Ask("owner"));
        Assert.Equal(asks, string.Join(", ", asked));
    }

    // ── A window with a failed join's handle was destroyed (ForgetLeftJoin) ──

    const uint LeftPid = 7; // the pid in the record

    [Theory]
    [InlineData(false, true, true, 0u, true)]       // closed: no window has that handle
    [InlineData(false, true, true, 8u, true)]       // another process reused the handle
    [InlineData(false, true, true, LeftPid, false)] // still open, or the same process reused the handle: still needed
    [InlineData(false, false, false, null, true)]   // the record the join left is gone
    [InlineData(false, false, true, null, true)]    // the join left none, and there's still none
    [InlineData(false, true, false, null, false)]   // a newer record: taken again, or an attach in progress
    [InlineData(true, true, true, null, false)]     // a view has its tab: ForgetWindow's
    [InlineData(true, true, false, null, false)]
    [InlineData(true, false, false, null, false)]
    [InlineData(true, false, true, null, false)]
    public void AFailedJoinsHandleIsForgottenOnlyWithNoTabAndOnceItsOwnWindowIsGone(bool hasTab, bool hasRecord,
        bool leftRecord, uint? pidNow, bool forget) => // pidNow null: it isn't asked
        Assert.Equal(forget, OwnerRules.LeftJoinGone(hasTab, hasRecord, leftRecord,
            () => (pidNow ?? throw new InvalidOperationException("the window was asked")) == LeftPid));

    [Fact]
    public void ARecordKeptForAReusedHandleGoesWhenThatWindowIsDestroyed()
    {
        var pidNow = LeftPid; // the same process reused it
        Assert.False(OwnerRules.JoinRecordDone(settled: false, () => pidNow == LeftPid, () => false));
        Assert.False(OwnerRules.LeftJoinGone(false, true, true, () => pidNow == LeftPid)); // the old window's late event
        pidNow = 0;
        Assert.True(OwnerRules.LeftJoinGone(false, true, true, () => pidNow == LeftPid));
    }

    // ── When those handles are looked at (LeftJoins) ──

    /// Stands in for ViewManager: what's true of window H now, and how often its pid was asked.
    sealed class LeftWindow
    {
        public static readonly IntPtr H = 100;
        // Records are compared as objects, as WindowGuard's are. Not strings: one from InlineData isn't the same object.
        public readonly object Left = new(), Retaken = new();
        public readonly LeftJoins<object> Joins = new();
        public uint Pid = LeftPid;
        public bool HasTab, Newer, Quitting; // Newer: its guard record now isn't the one the join left
        public int Asked;

        public LeftWindow() => Joins.Note(H, false, Left);

        public void NoteAgain() { Newer = true; Joins.Note(H, false, Retaken); }

        public bool Look(LeftLook why) => Joins.Forget(H, why, Quitting, HasTab, Newer ? Retaken : Left,
            () => { Asked++; return Pid == LeftPid; });

        public bool Rechecking => Joins.Rechecking.Length > 0;

        /// The timer, without the waits: it only runs while a handle needs a recheck.
        public bool Tick(int times = 1)
        {
            for (var i = 0; i < times && Rechecking; i++)
                if (Look(LeftLook.Recheck)) return true;
            return false;
        }
    }

    [Theory]
    [InlineData(0u)] // closed
    [InlineData(8u)] // another process reused the handle
    public void AnEarlyDestroyEventsHandleIsForgottenAtARecheck(uint pidAfter)
    {
        var w = new LeftWindow();
        Assert.False(w.Look(LeftLook.Destroyed)); // its window is still there
        Assert.False(w.Tick(LeftJoins<object>.MaxRechecks - 1));
        w.Pid = pidAfter;
        Assert.True(w.Tick()); // the last one
        Assert.False(w.Joins.Has(LeftWindow.H));
        Assert.False(w.Rechecking);
    }

    [Fact]
    public void ARecheckEndsAfterTwoSecondsAndTheNoteStays()
    {
        Assert.Equal(2000, LeftJoins<object>.RecheckMs * LeftJoins<object>.MaxRechecks);
        var w = new LeftWindow();
        w.Look(LeftLook.Destroyed);
        Assert.False(w.Tick(1000));
        Assert.Equal(1 + LeftJoins<object>.MaxRechecks, w.Asked);
        Assert.False(w.Rechecking);
        Assert.True(w.Joins.Has(LeftWindow.H));
        w.Pid = 8; // it closed later, and another process reused its handle
        Assert.True(w.Look(LeftLook.Look));
    }

    [Fact]
    public void ARepeatedDestroyEventStartsNoSecondRecheck()
    {
        var w = new LeftWindow();
        w.Look(LeftLook.Destroyed);
        w.Tick(5);
        w.Look(LeftLook.Destroyed);
        Assert.Equal([LeftWindow.H], w.Joins.Rechecking);
        w.Asked = 0;
        w.Tick(1000);
        Assert.Equal(LeftJoins<object>.MaxRechecks - 5, w.Asked); // nor does it make the first one longer
    }

    [Fact]
    public void AReplacedNotesRecheckEndsWithIt()
    {
        var w = new LeftWindow();
        w.Look(LeftLook.Destroyed);
        w.NoteAgain(); // taken again, and left again
        Assert.False(w.Rechecking);
        w.Pid = 0;
        Assert.False(w.Look(LeftLook.Recheck)); // from a tick already under way
        Assert.Equal(1, w.Asked);
        Assert.True(w.Joins.Has(LeftWindow.H));
    }

    [Theory]
    [InlineData(false, true, false)] // taken again, or being taken
    [InlineData(true, false, false)] // a view has its tab
    [InlineData(true, true, false)]
    [InlineData(false, false, true)] // Focus is quitting
    public void AWaitingRecheckEndsWithoutAskingTheWindow(bool hasTab, bool newer, bool quitting)
    {
        var w = new LeftWindow();
        w.Look(LeftLook.Destroyed);
        (w.HasTab, w.Newer, w.Quitting, w.Pid, w.Asked) = (hasTab, newer, quitting, 0, 0);
        Assert.False(w.Tick());
        Assert.False(w.Rechecking);
        (w.HasTab, w.Newer, w.Quitting) = (false, false, false);
        Assert.False(w.Look(LeftLook.Recheck)); // it doesn't start again by itself
        Assert.Equal(0, w.Asked);
        Assert.True(w.Look(LeftLook.Look)); // still noted, so a later event clears it
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public void ADestroyEventStartsNoRecheckThatWouldEndAtOnce(bool hasTab, bool newer, bool quitting)
    {
        var w = new LeftWindow { HasTab = hasTab, Newer = newer, Quitting = quitting };
        Assert.False(w.Look(LeftLook.Destroyed));
        Assert.False(w.Rechecking);
    }

    [Fact]
    public void ARecheckThatThrowsStillEnds()
    {
        var w = new LeftWindow();
        w.Look(LeftLook.Destroyed);
        for (var i = 0; i < LeftJoins<object>.MaxRechecks; i++)
            Assert.Throws<InvalidOperationException>(() => w.Joins.Forget(LeftWindow.H, LeftLook.Recheck, false, false, w.Left,
                () => throw new InvalidOperationException()));
        Assert.False(w.Rechecking);
    }

    [Fact]
    public void AnyEventForAHandleAnotherProcessReusedForgetsIt()
    {
        var w = new LeftWindow { Pid = 8 };
        Assert.True(w.Look(LeftLook.Look));
        Assert.Equal(1, w.Asked); // its pid, once
        Assert.False(w.Joins.Has(LeftWindow.H));
        Assert.False(w.Look(LeftLook.Destroyed)); // nothing left to forget, and nothing more is asked
        Assert.Equal(1, w.Asked);
    }

    [Fact]
    public void OnlyADestroyEventStartsARecheck()
    {
        var w = new LeftWindow();
        Assert.False(w.Look(LeftLook.Look)); // any other event
        Assert.False(w.Rechecking);
    }

    /// The pid is the same for the old window still closing and for its process's new window with the same handle.
    [Fact]
    public void AHandleItsOwnProcessReusedStaysNotedUntilThePidChanges()
    {
        var w = new LeftWindow();
        Assert.False(w.Look(LeftLook.Destroyed)); // the old window's event, handled after the reuse
        Assert.False(w.Tick(1000));
        Assert.False(w.Look(LeftLook.Look));      // the new window's events
        Assert.False(w.Look(LeftLook.Destroyed)); // handled early too, so it's rechecked again
        w.Pid = 0;
        Assert.True(w.Tick());
    }

    [Fact]
    public void ATabStillInAViewIsntNoted()
    {
        var joins = new LeftJoins<string>();
        Assert.False(joins.Note(1, hasTab: true, "left"));
        Assert.False(joins.Has(1));
        Assert.True(joins.Note(1, hasTab: false, null)); // no record is noted too
        Assert.True(joins.Has(1));
    }

    [Fact]
    public void ANoteWithNoRecordIsNeverAsked()
    {
        Func<bool> asked = () => throw new InvalidOperationException("the window was asked");
        var joins = new LeftJoins<object>();
        joins.Note(1, false, null);
        Assert.False(joins.Forget(1, LeftLook.Look, false, false, new object(), asked)); // taken since
        Assert.True(joins.Forget(1, LeftLook.Look, false, false, null, asked));
        joins.Note(1, false, new object());
        Assert.True(joins.Forget(1, LeftLook.Look, false, false, null, asked)); // its record has gone
    }

    /// The looks without a destroy event: just noted, and the hooks are back after a cancelled logoff.
    [Theory]
    [InlineData(false)] // the logoff was cancelled before a tick: the recheck goes on
    [InlineData(true)]  // a tick during it ended the recheck: a new one starts
    public void ACancelledLogoffsLookNeverMakesARecheckLonger(bool tickDuringLogoff)
    {
        var w = new LeftWindow();
        Assert.False(w.Look(LeftLook.Destroyed)); // just noted
        w.Tick(5);
        w.Asked = 0;
        w.Quitting = true;
        if (tickDuringLogoff) w.Tick();
        w.Quitting = false;
        Assert.Equal(0, w.Asked);
        Assert.False(w.Look(LeftLook.Destroyed)); // the hooks are back
        w.Tick(1000);
        Assert.Equal(1 + LeftJoins<object>.MaxRechecks - (tickDuringLogoff ? 0 : 5), w.Asked);
        Assert.False(w.Rechecking);
    }

    [Fact]
    public void EachHandleHasItsOwnNoteAndOneCanGoMidway()
    {
        var joins = new LeftJoins<string>();
        foreach (var h in new IntPtr[] { 1, 2, 3 }) joins.Note(h, false, "left");
        joins.Forget(1, LeftLook.Destroyed, false, false, "left", () => true);
        joins.Forget(3, LeftLook.Destroyed, false, false, "left", () => true);
        Assert.Equal([1, 3], joins.Rechecking);
        foreach (var h in joins.Handles) joins.Forget(h, LeftLook.Look, false, false, "left", () => h != 1);
        Assert.Equal([2, 3], joins.Handles);
        Assert.Equal([3], joins.Rechecking);
    }

    [Fact]
    public void AHandleThatIsntNotedIsOnlyLookedUp()
    {
        var joins = new LeftJoins<string>(); // always empty in normal use
        Assert.False(joins.Has(1)); // once first, so it's compiled
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) joins.Has(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.False(joins.Forget(1, LeftLook.Destroyed, false, false, null, () => throw new InvalidOperationException()));
        Assert.Empty(joins.Rechecking);
    }

    // ── A give-back whose owner write failed (AttachedWindow.RestoreOwner) ──

    [Theory]
    [InlineData(false, true, false, false, true, true, true, "hands off, same window, owner")]
    [InlineData(false, true, false, false, true, false, false, "hands off, same window, owner")] // Focus doesn't own it
    [InlineData(false, true, false, false, false, true, false, "hands off, same window")] // another window's handle now
    [InlineData(false, true, false, true, true, true, false, "hands off")] // a Hands off window is asked nothing more
    [InlineData(true, true, false, false, true, true, false, "")]   // the write worked: the usual case asks nothing
    [InlineData(false, false, false, false, true, true, false, "")] // a record read from disk
    [InlineData(false, true, true, false, true, true, false, "")]   // a crash: no locks
    public void AWindowIsUnownedOnlyIfItsOwnerWriteFailedAndFocusStillOwnsIt(bool replaced, bool live, bool releasing,
        bool handsOff, bool sameWindow, bool owned, bool retry, string asks)
    {
        var asked = new List<string>();
        bool Ask(string what, bool answer) { asked.Add(what); return answer; }
        Assert.Equal(retry, OwnerRules.RetryUnowned(replaced, live, releasing,
            () => Ask("hands off", handsOff), () => Ask("same window", sameWindow), () => Ask("owner", owned)));
        Assert.Equal(asks, string.Join(", ", asked));
    }

    // ── Pop out, pop back in, Move to view: admin windows need the helper to change owner ──

    [Fact]
    public void AMoveWithAHeldAdminWindowIsBlockedWithoutTheHelper() =>
        Assert.True(OwnerRules.MoveBlocked(false, [(false, false), (false, true)]));

    [Fact]
    public void AMoveWithAnAdminWindowGoesWhenTheHelperRuns() =>
        Assert.False(OwnerRules.MoveBlocked(true, [(false, true)]));

    [Fact]
    public void AMoveWithoutAdminWindowsNeverNeedsTheHelper() =>
        Assert.False(OwnerRules.MoveBlocked(false, [(false, false), (true, true)])); // a given-back admin window stays behind

    [Fact]
    public void AnEmptyMoveIsNeverBlocked() =>
        Assert.False(OwnerRules.MoveBlocked(false, []));
}
