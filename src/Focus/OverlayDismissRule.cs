namespace FocusApp;

/// Pure decision rule for whether a foreground-window change should dismiss ViewOverlay's open popup (list or task popover).
/// Guards against Focus's own overlay/popup windows, post-open grace windows, and stale out-of-context
/// EVENT_SYSTEM_FOREGROUND deliveries for the window that was already in front when the popup opened.
public static class OverlayDismissRule
{
    public const int OpenGraceMs = 250;

    public static bool ShouldCloseOnForeground(
        IntPtr fg,
        IntPtr overlayHwnd,
        IntPtr popupHwnd,
        IntPtr openedOverFg,
        long nowMs,
        long keepUntilMs)
    {
        if (nowMs < keepUntilMs) return false;
        if (fg == IntPtr.Zero || fg == overlayHwnd || (popupHwnd != IntPtr.Zero && fg == popupHwnd)) return false;
        if (openedOverFg != IntPtr.Zero && fg == openedOverFg) return false;
        return true;
    }
}
