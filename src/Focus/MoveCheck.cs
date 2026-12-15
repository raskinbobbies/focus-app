namespace FocusApp;

/// Is a window Focus is about to re-own still the one it holds? Listed: its app is on the Hands off list. Unsure:
/// Focus can't confirm it, which never means that it's gone.
public enum MoveSeen { Same, Listed, Unsure }

/// Focus changes a held window's owner when its tab moves. Its handle may be another app's by now, even a game's
/// (Decision 18), so it's checked first. Pure (MoveReads makes the reads). It can still change after the check.
public static class MoveCheck
{
    /// pid: the handle's, 0 if it's gone. look: HandsOff.LookPid, which doesn't compare the pids, so that comes
    /// first. The name is never an old one (maxAgeMs 0). start: ungated, as 0 for a just-listed app would look like
    /// a missing start time. ownedByFocus: asked only if one start time is missing, after a second look at the name.
    public static MoveSeen Check(uint savedPid, long savedStart, Func<uint> pid, Func<uint, uint, long, ZSeen?> look,
        Func<uint, long> start, Func<bool> ownedByFocus)
    {
        if (Named() is not MoveSeen.Same and var no) return no;
        var now = start(savedPid);
        if (now != savedStart)
        {
            if (now != 0 && savedStart != 0) return MoveSeen.Unsure;
            if (Named() is not MoveSeen.Same and var since) return since;
            if (!ownedByFocus()) return MoveSeen.Unsure;
        }
        return SamePid() ? MoveSeen.Same : MoveSeen.Unsure;

        bool SamePid() => pid() is var p && savedPid != 0 && p == savedPid;

        // Its name, with the same pid before and after.
        MoveSeen Named()
        {
            if (!SamePid()) return MoveSeen.Unsure;
            var seen = look(savedPid, savedPid, 0);
            if (!AskRules.MayAsk(seen)) return seen == ZSeen.Listed ? MoveSeen.Listed : MoveSeen.Unsure;
            return SamePid() ? MoveSeen.Same : MoveSeen.Unsure;
        }
    }

    /// What you're told. Never to give it back: a refusal doesn't confirm that it's the same window, not even Listed.
    /// ✕ would open its process even if it's listed, and could change another app's window, or drop the record of a
    /// hidden one. app: its saved process name, "?" if it couldn't be read.
    public static string Message(MoveSeen why, string app, HandsOffList list)
    {
        // Listed is about the name its pid has now, maybe another app's, so the saved one must be on the list too.
        var listed = why == MoveSeen.Listed && app is not ("" or "?") && (list.Matches(app) || list.Matches(app + ".exe"));
        // Windows cuts a balloon off at 255 characters, so a long name must not push the advice out.
        var name = app is "" or "?" ? "this app" : app.Length > 30 ? app[..29] + "…" : app;
        return (listed ? $"{name} is on the Hands off list" : $"Focus can't confirm that {name} is the same window")
            + ", so nothing was moved. Leave its tab and Focus open, and tell me. "
            + "Don't give it back, close its view or quit Focus.";
    }
}

/// What Focus may change once the windows are checked. Pure.
static class MoveGate
{
    /// A move: checks every window, then runs change once, but only if all pass. Otherwise nothing is changed, and
    /// this returns the first that failed. Rehost never writes to a released or given-back window, so a move skips it.
    public static (T Window, MoveSeen Why)? Run<T>(IEnumerable<T> windows, Func<T, (bool Released, bool GivenBack)> state,
        Func<T, MoveSeen> check, Action change)
    {
        foreach (var w in windows)
            if (state(w) is (false, false) && check(w) is not MoveSeen.Same and var why) return (w, why);
        change();
        return null;
    }

    /// A take-back, with the helper's reply. Once that's Ok the helper holds the window, so this returns Ok even if
    /// the owner is left as it is. held comes first: GiveBackHandsOff skips a tab whose helper has stopped.
    /// Not a move's skip: setOwner (the owner's read and write) doesn't look at GivenBack, so it could take back a
    /// window that was given back while Focus waited. inView: its view still has the tab.
    public static HelperStatus TakeBack(HelperStatus reply, Action held, Func<(bool Released, bool GivenBack)> state,
        Func<bool> inView, Func<MoveSeen> check, Action setOwner, Action<string> skipped)
    {
        if (reply != HelperStatus.Ok) return reply;
        held();
        if (state() is not (false, false)) skipped("given back");
        else if (!inView()) skipped("its tab has left the view");
        else if (check() is not MoveSeen.Same and var why) skipped(why.ToString());
        else setOwner();
        return HelperStatus.Ok;
    }
}
