namespace FocusApp;

/// The view overlay's two halves (Decision 16, changed owner 2026-11-28): the wheel over the views half steps
/// through views, over the apps half through the view's tabs. The pure parts: wheel notches, stepping with wrap
/// and which tabs are stops.
public static class PillWheel
{
    /// One notch of a standard wheel (WHEEL_DELTA).
    public const int Notch = 120;
    /// At most one switch this often; notches turned meanwhile add up and the next switch goes that much further.
    public const int MinSwitchGapMs = 90;

    /// How long a switch asked for at now (ms ticks) must wait after the last switch at last: zero when it may
    /// go now.
    public static int WaitMs(long now, long last)
    {
        var since = now - last;
        return since >= MinSwitchGapMs || since < 0 ? 0 : (int)(MinSwitchGapMs - since);
    }

    /// Steps from index at (-1: none of them) by steps (positive: down the list), wrapping round. From none,
    /// one step down is the first and one up the last. -1 when the list is empty.
    public static int Step(int at, int steps, int count)
    {
        if (count <= 0) return -1;
        if (at < 0 || at >= count) at = steps > 0 ? -1 : 0;
        return ((at + steps) % count + count) % count;
    }

    /// The stop steps away from from, through only the items that are stops, in all's order, wrapping. From an
    /// item that isn't a stop (a greyed tab that is shown), one step goes to the stop next to it that way; from
    /// none (null, or gone), as Step from none. Null when nothing is a stop.
    public static T? Next<T>(IList<T> all, Func<T, bool> isStop, T? from, int steps) where T : class
    {
        var stops = all.Where(isStop).ToList();
        if (stops.Count == 0) return null;
        var i = from == null ? -1 : all.IndexOf(from);
        int at;
        if (i < 0) at = -1;
        else if (isStop(from!)) at = stops.IndexOf(from!);
        else
        {
            var before = all.Take(i).Count(isStop);
            at = steps > 0 ? before - 1 : before; // -1 or Count: Step's "none", from the matching end
        }
        return stops[Step(at, steps, stops.Count)];
    }

    /// A view the wheel stops at: any but a parked one (resuming reopens its files, so only a click on its row does
    /// that). A popped-out view is a stop (owner 2026-12-04): its own window comes to the front, as a click on its
    /// row brings it (ViewManager.Open), whichever pill the wheel turns over.
    public static bool IsViewStop(bool parked) => !parked;

    /// Whether turning the wheel over the floating pill's open list dismisses it and steps views/tabs instead
    /// of scrolling the list: true when all rows fit (no vertical scroll range, allowing sub-pixel DPI rounding).
    public static bool ShouldDismissListOnWheel(double scrollableHeight) => scrollableHeight <= 0.5;

    /// A tab the wheel stops at: an app, email or web tab of the tab bars. Not a greyed closed tab (stepping onto
    /// it would start the app or open the file) or an admin tab whose helper stopped (its click restarts the helper).
    /// The list still offers those, and picking one there does what a click does.
    public static bool IsStop(bool isEmail, bool isClosed, bool helperStopped) => !isClosed && !helperStopped;

    /// The tabs in tab-bar order when no view window shows them: top, then left (by its groups), then bottom;
    /// the view's own order within each. area: 0 top, 1 left, 2 bottom.
    public static List<T> ByArea<T>(IEnumerable<T> tabs, Func<T, int> area, Func<T, int> group) =>
        tabs.Select((t, i) => (t, i))
            .OrderBy(x => area(x.t))
            .ThenBy(x => area(x.t) == 1 ? group(x.t) : 0)
            .ThenBy(x => x.i)
            .Select(x => x.t).ToList();

    /// Where the wheel steps from: the item it last switched to, while that is still offered and nothing else
    /// has been shown since (a popped-out tab doesn't become the view's shown tab, and a switch may not have
    /// landed); else what is shown now.
    public static T? From<T>(IList<T> offered, T? shown, T? lastPick, T? shownAtPick) where T : class =>
        lastPick != null && ReferenceEquals(shown, shownAtPick) && offered.Contains(lastPick) ? lastPick : shown;

    /// After a wheel switch while this view's own app window has the foreground (RaiseUnactivated): its view window
    /// still goes to the top unless it is the foreground itself, or isn't on screen. Owner report, fractal-f: the
    /// wheel to a popped-out view whose app window had the foreground left its window under the main one.
    public static bool RaiseWhenOwned(bool windowIsForeground, bool onScreen) => !windowIsForeground && onScreen;

    /// Wheel switches closer together than this are one run: a not-activated note is logged and hinted once a run.
    public const int RunGapMs = 3000;

    /// A wheel switch at now starts a new run (last: the run's last switch).
    public static bool NewRun(long now, long last) => now - last >= RunGapMs || now < last;

    /// What a wheel line calls the window in front: its class, or only "a Hands off app", which is never asked
    /// for its class (Decision 18).
    public static string FrontName(bool none, Func<bool> handsOff, Func<string> className) =>
        none ? "no window" : handsOff() ? "a Hands off app" : className();

    /// After a wheel switch (ViewManager.WheelFront): the log line, or null when the view took the foreground.
    /// activated: Focus has the foreground. raised: the view's window lies above the window that has it (or no
    /// window has it); tabRaised: its shown tab's window does too. inFront: that window, for the log (FrontName).
    public static string? FrontNote(bool activated, bool raised, bool tabRaised, string inFront) =>
        activated ? null
        : !raised ? $"front refused ({inFront} stays above)"
        : !tabRaised ? $"in front, not activated, but the shown tab stays below {inFront}"
        : $"in front, not activated (Windows kept the keyboard on {inFront})";
}

/// Adds up wheel deltas, high-resolution ones too (a precision touchpad or a free-spinning wheel sends less
/// than a notch at a time), into whole steps. Down (a negative delta) is a positive step: down the list.
public sealed class WheelSteps
{
    int _sum;

    public int Add(int delta)
    {
        // A turn the other way starts afresh: what was left over belongs to the old direction.
        if (_sum != 0 && Math.Sign(delta) != Math.Sign(_sum)) _sum = 0;
        _sum += delta;
        var notches = _sum / PillWheel.Notch;
        _sum -= notches * PillWheel.Notch;
        return -notches;
    }

    public void Reset() => _sum = 0;
}
