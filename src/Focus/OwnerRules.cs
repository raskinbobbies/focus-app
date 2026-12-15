namespace FocusApp;

/// Pure rules for giving held windows back when a view window goes, or moving them to another one
/// (unit-tested; the callers read the window state).
public static class OwnerRules
{
    /// WindowGuard.EnsureUnowned: a window Focus tried to un-own counts as given back when no Focus window owns
    /// it now, or when it's an admin window whose give-back the helper queued (that one is async, so the window
    /// may still be owned for a moment). Anything else is still held: its tab and record stay, and the view
    /// window that owns it isn't destroyed.
    public static bool GivenBack(bool stillOwned, bool viaHelper, bool given) => !stillOwned || (viaHelper && given);

    /// A joined window (Decision 21) is still the app's, and the view window host owns it. pid is as read now: 0 for a
    /// window that has closed. owner: read only if the pid matches, as the handle may be another app's window by now.
    /// 0 if there is none or it can't be read, which never counts.
    public static bool OwnedBy(uint pid, uint appPid, IntPtr host, Func<IntPtr> owner) =>
        pid != 0 && pid == appPid && host != IntPtr.Zero && owner() == host;

    /// A join (Decision 21) still holds its window: noted as attached, its record's give-back isn't finished, or its
    /// view's window owns it. settled: AttachedWindow.Settled, null for no record. A settled record is only kept to
    /// remove a crop or set the frame back. Settled doesn't prove the owner change worked, so the owner counts too.
    public static bool JoinHeld(bool attached, bool? settled, bool ownedByHost) =>
        attached || settled == false || ownedByHost;

    /// A failed join's record may go: its give-back has finished (AttachedWindow.Settled) or its window is gone, and
    /// its view's window doesn't own it. Release also returns true after a give-back that threw partway, and for a
    /// window that's gone, whose record never becomes settled. samePid: the handle's pid now (0 if it closed) is the
    /// record's. Asked only if not settled, the owner last. Only the pid: a start time that can't be read would make
    /// an open window look gone. So if the same process reused the handle, the record stays (see LeftJoinGone).
    public static bool JoinRecordDone(bool settled, Func<bool> samePid, Func<bool> ownedByHost) =>
        (settled || !samePid()) && !ownedByHost();

    /// A look at a handle that a failed join may still hold (LeftJoins says when): forget the handle, and its record
    /// if it has one. Not while a view has its tab (ForgetWindow's), or once its record isn't the one the join left
    /// (leftRecord): the window was taken again, or is being taken.
    /// samePid: as in JoinRecordDone, asked last. If it still matches, the window is still there, or its process
    /// reused the handle (the two can't be told apart), so the record stays. Never StillSameWindow: it also opens the
    /// recorded process, which is a game's if a game has both the handle and the pid by now (Decision 18).
    public static bool LeftJoinGone(bool hasTab, bool hasRecord, bool leftRecord, Func<bool> samePid) =>
        !hasTab && (!hasRecord || leftRecord && !samePid());

    /// AttachedWindow.RestoreOwner: the write failed and a Focus window still owns the window, so un-own it (the
    /// owner it should get back may have just closed, say). replaced: the write returned the owner it replaced, so it
    /// worked: nothing more is asked. live: a record made in this run; this run never owned the window of one read
    /// from disk. releasing: the crash path takes no locks (handsOff does), and checks the owners itself.
    /// A Hands off app's window is asked nothing more (Decision 18), and the owner counts only if the handle is
    /// still the recorded window's.
    public static bool RetryUnowned(bool replaced, bool live, bool releasing,
        Func<bool> handsOff, Func<bool> sameWindow, Func<bool> ownedByFocus) =>
        !replaced && live && !releasing && !handsOff() && sameWindow() && ownedByFocus();

    /// Pop out, pop back in and Move to view re-own the tabs' app windows. Only the helper can re-own an admin
    /// window (ViaHelper), so with none running a move that includes one is refused.
    public static bool MoveBlocked(bool helperRunning, IEnumerable<(bool Released, bool ViaHelper)> windows) =>
        !helperRunning && windows.Any(w => !w.Released && w.ViaHelper);
}

/// Why LeftJoins looks at a handle. Look: any event but a destroy. Destroyed: a destroy event, or one may have been
/// missed or handled early (just noted, or the hooks are back after a cancelled logoff). Only Destroyed starts a
/// recheck. Recheck: one of those.
public enum LeftLook { Look, Destroyed, Recheck }

/// Windows that failed joins may still hold (ViewManager.ForgetLeftJoin), by handle, each with the guard record its
/// join left (null: none). A destroy event can be handled just before its window goes, with its pid still there, and
/// no other comes: then the handle is looked at again for up to 2 s, as the helper does (Ops.Forget). A recheck is
/// part of its note, so a handle has one at most, and it ends with its note. Pure: the caller reads the windows and
/// runs the timer. UI thread only.
public sealed class LeftJoins<T> where T : class
{
    public const int RecheckMs = 100, MaxRechecks = 20;

    sealed class Left(T? record)
    {
        public readonly T? Record = record;
        public int Rechecks; // still to come. 0: no recheck is running
    }
    readonly Dictionary<IntPtr, Left> _left = new();

    /// Notes the handle in place of any earlier note. Not while a view has its tab: that's ForgetWindow's.
    public bool Note(IntPtr hwnd, bool hasTab, T? record)
    {
        if (!hasTab) _left[hwnd] = new(record);
        return !hasTab;
    }

    /// Every window event asks this: one lookup, and nothing is allocated.
    public bool Has(IntPtr hwnd) => _left.ContainsKey(hwnd);

    /// Copies: a look can remove its handle's note.
    public IntPtr[] Handles => [.. _left.Keys];
    public IntPtr[] Rechecking => [.. _left.Where(x => x.Value.Rechecks > 0).Select(x => x.Key)];

    /// True: the note is gone, and the caller forgets the handle and record (its record now, null: none). False:
    /// the caller changes nothing. quitting stops the recheck, which then asks nothing more.
    public bool Forget(IntPtr hwnd, LeftLook why, bool quitting, bool hasTab, T? record, Func<bool> samePid)
    {
        if (!_left.TryGetValue(hwnd, out var left)) return false;
        if (quitting) left.Rechecks = 0;
        if (why == LeftLook.Recheck)
        {
            if (left.Rechecks == 0) return false;
            left.Rechecks--; // first, so one that throws still ends
        }
        if (OwnerRules.LeftJoinGone(hasTab, record != null, record == left.Record, samePid)) return _left.Remove(hwnd);
        if (hasTab || record != left.Record) left.Rechecks = 0; // in a view, or taken again
        else if (why == LeftLook.Destroyed && !quitting && left.Rechecks == 0) left.Rechecks = MaxRechecks;
        return false;
    }
}
