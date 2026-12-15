namespace FocusApp;

/// How a hide ended. Only Hidden means it was attempted. A refusal (OtherPid, HandsOff) says nothing about whether
/// the window is hidden, or still there.
public enum HideEnd { GivenBack, Admin, OtherPid, HandsOff, Hidden }

/// The checks before Focus hides a held window (Decisions 5 and 18), whose handle can be another app's by now. Pure, so
/// the tests can check their order. A refusal leaves the window exactly as it is: nothing after that check runs.
public static class HideRule
{
    /// givenBack: WindowTab.GivenBack. pid: the window's pid now. seen: what the list says of that pid
    /// (HandsOff.LookPid). It's Fine for any pid with an empty list, and for any known, unlisted name, so it can't
    /// replace the pid checks. releasing, given and hiddenByApp: what a crash give-back on another thread has done.
    public static HideEnd Run(Func<bool> givenBack, bool viaHelper, uint savedPid, Func<uint> pid,
        Func<uint, ZSeen?> seen, Action hide, Func<bool> releasing, Func<bool> given, Func<bool> hiddenByApp, Action showAgain)
    {
        // Never hide a window we've given back: nothing would bring it back again.
        if (givenBack()) return HideEnd.GivenBack;
        if (viaHelper) return HideEnd.Admin;
        var now = pid();
        if (savedPid == 0 || now != savedPid) return HideEnd.OtherPid;
        if (!AskRules.MayAsk(seen(now))) return HideEnd.HandsOff;
        if (pid() != savedPid) return HideEnd.OtherPid;
        if (givenBack()) return HideEnd.GivenBack;
        hide();
        // A crash give-back on another thread may have shown it between the check and the hide: show it
        // again, unless that give-back left it hidden for its app (ReleaseHidden). Only after a hide: following a
        // refusal, this would show a window that failed its checks.
        Interlocked.MemoryBarrier();
        if (releasing() && given() && !hiddenByApp()) showAgain();
        return HideEnd.Hidden;
    }

    /// The debug.log line for a refusal, if there's one to write: never a handle, pid, title or app name. None once a
    /// crash give-back has started (releasing), as it must do no file IO.
    public static string? LogLine(HideEnd end, bool releasing, LogLimit limit, long now)
    {
        if (end is not (HideEnd.OtherPid or HideEnd.HandsOff) || releasing || !limit.Allow(now, out var dropped)) return null;
        var why = end == HideEnd.OtherPid ? "its process isn't the one it was added with" : "it's Hands off, or its app's name can't be read";
        return $"a tab's window was left as it is, not hidden: {why}{(dropped == 0 ? "" : $" ({dropped} lines before it left out)")}";
    }
}
