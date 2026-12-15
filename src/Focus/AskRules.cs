namespace FocusApp;

/// What Focus may ask of another app's window (Decision 18): pure, so the tests can check that a Hands off one
/// is never passed on. seen: what the list says of a window (HandsOff.Look), null once it's gone.
public static class AskRules
{
    /// Only a window with a known, unlisted name, or a held one that still has its saved pid.
    public static bool MayAsk(ZSeen? seen) => seen is ZSeen.Fine or ZSeen.HeldUnknown;

    /// Whose keyboard layout maps Alt+`. Shared: the window in front isn't asked, so SharedKey decides.
    public enum Layout { Own, Front, Shared }

    /// thread: the window in front's, 0 if there's none or it's gone.
    public static Layout LayoutFrom(uint thread, bool own, ZSeen? seen) =>
        thread == 0 || own ? Layout.Own : MayAsk(seen) ? Layout.Front : Layout.Shared;

    /// The key left of 1 if every installed layout has the same one there (keys: each layout's, 0 if it isn't
    /// punctuation), else 0. Whichever of them a game uses, Focus then takes no other key from it.
    public static uint SharedKey(IEnumerable<uint> keys) => keys.Distinct().Take(2).ToList() is [var only] ? only : 0;

    /// The mouse button went down on root, as far as Focus can tell: root's frame covers the cursor, and no window
    /// above it does. A Hands off window above root can't be asked where it is, so the look stops there (also if
    /// root isn't in the list). Then only root having the mouse itself counts (hasPress).
    public static bool PressedOn(IntPtr root, Func<IEnumerable<IntPtr>> topDown, Func<IntPtr, ZSeen?> seen,
        Func<IntPtr, bool> covers, Func<bool> hasPress)
    {
        if (!MayAsk(seen(root)) || !covers(root)) return false;
        foreach (var h in topDown())
        {
            if (h == root) return true;
            if (seen(h) is not { } s) continue; // gone since
            if (!MayAsk(s)) break;
            if (covers(h)) return false;
        }
        return MayAsk(seen(root)) && hasPress();
    }

    /// root is in front, and it or a child window of it has captured the mouse, so the press went to it whatever
    /// lies above. capture: its thread's, which can be another app's window (child windows share input).
    public static bool HasPress(IntPtr root, IntPtr foreground, Func<IntPtr> capture, Func<IntPtr, ZSeen?> seen,
        Func<IntPtr, IntPtr> rootOf) =>
        foreground == root && capture() is var c && c != IntPtr.Zero
        && (c == root || (MayAsk(seen(c)) && rootOf(c) == root));
}
