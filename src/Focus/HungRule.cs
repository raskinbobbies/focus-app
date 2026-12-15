namespace FocusApp;

/// A held app that has stopped answering (IsHungAppWindow) never holds Focus's UI thread up (sweep-windows #1): a
/// move, raise, restore or hide of its window is posted to the app's queue instead of waited on, and its region is
/// left as it is (SetWindowRgn waits for the app). A responsive app keeps the waiting calls, so what Focus reads right
/// after a move is the moved window. Posted calls land in the app's queue in order, and every give-back call is
/// posted too (WindowGuard's async placement), so a give-back after a posted hide still shows the window. A waiting
/// call is a sent message, which the app handles before its queue: so once one call was posted, the window's calls
/// stay posted until it has answered for KeepPostingMs (PostedCalls, review-290 S1).
/// IsHungAppWindow only turns true after ~5 s without an answer: a busy app is waited on until then, as before.
static class HungRule
{
    /// SetWindowPos flags: SWP_ASYNCWINDOWPOS added for a posted call.
    public static uint PlaceFlags(uint flags, bool post) => post ? flags | SWP_ASYNCWINDOWPOS : flags;
    public const uint SWP_ASYNCWINDOWPOS = 0x4000; // Native.SWP_ASYNCWINDOWPOS (this file is linked into the tests)

    /// How long a window that answers again keeps getting posted calls: its queue (the posted calls) is handled after
    /// any sent one, and IsHungAppWindow turns false as soon as the app peeks, before it has drained the queue.
    public const long KeepPostingMs = 2000;

    /// A show must be sent although the window reads visible: a posted hide may not have landed yet, and would
    /// otherwise hide it once the app answers (review-290 M1). The show is posted, so it lands after the hide.
    public static bool NeedsShow(bool visible, bool hidePosted) => !visible || hidePosted;

    /// The incoming tab goes straight above a tab whose posted hide hasn't landed (still on screen, review-290 S2), in
    /// the z-order slot right under the window above that one, so it never rises over anything that was over it
    /// (review-290 R1). Only while the view is on top, once per posted hide, not when it is straight above it already,
    /// and never next to a Hands off window or one whose app can't be told (no call takes its handle).
    public static bool RaiseOverPendingHide(bool viewOnTop, bool raisedAlready, bool straightAbove, bool aboveHandsOffOrUnknown) =>
        viewOnTop && !raisedAlready && !straightAbove && !aboveHandsOffOrUnknown;

    /// Wait after a display or scale change before the one layout again: each held app rescales itself on its own
    /// WM_DPICHANGED, often after Focus's layout, and Windows sends several messages for one change.
    public const int DisplayDelayMs = 400;
}

/// Whether a window's calls are posted (HungRule): from the first time it reads hung until it has answered for
/// HungRule.KeepPostingMs (counted from the first read that it answers). In memory only, UI thread.
sealed class PostedCalls
{
    bool _on;
    long _answeredAt = -1;

    /// Posting now (the calls go to the app's queue).
    public bool On => _on;

    /// Post this call? hung: IsHungAppWindow now.
    public bool Post(bool hung, long now)
    {
        if (hung) { (_on, _answeredAt) = (true, -1); return true; }
        if (!_on) return false;
        if (_answeredAt < 0) _answeredAt = now;
        if (now - _answeredAt < HungRule.KeepPostingMs) return true;
        _on = false;
        return false;
    }
}

/// One action for a burst of pokes: each Poke gives an id, and only the latest id's Fire is true, once (UI thread).
/// A display change sends WM_DISPLAYCHANGE and a WM_DPICHANGED per window within a few hundred ms.
sealed class Debounce
{
    int _last, _fired;

    public int Poke() => ++_last;

    public bool Fire(int id)
    {
        if (id != _last || id == _fired) return false;
        _fired = id;
        return true;
    }
}
