namespace FocusApp;

/// When a hidden attached window surfaces or takes foreground (e.g. clicking a pinned taskbar icon, tray icon,
/// or Start menu shortcut for a single-instance app whose window lives in another Focus view), decide whether
/// to switch Focus directly to that view and select its tab instead of re-hiding it.
public static class HiddenWakeRule
{
    /// Grace window after Focus itself hides a window, so an app resisting SW_HIDE during a view switch never bounces back.
    public const long HideGraceMs = 1500;

    /// Real user input must have happened within this window so unsolicited background wake-ups never hijack the current view.
    public const long InputWindowMs = 1500;

    static readonly HashSet<string> ShellSurfaces = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Progman",
        "WorkerW",
    };

    /// True for Windows taskbar, tray overflow, and desktop shell surface window classes (ordinal).
    public static bool IsShellSurface(string? windowClass) =>
        !string.IsNullOrEmpty(windowClass) && ShellSurfaces.Contains(windowClass);

    /// True only when no quiet/full-screen app is in front, no Office launch is in flight for another showing view,
    /// the wake was foreground- or shell-triggered, the post-hide grace window has elapsed, real user input
    /// occurred within InputWindowMs, and a hidden browser waking without a shell trigger while a Focus view
    /// window is visible does not hijack-switch views (it re-hides and notifies with a prominent toast instead).
    public static bool ShouldSwitchToView(
        bool quietInFront,
        bool isForegroundOrShellTriggered,
        long nowMs,
        long lastHiddenAtMs,
        long lastInputAgeMs,
        bool officeLaunchInFlight = false,
        bool isBrowser = false,
        bool shellTriggered = false,
        bool focusHostVisible = false) =>
        !quietInFront
        && !officeLaunchInFlight
        && !(isBrowser && !shellTriggered && focusHostVisible)
        && isForegroundOrShellTriggered
        && (lastHiddenAtMs == HiddenBrowserRule.Never || nowMs - lastHiddenAtMs >= HideGraceMs)
        && lastInputAgeMs >= 0
        && lastInputAgeMs <= InputWindowMs;
}
