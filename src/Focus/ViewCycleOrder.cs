namespace FocusApp;

/// The pure parts of Alt+` (docs/PLAN.md, Keyboard): the order views are offered in and
/// which is highlighted first. Kept free of windows so it can be checked by reading.
public static class ViewCycle
{
    /// Most recently used first, then the views not used this session in the pill menu's order.
    /// Deleted views (still in recent) and duplicates are left out.
    public static List<T> Order<T>(IEnumerable<T> recent, IReadOnlyList<T> views) where T : class
    {
        var order = new List<T>();
        foreach (var v in recent.Concat(views))
            if (views.Contains(v) && !order.Contains(v)) order.Add(v);
        return order;
    }

    /// The row first highlighted: the previous view (row 1) when the first is the one in front, so a
    /// quick tap flips back; the first otherwise (Focus isn't in front: bring back the last view).
    /// -1 when there is nothing to offer.
    public static int Start(int count, bool firstInFront) =>
        count == 0 ? -1 : firstInFront && count > 1 ? 1 : 0;

    /// Whether Esc goes on to Windows instead of closing the Alt+` switcher or the view overlay's list:
    /// with Ctrl or Win held it is someone else's shortcut (Ctrl+Shift+Esc: Task Manager, Ctrl+Esc and
    /// Win+Esc: Start, Magnifier). The overlay list lets Shift+Esc and Alt+Esc through too. The switcher
    /// (switcher) is used with Alt held, and Shift for going back, so there Alt+Esc and Alt+Shift+Esc
    /// still close it: Windows would otherwise send the front window to the back. Once it is the search
    /// (search), only those: without Alt, Esc is an ordinary key for the search box.
    public static bool EscPassesOn(bool ctrl, bool shift, bool win, bool alt, bool switcher, bool search = false) =>
        ctrl || win || (search && !alt) || (!switcher && (shift || alt));
}
