namespace FocusApp;

/// What the Hands off list says of a window. All but Fine count as Hands off. Unknown: its exe name can't be read.
/// HeldUnknown: nor can this one's, but it's a window Focus holds and its pid is still the one it was held with.
public enum ZSeen { Fine, Listed, Unknown, HeldUnknown }

/// One window of a z-order list (EnumWindows, topmost first), with what the Hands off list says of it.
public readonly record struct ZWindow(IntPtr Hwnd, ZSeen Seen)
{
    public bool HandsOff => Seen != ZSeen.Fine;
}

public enum ZGo
{
    /// Leave its place.
    Keep,
    /// Just below Anchor.
    Below,
    /// To the top of its band (topmost or ordinary).
    Top,
    /// Anchor is an edge blocker: below it, then Anchor below that, so it ends up just above Anchor.
    Swap,
    /// Edge blockers only: no safe place now, so none is shown until a later event.
    Wait,
    /// A held app's name can't be read just now: leave what's there, and look again once (LookOnce).
    Unsure,
}

/// Why an overlay is being placed. OnTop: its view is in front. Behind: it isn't, so main's rule is to leave the
/// overlay's place. Demote: it must leave the topmost band, as its view isn't in front.
public enum ZWhen { OnTop, Behind, Demote }

/// Where a window goes. Topmost: its band. Guarded: a Hands off window lies above the view (or app), so no window's
/// owner may move with it (also set when the list doesn't say). Covers: an overlay now lies above a Hands off
/// window it should be below.
public readonly record struct ZPlan(ZGo Go, IntPtr Anchor = default, bool Topmost = false, bool Guarded = false,
    bool Covers = false);

/// One delayed layout after Unsure: a repeated failure alone gets no other until Reset (a foreground change or
/// another tab shown). A maximised app isn't laid out then, as restoring it can activate it. It can still be
/// maximised between that check and the layout, so that layout can change the foreground.
public sealed class LookOnce
{
    bool _asked;
    public bool Ask() => !_asked && (_asked = true);
    public void Reset() => _asked = false;
}

/// Where Focus's overlays and edge blockers go in the z-order (Decision 18). Pure: a Hands off window is never
/// passed to a callback and never the Anchor. Focus doesn't go to the next window above one either: that would
/// put it over the game. So with one right above an app, an open overlay can stay under an app that has no
/// blockers, and new blockers can wait.
public static class ZRules
{
    /// How many windows above the app Blocker looks at for one of its own (past hidden ones).
    const int BlockerLook = 8;

    /// exe: pid's exe name, or null if it can't be read. heldPid: the pid the window was held with, 0 if it isn't held.
    public static ZSeen Seen(HandsOffList list, string? exe, uint pid, uint heldPid) =>
        !list.MatchesOrUnknown(exe) ? ZSeen.Fine : !string.IsNullOrEmpty(exe) ? ZSeen.Listed
        : heldPid != 0 && pid == heldPid ? ZSeen.HeldUnknown : ZSeen.Unknown;

    /// topDown (EnumWindows) down to the lower of a and b (zero: just a), or all of it if one isn't there. seen: null
    /// for a window gone since, which is left out, so the one above it counts as right above the next.
    public static List<ZWindow> DownTo(IEnumerable<IntPtr> topDown, IntPtr a, IntPtr b, Func<IntPtr, ZSeen?> seen)
    {
        var order = new List<ZWindow>();
        var (gotA, gotB) = (false, b == IntPtr.Zero);
        foreach (var h in topDown)
        {
            if (seen(h) is not { } s) continue;
            order.Add(new(h, s));
            gotA |= h == a;
            gotB |= h == b;
            if (gotA && gotB) break;
        }
        return order;
    }

    /// order: every window from the top down to view, or the whole list if view isn't in it. held: the view and its
    /// shown app windows and blockers. blocker: one of those blockers, the only windows a Swap moves.
    public static ZPlan Overlay(IReadOnlyList<ZWindow> order, IntPtr view, IntPtr x, ZWhen when,
        Func<IntPtr, bool> held, Func<IntPtr, bool> blocker, Func<IntPtr, bool> topmost)
    {
        // It must still leave the topmost band when the list can't say where it goes: below its own view.
        if (when == ZWhen.Demote && (order.Count == 0 || order[^1].Hwnd != view || order.Any(w => w.Seen == ZSeen.HeldUnknown)))
            return new(ZGo.Below, view, Guarded: true);
        if (order.Any(w => w.Seen == ZSeen.HeldUnknown)) return new(ZGo.Unsure, Guarded: true);
        var guarded = order.Count == 0 || order.Any(w => w.HandsOff); // an empty list says nothing
        var at = IndexOf(order, x);
        if (order.Count == 0 || order[^1].Hwnd != view || order[^1].HandsOff)
            return new(ZGo.Keep, Guarded: guarded, Covers: guarded && (at < 0 || HandsOffBetween(order, at, order.Count)));
        if (!guarded && when == ZWhen.Behind) return new(ZGo.Keep);
        // Only while the view is in front may an overlay go above an always-on-top app it holds.
        var h = 0;
        while (h < order.Count - 1 && (order[h].HandsOff || !held(order[h].Hwnd)
            || when != ZWhen.OnTop && topmost(order[h].Hwnd))) h++;
        var highest = order[h].Hwnd;
        var covers = at >= 0 && HandsOffBetween(order, at, h);
        if (when == ZWhen.Behind && !covers) return new(ZGo.Keep, Guarded: guarded);
        var top = topmost(highest);
        if (h == 0) return new(ZGo.Top, default, top, guarded);
        if (!order[h - 1].HandsOff) return Under(order[h - 1].Hwnd, top, topmost) with { Guarded = guarded, Covers = covers };
        // Right below a Hands off window, so there's no window to go below. A blocker can go down below the overlay
        // instead. An app or the view isn't moved: the overlay goes below the view (its owner, so Windows may keep
        // it just above), and for an app it stays if it's low enough, else goes below the app. It never joins the
        // topmost band here, which would take it past the game.
        var mustLeave = !top && x != IntPtr.Zero && topmost(x);
        if (top && (x == IntPtr.Zero || !topmost(x))) return new(ZGo.Keep, default, true, true, covers);
        if (blocker(highest)) return new(ZGo.Swap, highest, top, true, covers);
        return covers || mustLeave || highest == view ? new(ZGo.Below, highest, top, true, covers) : new(ZGo.Keep, default, top, true);
    }

    /// Just above app, for its edge blockers. order: every window from the top down to the lower of app and view.
    /// Only those above app choose the place, but a Hands off one above either sets Guarded: a blocker's owner is
    /// the app, whose owner is the view. ours: the blockers already made.
    /// Settled (Keep): one is there already, as Anchor, and a new one goes just below it.
    public static ZPlan Blocker(IReadOnlyList<ZWindow> order, IntPtr app, Func<IntPtr, bool> ours,
        Func<IntPtr, bool> visible, Func<IntPtr, bool> topmost)
    {
        var guarded = order.Any(w => w.HandsOff);
        var last = IndexOf(order, app);
        if (last < 0 || order[last].Seen is ZSeen.Listed or ZSeen.Unknown) return new(ZGo.Wait, Guarded: true);
        if (order.Take(last + 1).Any(w => w.Seen == ZSeen.HeldUnknown)) return new(ZGo.Unsure, Guarded: true);
        var top = topmost(app);
        for (var i = last - 1; i >= 0 && i >= last - BlockerLook && !order[i].HandsOff; i--)
        {
            if (ours(order[i].Hwnd)) return new(ZGo.Keep, order[i].Hwnd, top, guarded);
            if (visible(order[i].Hwnd)) break;
        }
        if (last == 0) return new(ZGo.Top, default, top, guarded);
        return order[last - 1].HandsOff ? new(ZGo.Wait, Guarded: true)
            : Under(order[last - 1].Hwnd, top, topmost) with { Guarded = guarded };
    }

    /// Below above (not Hands off), unless it's topmost and the window below it (top) isn't: then the top of the
    /// ordinary band, which is between them. Relies on Windows keeping topmost windows above all others.
    static ZPlan Under(IntPtr above, bool top, Func<IntPtr, bool> topmost) =>
        !top && topmost(above) ? new(ZGo.Top, default, false) : new(ZGo.Below, above, top);

    /// low is right below high in the list: the first half of a Swap worked.
    public static bool RightBelow(IReadOnlyList<IntPtr> topDown, IntPtr high, IntPtr low)
    {
        for (var i = 0; i + 1 < topDown.Count; i++) if (topDown[i] == high) return topDown[i + 1] == low;
        return false;
    }

    static int IndexOf(IReadOnlyList<ZWindow> order, IntPtr x)
    {
        for (var i = 0; x != IntPtr.Zero && i < order.Count; i++) if (order[i].Hwnd == x) return i;
        return -1;
    }

    static bool HandsOffBetween(IReadOnlyList<ZWindow> order, int from, int to)
    {
        for (var i = from + 1; i < to; i++) if (order[i].HandsOff) return true;
        return false;
    }
}
