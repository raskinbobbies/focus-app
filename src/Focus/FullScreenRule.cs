namespace FocusApp;

/// Pure decision logic for detecting when a held app window inside a Focus view has gone full-screen
/// so Focus's own overlays (left tab bar and right email panel) hide instead of drawing on top of it.
public static class FullScreenRule
{
    /// Window rectangle covers the entire monitor bounds (rcMonitor, not rcWork).
    public static bool CoversMonitor(int left, int top, int right, int bottom, int monLeft, int monTop, int monRight, int monBottom) =>
        left <= monLeft && top <= monTop && right >= monRight && bottom >= monBottom;

    /// Held window is full-screen: live/held, visible, not minimized, not maximized (zoomed), covers its full monitor,
    /// and has no caption unless the shell reports a full-screen app is running.
    public static bool IsHeldFullScreen(bool isHeldWindow, bool isVisible, bool isIconic, bool isZoomed, bool coversMonitor, bool hasCaption, bool shellSaysFull) =>
        isHeldWindow && isVisible && !isIconic && !isZoomed && coversMonitor && (!hasCaption || shellSaysFull);

    /// Whether Focus's view overlays (_side and _mail) should hide for a full-screen held app.
    public static bool ShouldHideOverlays(bool heldFullScreen) => heldFullScreen;
}
