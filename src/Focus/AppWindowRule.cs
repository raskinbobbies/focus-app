namespace FocusApp;

/// Which windows Native.ListAppWindows lists, and the order it asks in. Pure, so the tests can check that order: a
/// window that's Hands off, or whose app name can't be read while anything is on the Hands off list, is asked nothing
/// but its pid. Settings and restore's file reopen already skipped a window they can't name; the picker now does too.
public static class AppWindowRule
{
    /// The window's title if it's listed, else null. seen: HandsOff.LookPid's answer for the pid (null: it's gone).
    public static string? Title(IntPtr h, IntPtr exclude, uint self, Func<IntPtr, uint> pid, Func<uint, ZSeen?> seen,
        Func<IntPtr, bool> visible, Func<IntPtr, bool> owned, Func<IntPtr, bool> toolWindow, Func<IntPtr, bool> cloaked,
        Func<IntPtr, string?> title)
    {
        if (h == exclude) return null;
        var p = pid(h);
        if (p == 0 || p == self) return null;
        if (!AskRules.MayAsk(seen(p))) return null; // listed or unknown: nothing more is asked
        if (!visible(h) || owned(h) || toolWindow(h) || cloaked(h)) return null;
        return title(h) is { } t && !string.IsNullOrWhiteSpace(t) ? t : null;
    }
}
