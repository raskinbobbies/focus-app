namespace FocusApp;

/// Where a view window's toast floats (owner, 2026-12-04: "the undo toast should be an overlay instead of changing
/// window sizes"): bottom centre of the content area, a gap above its bottom edge. Pure, so the tests can run it.
public static class ToastPlace
{
    /// The gap (DIPs) between the card and the content area's bottom edge, which is the bottom tab area's top.
    public const double GapDips = 22;
    /// Transparent room (DIPs) under the card in the toast's window, so its drop shadow and 8 px slide-up aren't clipped.
    public const double BelowDips = 22;
    /// Transparent room (DIPs) on each side of the card in the toast's window, so its drop shadow isn't clipped.
    public const double ShadowSideDips = 18;
    /// Transparent room (DIPs) above the card in the toast's window, so its drop shadow isn't clipped.
    public const double ShadowTopDips = 14;
    /// The room (DIPs) kept clear on each side of the card (at least ShadowSideDips so the shadow stays inside host).
    public const double SideDips = 18;

    /// The widest the card may be (DIPs) in a content area hostDips wide; never below min, so a very narrow area still
    /// gets a readable card (the window is then clamped to the area).
    public static double MaxWidth(double hostDips, double min = 160) => Math.Max(min, hostDips - 2 * SideDips);

    /// The toast's window (pixels): w×h (the card plus below), centred across host, its card gap above host's bottom
    /// edge (so the window's bottom is gap - below above it). Never wider or taller than host, never above its top.
    public static Box At(Box host, int w, int h, int gap, int below)
    {
        w = Math.Clamp(w, 0, Math.Max(0, host.Width));
        h = Math.Clamp(h, 0, Math.Max(0, host.Height));
        var left = host.Left + (host.Width - w) / 2;
        var top = Math.Max(host.Top, host.Bottom - gap + below - h);
        return new Box(left, top, left + w, top + h);
    }

    /// The window shows only while a message is showing, the view window is shown and not minimised, and the content
    /// area has a size; otherwise it is hidden (and follows the view when that moves, minimises or hides).
    public static bool Shows(bool messageShown, bool viewVisible, bool minimised, bool hostHasSize) =>
        messageShown && viewVisible && !minimised && hostHasSize;

    /// The toast's window is being hidden: the keys (F6 had brought them in: hadKeys, read before hiding, since hiding
    /// the active window clears it) go back to the view only when the message itself went (Esc, a button, its time).
    /// A view that minimised or hid takes its overlays with it and leaves the keys to Windows.
    public static bool KeysBackToView(bool hadKeys, bool messageShown) => hadKeys && !messageShown;
}
