namespace FocusApp;

/// What an Alt+` press does when no cycle switcher is open (pure, unit-tested). Kept apart from
/// ViewCycle.cs, whose keyboard hook needs WPF.
public static class ViewCyclePress
{
    public enum PressAction { Nothing, SwitchAtOnce, OpenSwitcher }

    /// Whether Focus can read Alt's state (GetAsyncKeyState) with fgPid's window in front. Windows
    /// reads every key as up to a lower-integrity process while a higher-integrity window (an admin
    /// app) has the keyboard (UIPI), so "Alt is up" means nothing then. An unknown level counts as
    /// higher. No foreground window: readable (the secure desktop case is handled by the switcher).
    public static bool AltReadable(uint fgPid, uint selfPid, bool? fgOutranksFocus) =>
        fgPid == 0 || fgPid == selfPid || fgOutranksFocus == false;

    /// As above, asking for the level (which opens the process) only if it may be asked (AskRules.MayAsk). A Hands
    /// off process, or one whose name can't be read, counts as higher: Alt's reading isn't trusted.
    public static bool AltReadable(uint fgPid, uint selfPid, ZSeen? seen, Func<bool?> outranks) =>
        AltReadable(fgPid, selfPid, fgPid == 0 || fgPid == selfPid ? false : AskRules.MayAsk(seen) ? outranks() : null);

    /// Alt at an Alt+` press, as far as Focus can tell. Unknown: an elevated window has the keyboard,
    /// so every key reads as up (UIPI). Unconfirmed: it reads up, but the keyboard was with an elevated
    /// window since Focus last saw Alt go down (AltSync.Stale): an Alt press there is hidden from Focus,
    /// and GetAsyncKeyState keeps saying up until Focus sees the next Alt event. The hotkey is MOD_ALT,
    /// so Windows itself had Alt down when it fired: an unconfirmed up counts as held.
    public enum AltAt { Up, Down, Unknown, Unconfirmed }

    public static AltAt AltAtPress(bool readable, bool asyncDown, bool stale) =>
        !readable ? AltAt.Unknown : asyncDown ? AltAt.Down : stale ? AltAt.Unconfirmed : AltAt.Up;

    /// One view: switch to it, unless Alt reads down: then the switcher opens, as typing in it searches
    /// (changed 2026-11-29), and letting go of Alt switches. Alt truly up already (the tap was over before the hotkey ran, and the
    /// reading can be trusted): switch at once. Otherwise open the switcher, which watches for Alt's
    /// release: it takes the foreground (the hotkey gives Focus the right), where UIPI no longer hides
    /// Alt, and its hook sees the key-up.
    public static PressAction Decide(int count, AltAt alt) =>
        count == 0 ? PressAction.Nothing
        : alt == AltAt.Up || (count == 1 && alt != AltAt.Down) ? PressAction.SwitchAtOnce
        : PressAction.OpenSwitcher;

    /// The first of chain (the keyboard window, then each owner up its chain) that is a view window:
    /// attached windows are owned by their view window. Owners are walked with GW_OWNER, not only
    /// GA_ROOTOWNER: that one climbs GetParent, which returns the owner only for WS_POPUP windows, so an
    /// owned ordinary window (Brave, T3 Code) would be its own root and no view would count as in front.
    public static T? HostInChain<T>(IEnumerable<IntPtr> chain, IEnumerable<(IntPtr Handle, T Host)> hosts) where T : class
    {
        var list = hosts.ToList();
        foreach (var h in chain)
            foreach (var (handle, host) in list)
                if (h != IntPtr.Zero && h == handle) return host;
        return null;
    }

    /// Whether the keyboard window belongs to Focus although no view was recognised in front: it is
    /// hidden (the foreground stayed on a window Focus hid after a switch), or a window up its owner
    /// chain is Focus's (a helper-held elevated window owned by a view window). An outside app in
    /// front (Notepad over the window) is not: the view behind it is still the one to bring back.
    /// chainPids: the process of the keyboard window, then of each owner up its chain.
    public static bool KeyboardIsFocus(bool visible, IEnumerable<uint> chainPids, uint selfPid) =>
        !visible || chainPids.Contains(selfPid);

    /// As above, asking whether it's visible only if it may be asked. One that may not is another app's; one
    /// that's gone (seen: null) counts as hidden.
    public static bool KeyboardIsFocus(ZSeen? seen, Func<bool> visible, IEnumerable<uint> chainPids, uint selfPid) =>
        seen == null || (AskRules.MayAsk(seen) && KeyboardIsFocus(visible(), chainPids, selfPid));

    /// The row to highlight first. Only when no view was recognised in front but the keyboard window
    /// is Focus's (KeyboardIsFocus) is a view already on screen skipped: picking it would change
    /// nothing visible. The next view not showing is taken; none: start stays. An outside app in front
    /// never skips: the view behind it (or one popped out on another monitor) is the one to bring back.
    public static int FirstPick<T>(IReadOnlyList<T> order, int start, T? front, bool keyboardIsFocus, Func<T, bool> showing) where T : class
    {
        if (front != null || !keyboardIsFocus || start < 0 || start >= order.Count || !showing(order[start])) return start;
        for (var i = 1; i < order.Count; i++)
        {
            var at = (start + i) % order.Count;
            if (!showing(order[at])) return at;
        }
        return start;
    }
}

/// Whether a reading of Alt as up can be trusted (pure, unit-tested). Keys pressed while an elevated
/// window has the keyboard never reach Focus (UIPI), and GetAsyncKeyState keeps its last value after
/// the keyboard comes back: Alt held down over ExitLag then reads up over T3 Code until it is let go
/// and pressed again. Stale from the keyboard going to an elevated window until Focus sees Alt again:
/// a reading of down, or the cycle hook seeing an Alt key event.
public sealed class AltSync
{
    public bool Stale { get; private set; }

    /// The keyboard went to a window; hidesKeys: one that outranks Focus (or can't be told).
    public void Foreground(bool hidesKeys) { if (hidesKeys) Stale = true; }

    /// A reading of Alt; down means Windows has passed Focus an Alt event since.
    public bool Read(bool down) { if (down) Stale = false; return down; }

    /// The cycle hook saw an Alt key event: the reading is live again.
    public void KeySeen() => Stale = false;
}
