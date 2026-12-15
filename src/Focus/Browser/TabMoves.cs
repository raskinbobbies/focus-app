using System.Security.Cryptography;

namespace FocusApp.Browser;

/// A browser process: its start time tells it from a later one with the same pid.
public readonly record struct BrowserProcess(uint Pid, long Start);

/// A window that could be the moved tab's. Refusal: why Focus can't take it now (held, cloaked, JoinRefusal), or null.
public readonly record struct MoveWindow(IntPtr Hwnd, string? Refusal);

/// Decision 21: the one browser tab being moved into a view. Pure, so the rules are unit-tested; every call is
/// on the UI thread. ViewManager.TabMoves gathers the windows and acts.
///
/// Begin notes the browser's windows. Until the move is over (Finish), nothing takes a window its process makes by
/// itself (Keeps). Complete starts the search: one new window, the only one seen and unchanged for SettleMs, is
/// taken. With none or several, nothing is. That is a best guess, not proof that it is the tab's.
public sealed class TabMoves
{
    /// How long the extension has to move the tab, and Focus then has to find its window.
    public const long ClaimMs = 10_000, MatchMs = 3_000;
    public const long SettleMs = 300;
    /// After a failed move its window may still be on its way (a slow browser, or a create event still queued),
    /// so the move isn't over for this long, and no other starts.
    public const long TailMs = 2_000;

    sealed class Claim(string id, long caller, BrowserProcess browser, Guid? view, HashSet<IntPtr> before, long until)
    {
        public string Id { get; } = id;
        public long Caller { get; } = caller;
        public BrowserProcess Browser { get; } = browser;
        public Guid? View { get; } = view;
        // Neither set shrinks: a handle used again during the move still reads as the window it was.
        public HashSet<IntPtr> Before { get; } = before;
        public HashSet<IntPtr> Seen { get; } = new();
        public long Until { get; set; } = until;
        public bool Searching { get; set; }
        public bool Ended { get; set; }
        public bool Taken { get; set; }
        public IntPtr Ready { get; set; }
        public long ReadySince { get; set; }
    }

    Claim? _claim;
    // Windows that may be a failed move's, with their process, until they are destroyed.
    readonly Dictionary<IntPtr, uint> _left = new();

    /// Whether the process is a Brave Focus can take windows from. It needs no window: all may be in views.
    public static bool IsBrave(string? exe, long start, bool ignored, bool? outranksFocus) =>
        string.Equals(exe, "brave.exe", StringComparison.OrdinalIgnoreCase) && start != 0 && !ignored && outranksFocus == false;

    /// Whether a window of the browser could hold tabs, hidden and untitled ones included. Not its menus and
    /// bubbles (owned) or overlays (tool, no-activate or always on top, such as picture-in-picture). A held one
    /// always counts: its view's window owns it.
    public static bool CouldBeTab(string cls, bool held, bool owned, bool overlay) =>
        cls == "Chrome_WidgetWin_1" && (held || (!owned && !overlay));

    /// A move isn't over yet (Finish).
    public bool Watching => _claim != null;

    /// The browser whose windows Finish needs; null after a move that worked.
    public BrowserProcess? ToList => _claim is { Taken: false } c ? c.Browser : null;

    /// Time to call Finish: the move worked, or it failed or expired TailMs ago.
    public bool Due(long now) => _claim is { } c && now >= (c.Ended ? c.Until : c.Until + TailMs);

    /// caller: the connection; only it can go on with the move. before: the browser's top-level windows now.
    /// Null until the last move is over.
    public string? Begin(long caller, BrowserProcess browser, Guid? view, IEnumerable<IntPtr> before, long now)
    {
        if (_claim != null) return null;
        _claim = new Claim(RandomNumberGenerator.GetHexString(32, lowercase: true), caller, browser, view, [.. before], now + ClaimMs);
        return _claim.Id;
    }

    /// Starts the search, once: its browser and view. Null for an id that isn't this caller's open move (unknown,
    /// another connection's, expired, ended or already completed).
    public (BrowserProcess Browser, Guid? View)? Complete(long caller, string id, long now)
    {
        if (Mine(caller, id, now) is not { Searching: false } c) return null;
        c.Searching = true;
        c.Until = now + MatchMs;
        return (c.Browser, c.View);
    }

    /// Cancels the move, during its search too. False when Complete would return null (except "already completed").
    public bool Cancel(long caller, string id, long now)
    {
        if (Mine(caller, id, now) == null) return false;
        End(id, taken: false, now);
        return true;
    }

    /// The connection closed: its move ends, during its search too.
    public void Disconnected(long caller, long now)
    {
        if (_claim is { } c && c.Caller == caller && now < c.Until) End(c.Id, taken: false, now);
    }

    Claim? Mine(long caller, string id, long now) =>
        _claim is { Ended: false } c && c.Caller == caller && c.Id == id && now < c.Until ? c : null;

    /// One look of the search. windows: every window of the browser that could hold tabs (CouldBeTab). Returns the
    /// window to take, or why the search failed; neither: look again soon. After the first two the caller ends the move.
    public (IntPtr Window, MoveError Error) Look(string id, IEnumerable<MoveWindow> windows, long now)
    {
        if (_claim is not { Ended: false, Searching: true } c || c.Id != id) return (IntPtr.Zero, MoveError.Cancelled);
        var made = windows.Where(w => !c.Before.Contains(w.Hwnd)).ToList();
        c.Seen.UnionWith(made.Select(w => w.Hwnd));
        if (c.Seen.Count > 1) return (IntPtr.Zero, MoveError.Ambiguous); // one gone since may have been the tab's
        var ready = made.Count == 1 && made[0].Refusal == null ? made[0].Hwnd : IntPtr.Zero;
        if (ready != c.Ready) (c.Ready, c.ReadySince) = (ready, now);
        if (now >= c.Until) return (IntPtr.Zero, made.Count == 0 ? MoveError.NotFound : MoveError.WindowRefused);
        return (now - c.ReadySince >= SettleMs ? ready : IntPtr.Zero, MoveError.None);
    }

    /// The move worked or failed. Its id never works again.
    public void End(string id, bool taken, long now)
    {
        if (_claim is not { Ended: false } c || c.Id != id) return;
        (c.Ended, c.Taken, c.Until) = (true, taken, taken ? now : now + TailMs);
    }

    /// The move is over (call it once Due): another can start. windows: those of the browser (ToList) that could
    /// hold tabs now, or null if it can't be told or listed. Returns whether restore may scan: not if null after a
    /// failed move, as its tab's window could be any. After a failed move, the windows that may be its tab's still
    /// never join by themselves: those the search saw (the tab's was there when it started), or every new one if
    /// it saw none.
    public bool Finish(IEnumerable<IntPtr>? windows)
    {
        if (_claim is not { } c) return false;
        _claim = null;
        if (c.Taken) return true;
        foreach (var h in windows ?? c.Seen)
            if (c.Seen.Count > 0 ? c.Seen.Contains(h) : !c.Before.Contains(h)) _left[h] = c.Browser.Pid;
        return windows != null;
    }

    /// May it be a moved tab's window, so nothing takes it by itself? During a move: any its browser made since
    /// Begin. After it: a failed move's (Finish), unless byHand (the user clicked a greyed tab or its Start).
    public bool Keeps(IntPtr hwnd, Func<IntPtr, uint> pid, bool byHand = false)
    {
        var moving = _claim is { } c && !c.Before.Contains(hwnd) ? c.Browser.Pid : (uint?)null;
        var left = !byHand && _left.TryGetValue(hwnd, out var p) ? p : (uint?)null;
        if (moving == null && left == null) return false; // every window in the system asks: no more calls than needed
        var now = pid(hwnd);
        return now == moving || now == left;
    }

    /// hwnd was destroyed. During a move, a kept one may still be open (any program can send the event), so it only
    /// goes once its window has. With another pid now, or none (0: no window has the handle), it has: a Brave
    /// window's pid doesn't change, and Keeps wouldn't keep it. With its own pid, live says (is there a window with
    /// that handle?). Another app can have that pid by now too, so seen (what the Hands off list says of the pid)
    /// comes first: a window that may not be asked isn't (Decision 18), and its handle stays.
    public void Gone(IntPtr hwnd, Func<IntPtr, uint> pid, Func<uint, ZSeen?> seen, Func<IntPtr, bool> live)
    {
        if (!_left.TryGetValue(hwnd, out var saved)) return;
        if (_claim != null)
        {
            var now = pid(hwnd);
            if (now != 0 && now == saved && (!AskRules.MayAsk(seen(now)) || live(hwnd))) return;
        }
        _left.Remove(hwnd);
    }

    /// Windows may have been destroyed unseen (the hooks were off).
    public void Reset() => _left.Clear();
}
