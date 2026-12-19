namespace FocusApp;

/// The keys the open overview takes. Typed text comes separately (Press's typed).
public enum OvKey { None, Left, Right, Up, Down, Enter, Escape, Back }

/// What a key press does: stay open (with the new selection and filter), switch to the selected view, or close.
public enum OvAct { Stay, Pick, Close }

/// The overview's pure rules for getting in and out (fractal PR 9a): when Alt+Q is registered, when the overview may
/// open, the keys inside it, and when background pictures are taken.
public static class OverviewKeys
{
    /// Alt+Q is registered only with the setting on and a window in front whose app Focus may ask about (or Focus's
    /// own, or none): a Hands off or unknown app in front keeps its Alt+Q.
    public static bool WantHotkey(bool settingOn, bool noWindow, bool own, ZSeen? seen) =>
        settingOn && MayOpen(noWindow, own, seen);

    /// The overview never opens over a Hands off or unknown app in front, however it's asked for.
    public static bool MayOpen(bool noWindow, bool own, ZSeen? seen) => noWindow || own || AskRules.MayAsk(seen);

    /// The tooltip of the overview buttons: Alt+Q is named only while the shortcut is on (it isn't a key otherwise).
    public static string Tip(bool shortcutOn) => shortcutOn ? "Overview of all views (Alt+Q)" : "Overview of all views";

    /// The 60-second last-seen refresh runs while the overview shortcut is on and the overview has been opened in
    /// this run, or while multi-view taskbar tabs are active (so inactive view preview cards show real screenshots).
    public static bool BackgroundCaptures(bool settingOn, bool openedThisRun, bool hasTaskbarTabs = false) =>
        (settingOn && openedThisRun) || hasTaskbarTabs;

    /// Alt+Q wanted or not, against whether it is registered or waiting on a retry: what to do. Giving it up always
    /// drops a pending retry too, so the retry can't take it back while a Hands off app is in front.
    public static (bool Register, bool Unregister, bool DropRetry) KeyPlan(bool want, bool registered, bool missing) =>
        (want && !registered && !missing, !want && registered, !want && missing);

    /// The views whose name contains the filter (any case), in grid order; all of them for an empty filter.
    public static List<int> Matching(IReadOnlyList<string> names, string filter) =>
        Enumerable.Range(0, names.Count)
            .Where(i => filter.Length == 0 || names[i].Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToList();

    /// One key in the overview. at: the selected tile among the count shown, cols to a row. typed: text typed
    /// (filters the views; the selection goes to the first match). Esc clears a filter first, then closes.
    public static (OvAct Act, int At, string Filter) Press(OvKey key, string? typed, int at, string filter, int count, int cols)
    {
        if (!string.IsNullOrEmpty(typed) && !typed.Any(char.IsControl)) return (OvAct.Stay, 0, filter + typed);
        cols = Math.Max(1, cols);
        at = count == 0 ? 0 : Math.Clamp(at, 0, count - 1);
        return key switch
        {
            OvKey.Escape => filter.Length > 0 ? (OvAct.Stay, 0, "") : (OvAct.Close, at, filter),
            OvKey.Back => (OvAct.Stay, 0, filter.Length > 0 ? filter[..^1] : filter),
            OvKey.Enter => (count > 0 ? OvAct.Pick : OvAct.Stay, at, filter),
            OvKey.Left => (OvAct.Stay, Math.Max(0, at - 1), filter),
            OvKey.Right => (OvAct.Stay, Math.Min(Math.Max(0, count - 1), at + 1), filter),
            OvKey.Up => (OvAct.Stay, at - cols >= 0 ? at - cols : at, filter),
            OvKey.Down => (OvAct.Stay, at + cols < count ? at + cols : at, filter),
            _ => (OvAct.Stay, at, filter),
        };
    }

    /// What a click picks: the view of the tile or pane under it (9a switches to the view as it was; landing on the
    /// pane is 9b), or null: empty space, back to the view it was opened from.
    public static string? PickedView(OvLand? land) => land?.ViewId;

    /// A view can be closed whenever at least one view exists (closing the last view opens the empty state).
    public static bool CanCloseView(int totalViews) => totalViews >= 1;

    /// Inputs that determine the overview's drawn layout, used to skip redundant redraws.
    public readonly record struct OvDrawKey(double Width, double Height, double DpiX, double DpiY, string Filter, int Version);

    /// Whether the overview should draw: only with a positive finite window size and when size, DPI, filter,
    /// or view/tab state has changed since the last draw.
    public static bool ShouldDraw(OvDrawKey? previous, double width, double height, double dpiX, double dpiY,
        string filter, int version, out OvDrawKey next)
    {
        next = new(width, height, dpiX, dpiY, filter, version);
        return double.IsFinite(width) && width > 0 && double.IsFinite(height) && height > 0 && previous != next;
    }
}
