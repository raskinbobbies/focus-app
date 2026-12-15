namespace FocusApp;

/// When a held app window may be on screen, and where a quietly restored one goes (owner report, fractal-f: the
/// popped-out AI view's Claude window sat over the main window's Entertainment view after a restart). Pure: no WPF,
/// no Win32.
public static class StrayRule
{
    /// After a restore or a view switch: a held window found visible whose view isn't the one its host shows, or
    /// whose host isn't on screen, is hidden. Never during Show all windows (every window shows then), and never a
    /// window Focus can't hide itself (an admin window: the helper hides it). Hands off is checked before this.
    public static bool Hide(bool visible, bool hostShowsView, bool hostShown, bool showingAll, bool viaHelper) =>
        visible && !showingAll && !viaHelper && !(hostShowsView && hostShown);

    /// HideStrays' line: "hidden" only when the hide took effect (HideRule said Hidden and the window isn't visible
    /// now); otherwise why not. Process name only.
    public static string HideLine(string after, string process, bool hidRule, string end, bool stillVisible) =>
        hidRule && !stillVisible
            ? $"stray window after {after}: [{process}] of a view not on screen was visible, hidden"
            : $"stray window after {after}: [{process}] of a view not on screen is visible, not hidden ({(hidRule ? "shown again" : end)})";

    /// The Focus view window in front of host: the first of others above host in topDown (EnumWindows' order, one
    /// list, no window asked). Zero when host is above all of them, or isn't in the list.
    public static IntPtr FrontOver(IEnumerable<IntPtr> topDown, IntPtr host, ICollection<IntPtr> others)
    {
        var first = IntPtr.Zero;
        foreach (var h in topDown)
        {
            if (h == host) return first;
            if (first == IntPtr.Zero && others.Contains(h)) first = h;
        }
        return IntPtr.Zero;
    }

    /// The cause a quiet restore shows with when its view window is behind another Focus window: the layout then
    /// takes no keyboard (no SetForegroundWindow), so nothing of that view comes over the window in front.
    public const string BehindCause = "restore, behind another Focus window";

    /// The cause to show a quietly restored tab with: frontOver from FrontOver.
    public static string RestoreCause(IntPtr frontOver) => frontOver == IntPtr.Zero ? "restore" : BehindCause;

    /// A maximised or minimised window is restored before its layout: with SW_RESTORE, which activates it, unless
    /// the layout takes no keyboard (BehindCause); then SW_SHOWNOACTIVATE, as the helper path always does.
    public static bool RestoreActivates(bool noKeyboard) => !noKeyboard;

    public enum Behind { Nothing, SinkUnderFront, LiftHost }

    /// After a quiet restore into a view window behind another Focus window (front). The layout itself never
    /// changes z-order and takes no keyboard, so this is only about where the app put its own window. The foreground
    /// is the one read before the layout (review-285 R1): what the restore did never counts as the app's doing.
    /// - another app has the foreground (a game, a Hands off app, anything not Focus's): nothing moves;
    /// - the restored window has it (the app came up in front by itself): its own view window comes up under it,
    ///   without activation, so the keyboard is never left in a covered window, and no Focus window goes over an app
    ///   the user is in;
    /// - a Focus window has it and the app put its window above front: the app window goes just under front.
    /// foregroundWasFocus: a Focus window or a window held in one (review-285 R2).
    public static Behind AfterBehindRestore(bool frontOver, bool foregroundWasRestored, bool foregroundWasFocus, bool restoredAboveFront) =>
        !frontOver ? Behind.Nothing
        : foregroundWasRestored ? Behind.LiftHost
        : foregroundWasFocus && restoredAboveFront ? Behind.SinkUnderFront
        : Behind.Nothing;
}
