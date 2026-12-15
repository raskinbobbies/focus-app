namespace FocusApp;

/// Pure rules for the shown tab: what its log lines say, and when a late admin raise is put right. No window calls.
public static class TabShowRules
{
    /// How long after the last switch the one look for windows left showing runs (LeftShowing).
    public const int CheckAfterMs = 700;
    /// And the second, last look, for a window its app shows again a little later.
    public const int CheckAgainMs = 2500;

    public enum ClickNext { Nothing, LogOnly, LogAndShow }

    /// What to do once a tab was clicked. WPF selects the pressed tab only if it got the keyboard focus, so a
    /// press can do nothing at all. plain: a left press with no Ctrl or Shift, on the tab itself (not one of its
    /// buttons), let go on the same tab with no drag. A popped-out tab never stays selected (Reselect), and a
    /// greyed tab's click reopens it, so neither is shown here. changed: the press showed the tab, or the shown tab
    /// changed at all before the button was let go (a new window joined, say): that newer change stays.
    public static ClickNext AfterClick(bool plain, bool selected, bool shown, bool changed, bool poppedOut, bool closed) =>
        !plain || poppedOut || selected && shown ? ClickNext.Nothing
        : closed || changed ? ClickNext.LogOnly : ClickNext.LogAndShow;

    /// The window in front, for a log line. Nothing is asked about a Hands off window.
    public static string FrontKind(bool none, bool shownTab, Func<bool> focus, Func<bool> handsOff) =>
        none ? "no window" : shownTab ? "the shown tab's window" : focus() ? "Focus"
        : handsOff() ? "a Hands off app" : "another window";

    /// Why a tab list showed a tab Focus didn't ask for. pressed: the mouse is down on that very tab. dragged: a
    /// tab drag is under way (of that tab, if pressed). captured: the list has the mouse with no press on that tab
    /// (a WPF list then selects what the pointer passes over).
    public static string ListCause(bool pressed, bool dragged, bool captured, bool keyboard) =>
        dragged ? pressed ? "drag" : "list, while another tab was dragged"
        : pressed ? "click" : captured ? "list, pointer moved with the button down" : keyboard ? "key" : "list, no press or key";

    /// A held window to report after a switch: it should be hidden, but is on show. Popped-out windows have their
    /// own place, admin windows are never hidden, and a Hands off app's window is never asked (visible isn't run).
    /// A tab that is meant to be on show after a switch: the shown tab, or (split panes) the tab another pane of the
    /// same view shows (ViewWindow.ShownWindowsHere). The latter was reported "left showing" after every switch in
    /// the other pane (owner glitch reports 2026-12-04). A pane of another view hosted here doesn't count.
    public static bool ShownAfterSwitch(bool active, bool sameView, bool shownInAPane) => active || sameView && shownInAPane;

    public static bool LeftShowing(bool shownTab, bool givenBack, bool poppedOut, bool admin, Func<bool> handsOff, Func<bool> visible) =>
        !shownTab && !givenBack && !poppedOut && !admin && !handsOff() && visible();

    /// The admin helper raises a window some time after it's asked. If another tab was shown meanwhile, the raise
    /// can land above that tab's window: put the shown one back above it, unless the admin app has the
    /// foreground (it came forward by itself), a popped-out window has it (the raise would cover that), or this
    /// view isn't on top. above is asked last (it lists the z-order).
    public static bool PutShownBack(bool stillShown, bool shownIsLocalWindow, bool viewOnTop, bool adminInFront, bool poppedInFront, Func<bool> above) =>
        !stillShown && shownIsLocalWindow && viewOnTop && !adminInFront && !poppedInFront && above();

    /// Layout with activate gives the tab the keyboard only when the window in front, or one that owns it, is this
    /// view or one of its tabs (true). It doesn't when that can't be told (null) or none was found (false).
    /// ownsFront is only asked when activate is true.
    public static bool TakesKeyboard(bool activate, bool? ownsFront) => activate && ownsFront == true;

    /// A debug.log line when Focus didn't try to give that tab the keyboard because it couldn't tell if the window
    /// in front belongs to this view (null). Not for false, or when the layout wasn't run with activate.
    public static bool LogUnknownFront(bool activate, bool? ownsFront) => activate && ownsFront == null;

    /// The same limit as the "shown tab" lines. Alone, up to three nulls per change, 3 s apart, fit within it. Each
    /// line is one layout, which can be for the old tab. Each view window has its own limit. The skipped-line count
    /// isn't a number of clicks, and some skipped lines may never be counted. Very fast switching can still drop
    /// lines; a missing line rules nothing out.
    public static LogLimit UnknownFrontLog() => new(20, 10_000);

    /// a lies above b, in topDown (EnumWindows order). False if either isn't listed.
    public static bool Above(IEnumerable<IntPtr> topDown, IntPtr a, IntPtr b)
    {
        var seen = false;
        foreach (var h in topDown)
        {
            if (h == b) return seen;
            if (h == a) seen = true;
        }
        return false;
    }
}

/// Which window a greyed app tab waits for: the same handle, process, process start and class (restore's "same
/// window" match). A missing or zero value never matches.
public readonly record struct WindowIdentity(long? Hwnd, uint? Pid, long? Start, string? Class)
{
    bool Known => Hwnd is not (null or 0) && Pid is not (null or 0) && Start is not (null or 0) && !string.IsNullOrEmpty(Class);

    public bool Same(WindowIdentity other) => Known && this == other;

    /// One entry per known window: in the first one's place, what merge makes of it and the later one. Entries
    /// with no key, and incomplete ones, all stay.
    public static List<T> MergeRepeats<T>(IEnumerable<T> tabs, Func<T, WindowIdentity?> key, Func<T, T, T> merge)
    {
        var at = new Dictionary<WindowIdentity, int>();
        var list = new List<T>();
        foreach (var t in tabs)
        {
            if (key(t) is { Known: true } k)
            {
                if (at.TryGetValue(k, out var i)) { list[i] = merge(list[i], t); continue; }
                at[k] = list.Count;
            }
            list.Add(t);
        }
        return list;
    }
}

/// At most max lines per windowMs; the next line after that says how many were left out.
public sealed class LogLimit(int max, long windowMs)
{
    long _start;
    int _count = -1; // -1: no line yet
    int _dropped;

    /// Whether to log now. dropped: how many lines were left out since the last one logged.
    public bool Allow(long now, out int dropped)
    {
        dropped = 0;
        if (_count < 0 || now - _start >= windowMs || now < _start) (_start, _count) = (now, 0);
        if (_count >= max) { _dropped++; return false; }
        _count++;
        (dropped, _dropped) = (_dropped, 0);
        return true;
    }
}
