using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FocusApp;

/// Thin, invisible windows over a held app's resize edges (owner 2026-11-27): an app inside Focus can't be
/// resized from its edges, so hovering its left, right or bottom edge (and its top while its title bar is
/// hidden) shows the arrow, and dragging there does nothing. #91 took away the invisible borders outside a
/// cropped window, but some apps (Notepad) still answer HTLEFT, HTRIGHT or HTBOTTOM a few pixels inside
/// their visible area, and with its title bar shown an app's invisible borders reach over Focus's chrome.
///
/// Each blocker is a layered window at alpha 1 (hit, never seen), never activated, and owned by the app
/// window: Windows keeps an owned window above its owner, so it stays just above the app when the app comes
/// to the front, and Focus's overlays go above it (ViewWindow.ZFind counts it as held). The app is owned
/// by the view window already, so this links no new threads' input. Windows neither hides nor moves an owned
/// window with a hidden or moved owner (nor, from another thread, destroys it with its owner: it is only left
/// unowned), so the view hides the blockers whenever their app isn't on show, and a blocker hides itself on a
/// hit test once its app is gone, hidden, minimised or moved by anyone else.
///
/// How far inside each edge the app answers a resize hit is probed with WM_NCHITTEST once per window,
/// monitor DPI and title-bar state, never per move, and capped at MaxInsetAt120 px at 120 DPI. With the
/// title bar shown the blockers also cover the app's invisible borders outside its frame, over Focus's
/// chrome: the app took clicks there before, so Focus loses nothing. (A see-through HTTRANSPARENT part was
/// tried there: the hit went on to the app below, not to Focus.)
sealed class EdgeBlockers : IDisposable
{
    const int MaxInsetAt120 = 12, FallbackInsetAt120 = 6, ProbeBudgetMs = 150;
    // A probe that got no answer is retried ProbeSettleMs later, up to MaxProbes reads in all. One that answered is
    // final at once (PerfRules.ProbeFinal, sweep-perf 1: its re-read cost a stall per tab show for the same values),
    // unless it followed a change of the window's frame, crop or DPI: DWM's frame may have gone off or on just
    // before, so that one is read once more (review-291 S3).
    const int ProbeSettleMs = 250, MaxProbes = 3;
    const int Left = 0, Top = 1, Right = 2, Bottom = 3;

    readonly IntPtr[] _h = new IntPtr[4];
    IntPtr _app;                 // the window the blockers belong to (their owner)
    Native.RECT _appRect;        // its window rectangle when they were placed
    // Per app window: the inset (px) of each edge's resize zone, for a monitor DPI, title-bar and DWM frame
    // state. Final once a read got an answer, or after MaxProbes reads. Kept with the
    // window's process (pid and start time): a handle Windows hands out again is another app's window.
    readonly Dictionary<IntPtr, Probed> _probed = [];

    /// app's reading, if it's still the same window's (ProbedFor drops one a reused handle left behind).
    /// Runs on every layout, so the pid is compared each time and the process opened for its start time
    /// only once per PlacementRules.OwnerCheckMs.
    bool ProbedFor(IntPtr app, out Probed p)
    {
        if (!_probed.TryGetValue(app, out p)) return false;
        var pid = Native.GetPid(app);
        var now = Environment.TickCount64;
        var same = PlacementRules.SameOwnerCheap(p.Pid, pid, p.CheckedAt, now);
        if (same is null)
        {
            same = PlacementRules.SameOwner(p.Pid, p.Start, pid, Native.GetProcessStartTime(pid));
            if (same == true) _probed[app] = p = p with { CheckedAt = now };
        }
        if (same == true) return true;
        _probed.Remove(app);
        p = default;
        return false;
    }
    // Windows the blockers can't be owned by (admin windows, or a CreateWindowEx that failed), with their pid:
    // an HWND whose window went, or that another process's window now reuses, isn't one any more.
    readonly Dictionary<IntPtr, uint> _cantOwn = [];
    bool CantOwn(IntPtr app)
    {
        if (!_cantOwn.TryGetValue(app, out var pid)) return false;
        if (Native.IsWindow(app) && Native.GetPid(app) == pid) return true;
        foreach (var gone in _cantOwn.Where(k => !Native.IsWindow(k.Key) || Native.GetPid(k.Key) != k.Value).Select(k => k.Key).ToList()) _cantOwn.Remove(gone);
        return false;
    }

    // Answered: Inset is a real reading (not the fixed width); a later read that gets no answer keeps it.
    record struct Probed((uint Dpi, bool Cropped, bool FrameOff) Key, Native.RECT Inset, bool Answered, int Reads, bool Final, long At,
        uint Pid, long Start, long CheckedAt);

    // A blocker that finds its app moved asks for a layout at most once per StaleRelayoutMs, and not when the
    // app is back where it last moved itself to: an app that keeps moving itself back (its minimum size is
    // bigger than the content area) would otherwise hide, re-lay out and show again while the cursor rests.
    const int StaleRelayoutMs = 500;
    long _staleAskAt;
    Native.RECT? _staleRect;

    /// Asked for a layout of app again after the given delay (ms): to read a fresh probe again, or because
    /// a blocker found its app moved. The view lays the app out if it's still the one on show there, and
    /// removes the blockers otherwise.
    public Action<IntPtr, int>? AskRelayout { get; set; }

    // The app whose blockers had no safe place (a Hands off window right above it, Decision 18).
    IntPtr _waiting;
    // As last given to Place: the view, and the pid its app was held with.
    IntPtr _view;
    uint _heldPid;

    /// The windows the view window holds, with their saved pids (ViewWindow.HeldPids): asked once for each list.
    public Func<Dictionary<IntPtr, uint>>? HeldPids { get; set; }

    /// A foreground change: lay out an app whose blockers are waiting, if there's a safe place for them now and it's
    /// neither hung nor maximised (restoring it can activate it; it can still be maximised after this check). A
    /// maximised app keeps waiting: for any other layout, which restores it, or for a foreground change once it's
    /// no longer maximised. No timer.
    public void RetryWaiting()
    {
        var app = _waiting;
        if (app != IntPtr.Zero && HandsOff.Look(app, _heldPid) == ZSeen.Fine && Plan(app).Go is not (ZGo.Wait or ZGo.Unsure)
            && !Native.IsHungAppWindow(app) && !Native.IsZoomed(app)) AskRelayout?.Invoke(app, 0);
    }

    ZPlan Plan(IntPtr app) => ZRules.Blocker(HandsOff.TopDown(app, _view, HeldPids?.Invoke() ?? []), app,
        h => Array.IndexOf(_h, h) >= 0, Native.IsWindowVisible, Native.IsTopmost);

    void Wait(IntPtr app)
    {
        DestroyAll(); // a blocker never has the keyboard
        _waiting = app;
    }

    /// app's own blockers stay. With none, it waits too, in case its one delayed layout is used up.
    bool Unsure(IntPtr app)
    {
        if (_app != app) DestroyAll();
        if (Array.TrueForAll(_h, h => h == IntPtr.Zero)) _waiting = app;
        return false;
    }

    /// The blockers on screen now, for the overlays' z-order.
    public IEnumerable<IntPtr> Shown => _h.Where(h => h != IntPtr.Zero && Native.IsWindowVisible(h));

    /// Cover app's resize edges round visible (its part on screen, in screen pixels), just above it. dpi:
    /// the monitor's, for the probe's cap; cropped: its title bar is cut away, so its top edge is covered
    /// too and nothing of it lies outside visible; frameOff: Focus turned DWM's frame off (#91).
    /// heldPid: the pid app was held with. False: its name, or that of a held window above it, can't be read just
    /// now, so its blockers stay as they are.
    /// regionOnly: a region already cuts the app to visible (a frameless window in a pane, PanePlacement.Frameless), so
    /// its side and bottom blockers reach no further out than visible, as a cropped window's: never over Focus's own
    /// resize border, which its window rect now lies over.
    public bool Place(IntPtr app, uint heldPid, IntPtr view, Native.RECT visible, uint dpi, bool cropped, bool frameOff,
        bool regionOnly = false)
    {
        (_heldPid, _view) = (heldPid, view);
        _readNow = false; // set only once this Place reads the rect and places the blockers (FreshRect)
        // Before anything else is asked of it (Decision 18): its handle may belong to another process by now.
        switch (HandsOff.Look(app, heldPid))
        {
            case ZSeen.HeldUnknown:
                return Unsure(app);
            case ZSeen.Listed or ZSeen.Unknown:
                Wait(app);
                return true;
        }
        // Never an admin window (the view skips those too): checked once per window, before its first probe.
        var known = ProbedFor(app, out var p);
        if (!known && !CantOwn(app) && WindowOps.NeedsHelper(app)) _cantOwn[app] = Native.GetPid(app);
        if (!Native.IsWindowVisible(app) || Native.IsIconic(app) || !Native.GetWindowRect(app, out var rect)
            || CantOwn(app)) { Remove(); return true; }
        var key = (dpi, cropped, frameOff);
        var now = Environment.TickCount64;
        if (!known || p.Key != key)
        {
            foreach (var gone in _probed.Keys.Where(k => !Native.IsWindow(k)).ToList()) _probed.Remove(gone);
            var pid = Native.GetPid(app);
            var inset = Probe(app, visible, dpi, cropped, out var first);
            var settling = known; // known with another key: Focus just changed its frame, crop or DPI
            p = new(key, inset, first, 1, PerfRules.ProbeFinal(first, 1, MaxProbes, settling), now, pid, Native.GetProcessStartTime(pid), now);
            if (!p.Final) AskRelayout?.Invoke(app, ProbeSettleMs);
        }
        else if (!p.Final && now - p.At >= ProbeSettleMs)
        {
            var inset = Probe(app, visible, dpi, cropped, out var answered);
            // No answer this time: keep an earlier real reading rather than the fixed width.
            if (answered || !p.Answered) p = p with { Inset = inset, Answered = answered };
            p = p with { Reads = p.Reads + 1, At = now };
            p = p with { Final = PerfRules.ProbeFinal(answered, p.Reads, MaxProbes) };
            if (!p.Final) AskRelayout?.Invoke(app, ProbeSettleMs);
        }
        _probed[app] = p;
        if (app != _app) { DestroyAll(); _app = app; _appRect = default; }
        var z = Plan(app);
        if (z.Go == ZGo.Unsure) return Unsure(app);
        if (z.Go == ZGo.Wait) { Wait(app); return true; }
        _waiting = IntPtr.Zero;
        _appRect = rect;
        _readNow = true;
        var o = cropped || regionOnly ? visible : rect; // the app's own extent: its invisible borders too while it has them
        var i = p.Inset;
        Set(Left, o.Left, visible.Top, visible.Left + i.Left, o.Bottom, z);
        Set(Top, visible.Left, visible.Top, visible.Right, cropped ? visible.Top + i.Top : visible.Top, z);
        Set(Right, visible.Right - i.Right, visible.Top, o.Right, o.Bottom, z);
        Set(Bottom, o.Left, visible.Bottom - i.Bottom, o.Right, o.Bottom, z);
        return true;
    }

    /// Destroyed, not just hidden, whenever their app isn't on show here: an owned window links its thread's
    /// input with its owner's, so none may outlive Focus's hold on the app (given back, dragged out, another
    /// tab shown). Recreating them on the next layout is cheap.
    public void Remove() => DestroyAll();

    /// app's window rect as read when its blockers were last placed (Place's own read, no new call); null when they
    /// belong to no window or another one (a Hands off or unsure window never gets this far).
    public Native.RECT? AppRect(IntPtr app) => app != IntPtr.Zero && app == _app && _appRect.Width > 0 ? _appRect : null;

    /// As AppRect, but only when the last Place read it: never a rect left from an earlier layout by an unsure or
    /// waiting Place (the glitch self-check would call a well placed window off target).
    public Native.RECT? FreshRect(IntPtr app) => _readNow ? AppRect(app) : null;
    bool _readNow;

    /// The app is being hidden (another tab shown, its view put away).
    public void RemoveFor(IntPtr app) { if (app == _app || app == _waiting) DestroyAll(); }

    public void Dispose()
    {
        DestroyAll();
        _probed.Clear();
    }

    void DestroyAll()
    {
        for (var s = 0; s < _h.Length; s++)
        {
            if (_h[s] == IntPtr.Zero) continue;
            Live.Remove(_h[s]);
            DestroyWindow(_h[s]);
            _h[s] = IntPtr.Zero;
        }
        _app = _waiting = IntPtr.Zero;
        _staleAskAt = 0;
        _staleRect = null;
        _appRect = default; // AppRect answers nothing for a window whose blockers went (a Hands off one included)
    }

    void Set(int side, int l, int t, int r, int b, ZPlan z)
    {
        var h = _h[side];
        if (_app == IntPtr.Zero) return; // this app can't own one (Create failed for an earlier side)
        if (r <= l || b <= t)
        {
            if (h != IntPtr.Zero && Native.IsWindowVisible(h)) Native.ShowWindow(h, Native.SW_HIDE);
            return;
        }
        if (h == IntPtr.Zero || !Native.IsWindow(h)) h = _h[side] = Create(_app);
        if (h == IntPtr.Zero) { _cantOwn[_app] = Native.GetPid(_app); DestroyAll(); return; }
        Live[h] = this;
        // Guarded: neither the app nor its view may move with it, past a Hands off window.
        var alone = z.Guarded ? Native.SWP_NOOWNERZORDER : 0;
        var flags = Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW | alone;
        if (z.Go == ZGo.Keep && (h == z.Anchor || Native.IsWindowVisible(h))) flags |= Native.SWP_NOZORDER;
        else if (Native.IsTopmost(h) != z.Topmost)
            Native.SetWindowPos(h, z.Topmost ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | alone);
        var after = z.Go != ZGo.Top ? z.Anchor : z.Topmost ? Native.HWND_TOPMOST : IntPtr.Zero;
        // It may have changed bands just above, so it can't stay if this failed.
        if (!Native.SetWindowPos(h, after, l, t, r - l, b - t, flags) && z.Guarded) Wait(_app);
    }

    // ───────────── The probe ─────────────

    /// The width in from each edge of visible where app answers a resize hit, read at two points along
    /// the edge. The top is read only while cropped (shown, the app keeps its own caption). An app that
    /// doesn't answer in time (hung, or elevated: UIPI drops the message) gets a fixed width for now
    /// (answered false), and Place reads it again later.
    static Native.RECT Probe(IntPtr app, Native.RECT v, uint dpi, bool cropped, out bool answered)
    {
        int Px(int at120) => Math.Max(1, (int)Math.Round(at120 * (dpi == 0 ? 96 : dpi) / 120.0));
        int cap = Px(MaxInsetAt120), fallback = Px(FallbackInsetAt120);
        var clock = Stopwatch.StartNew();
        var failed = false;
        int Edge(Func<int, double, Native.POINT> at)
        {
            var width = 0;
            foreach (var f in new[] { 1 / 3.0, 2 / 3.0 })
                for (var (k, seen) = (0, false); k < cap && !failed; k++)
                {
                    if (clock.ElapsedMilliseconds > ProbeBudgetMs || HitAt(app, at(k, f)) is not { } hit) { failed = true; break; }
                    if (IsResize(hit)) { width = Math.Max(width, k + 1); seen = true; }
                    else if (seen) break; // the zone has ended: the client starts here
                }
            return failed ? fallback : width;
        }
        int W = v.Right - v.Left, H = v.Bottom - v.Top;
        var inset = new Native.RECT
        {
            Left = Edge((k, f) => new() { X = v.Left + k, Y = v.Top + (int)(H * f) }),
            Top = cropped ? Edge((k, f) => new() { X = v.Left + (int)(W * f), Y = v.Top + k }) : 0,
            Right = Edge((k, f) => new() { X = v.Right - 1 - k, Y = v.Top + (int)(H * f) }),
            Bottom = Edge((k, f) => new() { X = v.Left + (int)(W * f), Y = v.Bottom - 1 - k }),
        };
        if (failed) inset = new() { Left = fallback, Top = cropped ? fallback : 0, Right = fallback, Bottom = fallback };
        answered = !failed;
        Store.Log($"edge blockers [{Native.GetProcessName(app)}]: {inset.Left}/{inset.Top}/{inset.Right}/{inset.Bottom} px at {dpi} dpi"
            + (failed ? " (no answer: fixed width)" : "") + $", {clock.ElapsedMilliseconds} ms");
        return inset;
    }

    static bool IsResize(int ht) => ht is >= HTLEFT and <= HTBOTTOMRIGHT or HTGROWBOX;

    /// What app answers for screen point p as the mouse would get it: from the deepest child there, up
    /// through any that answer HTTRANSPARENT. Null when it doesn't answer.
    static int? HitAt(IntPtr app, Native.POINT p)
    {
        if (HandsOff.Window(app)) return null; // not asked (Decision 18)
        var target = app;
        for (var depth = 0; depth < 8; depth++)
        {
            var c = p;
            if (!ScreenToClient(target, ref c)) break;
            var child = ChildWindowFromPointEx(target, c, CWP_SKIPINVISIBLE | CWP_SKIPDISABLED | CWP_SKIPTRANSPARENT);
            if (child == IntPtr.Zero || child == target) break;
            target = child;
        }
        for (var depth = 0; depth < 8 && target != IntPtr.Zero; depth++)
        {
            // A DPI-unaware app takes its own (logical) coordinates; Focus works in physical pixels.
            var q = p;
            PhysicalToLogicalPointForPerMonitorDPI(target, ref q);
            var lp = new IntPtr((q.Y << 16) | (q.X & 0xFFFF));
            if (Native.SendMessageTimeout(target, Native.WM_NCHITTEST, IntPtr.Zero, lp, Native.SMTO_ABORTIFHUNG, 50, out var r) == IntPtr.Zero)
                return null;
            var ht = (int)r.ToInt64();
            if (ht != HTTRANSPARENT || target == app) return ht;
            target = GetParent(target);
        }
        return null;
    }

    // ───────────── The windows ─────────────

    static readonly Dictionary<IntPtr, EdgeBlockers> Live = [];
    static readonly WndProcFn Proc = BlockerProc; // kept alive: Windows calls it for as long as Focus runs
    static bool _registered;

    static IntPtr Create(IntPtr owner)
    {
        var inst = GetModuleHandle(null);
        if (!_registered)
        {
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc),
                hInstance = inst, hCursor = LoadCursor(IntPtr.Zero, IDC_ARROW), lpszClassName = ClassName,
            };
            _registered = RegisterClassEx(ref wc) != 0;
        }
        var h = CreateWindowEx(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED, ClassName, "", WS_POPUP,
            0, 0, 0, 0, owner, IntPtr.Zero, inst, IntPtr.Zero);
        if (h == IntPtr.Zero)
        {
            Store.Log($"edge blockers [{Native.GetProcessName(owner)}]: can't own one (error {Marshal.GetLastWin32Error()})");
            return h;
        }
        SetLayeredWindowAttributes(h, 0, 1, LWA_ALPHA); // alpha 0 would let clicks through
        return h;
    }

    static IntPtr BlockerProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            switch (msg)
            {
                case WM_MOUSEACTIVATE:
                    return new IntPtr(MA_NOACTIVATE);
                case Native.WM_NCHITTEST:
                    return new IntPtr(Live.TryGetValue(h, out var set) ? set.HitTest() : HTTRANSPARENT);
                case WM_NCDESTROY: // also when Windows destroys it with its app
                    if (Live.Remove(h, out var mine) && Array.IndexOf(mine._h, h) is var s and >= 0) mine._h[s] = IntPtr.Zero;
                    break;
            }
        }
        catch (Exception ex) { Store.Log($"edge blocker 0x{msg:X} failed: {ex.Message}"); }
        return DefWindowProc(h, msg, w, l);
    }

    /// Takes the hit: an arrow, and a press that does nothing. Once its app has gone, hidden, minimised or
    /// moved since it was placed, lets it through, hides (destroying a window inside its own hit test isn't
    /// safe) and asks for a layout: the view then places them again, or removes them.
    int HitTest()
    {
        if (!Native.IsWindow(_app) || !Native.IsWindowVisible(_app) || Native.IsIconic(_app)
            || !Native.GetWindowRect(_app, out var r) || !Same(r, _appRect))
        {
            foreach (var b in _h)
                if (b != IntPtr.Zero && Native.IsWindowVisible(b)) Native.ShowWindow(b, Native.SW_HIDE);
            Native.RECT? now = Native.GetWindowRect(_app, out var at) ? at : null;
            var tick = Environment.TickCount64;
            if (tick - _staleAskAt >= StaleRelayoutMs && (now is not { } n || _staleRect is not { } last || !Same(n, last)))
            {
                _staleAskAt = tick;
                _staleRect = now;
                AskRelayout?.Invoke(_app, 0);
            }
            return HTTRANSPARENT;
        }
        return HTCLIENT;
    }

    static bool Same(Native.RECT a, Native.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    const string ClassName = "FocusEdgeBlocker";
    const int HTTRANSPARENT = -1, HTCLIENT = 1, HTGROWBOX = 4, HTLEFT = 10, HTBOTTOMRIGHT = 17;
    const uint WM_MOUSEACTIVATE = 0x21, WM_NCDESTROY = 0x82, MA_NOACTIVATE = 3;
    const uint WS_POPUP = 0x80000000, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000;
    const uint LWA_ALPHA = 2, CWP_SKIPINVISIBLE = 1, CWP_SKIPDISABLED = 2, CWP_SKIPTRANSPARENT = 4;
    static readonly IntPtr IDC_ARROW = new(32512);

    delegate IntPtr WndProcFn(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr inst, IntPtr name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref Native.POINT p);
    [DllImport("user32.dll")] static extern IntPtr ChildWindowFromPointEx(IntPtr h, Native.POINT p, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] static extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr h, ref Native.POINT p);
}
