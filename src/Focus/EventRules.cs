namespace FocusApp;

/// What a window event leads to (EventRules.Decide).
public enum EventGo
{
    /// Nothing.
    Skip,
    /// Destroyed, or said to be: Focus's own lists are cleared by its handle, and no window is asked anything.
    Destroyed,
    /// It may not be asked, but it's in front now: only its handle is passed on.
    Front,
    /// It may not be asked, but a drag of it ended: Focus stops tracking that drag, and nothing is dropped.
    DragOver,
    /// It may be asked: the rest of the event is handled.
    Ask,
}

/// What becomes of a held window's guard record once a destroy event took its tab (EventRules.Record).
public enum RecordGo
{
    /// WindowGuard.Remove.
    Remove,
    /// WindowGuard.RemoveGone: no window has the handle now.
    RemoveGone,
    /// The record stays: Remove would ask the window, which may not be asked.
    Keep,
}

/// Each window event is checked against the Hands off list before it makes Focus use its handle (Decision 18). Pure,
/// so the tests can check that a Hands off window is never passed to a window lookup. Being held never skips the
/// check: a handle in Focus's lists can be another window's by now. seen: what the list says of a window, by its pid
/// and exe name alone, null once it's gone.
public static class EventRules
{
    public const uint Foreground = 0x3, CaptureStart = 0x8, MoveSizeStart = 0xA, MoveSizeEnd = 0xB,
        Create = 0x8000, Destroy = 0x8001, Show = 0x8002, Hide = 0x8003, NameChange = 0x800C;

    /// The event is about the window itself, not something in it (a caret, scroll bar, menu or accessible child).
    /// A child window's events pass, but with its own handle, so they never read as its top-level window's.
    public static bool OfWindow(IntPtr hwnd, int idObject, int idChild) =>
        idObject == 0 /* OBJID_WINDOW */ && idChild == 0 /* CHILDID_SELF */ && hwnd != IntPtr.Zero;

    /// For every window event (OfWindow) in the system, so what needs no lookup comes first. closing: the window's
    /// close is pending, the only reason to look at a hide. attached: the handle is in Focus's attached set, the only
    /// reason to look at a name change (zero lookups for every other window). seen also gets how old the name may be:
    /// a new window's pid may have just been reused. child: the handle is a child window's (GetAncestor), which nothing
    /// after a create, show or hide wants. Not asked for mouse capture: a child window takes that (ManualDrag finds its
    /// root). Nor for a destroy, as only that handle is looked up in Focus's lists.
    public static EventGo Decide(uint evt, IntPtr hwnd, bool closing, Func<IntPtr, long, ZSeen?> seen, Func<IntPtr, bool> child, bool attached = true)
    {
        if (evt == Destroy) return EventGo.Destroyed;
        if (evt == Hide && !closing) return EventGo.Skip;
        if (evt == NameChange && !attached) return EventGo.Skip;
        if (!AskRules.MayAsk(seen(hwnd, evt is Create or Show ? ExeNameCache.NewWindowAgeMs : ExeNameCache.MaxAgeMs)))
            return evt == Foreground ? EventGo.Front : evt == MoveSizeEnd ? EventGo.DragOver : EventGo.Skip;
        return evt is Create or Show or Hide && child(hwnd) ? EventGo.Skip : EventGo.Ask;
    }

    /// After a wait (an await, timer or post) that an event started: the handle may be another window's by now, so
    /// it's checked again first. maxAgeMs: as Decide's. live: is there a window with that handle?
    public static bool StillThere(IntPtr hwnd, long maxAgeMs, Func<IntPtr, long, ZSeen?> seen, Func<IntPtr, bool> live) =>
        AskRules.MayAsk(seen(hwnd, maxAgeMs)) && live(hwnd);

    /// frameOff: only then does Remove ask the window (is it still the same one?). A destroy event can come before
    /// its window has gone, and a console window's pid can change while it's open, so another pid doesn't prove that
    /// it has gone. Only having none does (null): a window that may not be asked keeps its record.
    public static RecordGo Record(bool frameOff, Func<ZSeen?> seen) =>
        !frameOff ? RecordGo.Remove
        : seen() is not { } s ? RecordGo.RemoveGone
        : AskRules.MayAsk(s) ? RecordGo.Remove : RecordGo.Keep;
}
