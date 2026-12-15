using System;
using System.Runtime.InteropServices;
using static FocusHelper.Native;

namespace FocusHelper;

/// The helper's own drop strip (step 1c): a High-integrity, topmost, no-activate window drawn with GDI at
/// the screen edge Focus asks for, shown only while the user moves an admin window the helper may adopt.
/// No Focus window has any say: Medium programs can't move, hide, resize or repaint a High window (UIPI).
/// It never takes focus or input (disabled, layered, click-through); the dragged window holds the mouse.
///
/// The drag is followed every 30 ms, never by waiting on the pump thread: from the timer, and from the
/// hook whenever a tick is due (WM_TIMER comes last in the queue, so a flood of events would starve it):
/// - It is a move (not a resize) once a tick sees the window's position change while its size doesn't;
///   only then does the strip show. A size change after that cancels the drag.
/// - While the move loop runs, the window follows the cursor at the grab offset: cursor minus the
///   window's top-left. A tick makes the target under the cursor hot only if the window kept its size and
///   the offset is within S(6) px (each axis) of the last tick's AND within S(64) px of the anchor: the
///   offset on the last tick the window itself moved (re-taken on every such tick). The START's offset
///   isn't used: the START reaches the helper late (out-of-context hook), so an app that redraws slowly
///   while moved (ExitLag, Qt Quick) can lag the cursor then, and a window that stops at the screen edge
///   keeps a new offset once the cursor rests. A maximized window that restores as it is dragged is the same.
///   The anchor bounds a cursor that creeps under S(6) px a tick while the window stays put: it can keep a
///   target hot at most S(64) px (each axis) from where the window left it, never further.
/// - The drop is read once, at the first END or tick that finds the loop over with an END in the last
///   100 ms. It counts only if the window kept its size and the last tick's offset (so a cursor moved by
///   another program after the user let go doesn't match), and the target under the cursor is the one
///   that was hot on the last tick of the loop.
/// - An END while the loop still runs is forged: it neither counts nor ends the drag.
/// - Esc, the window going, a changed setup from Focus and TimeoutMs cancel it.
static unsafe class Strip
{
    const string Class = "FocusHelperStrip";
    const string Header = "Drop into focus view";
#if HELPER_TEST
    const int TimeoutMs = 3000; // smoke-test build only
#else
    const int TimeoutMs = 60_000;
#endif
    const uint TimerId = 1, TickMs = 30, WM_APP_CANCEL = 0x8001;
    const int EndFreshMs = 100, NoEndMs = 300;

    static readonly object Lock = new();
    static StripSetup? _setup; // the latest from Focus (pipe thread), under Lock

    static IntPtr _hwnd, _font, _headFont;
    static IntPtr _drag; // the window being dragged (strip shown or not yet); zero when none
    static uint _thread;
    static RECT _last; // the window's rect on the last loop tick
    static POINT _grab, _startGrab; // cursor minus the window's top-left: on the last loop tick; at the START
    static POINT _anchor; // the offset on the last loop tick the window itself moved (at first, the START's)
    static bool _move, _held; // seen moving without resizing; grab offset held on the last loop tick
    static int _lastHot = -1;
    static int _loggedOn = -1, _logBudget; // debug.log: the target the cursor was last logged on; lines left
    static bool _loggedHot;
    static long _startedAt, _endAt, _loopOverAt;
    static StripSetup? _shown;
    static RECT[] _rects = []; // targets, client pixels
    static RECT _headRect;
    static POINT _origin; // the window's top-left, screen pixels
    static int _w, _h, _hot = -1, _dpi = 96, _ticks;
    static long _tickAt;

    /// From the pipe thread: what the next drag's strip shows (null: no strip, so no drops count). A drag
    /// under way is cancelled: its targets may no longer be what Focus means. The same setup again changes
    /// nothing, so repeated setups don't cancel the drag each time.
    public static void Configure(StripSetup? s)
    {
        lock (Lock)
        {
            if (Same(_setup, s)) return;
            _setup = s;
        }
        if (_hwnd != IntPtr.Zero) PostMessageW(_hwnd, WM_APP_CANCEL, IntPtr.Zero, IntPtr.Zero);
    }

    static bool Same(StripSetup? a, StripSetup? b) =>
        a == null || b == null ? a == b
        : a.Edge == b.Edge && a.CursorMonitor == b.CursorMonitor && a.X == b.X && a.Y == b.Y
          && a.Colours.AsSpan().SequenceEqual(b.Colours) && a.Targets.AsSpan().SequenceEqual(b.Targets)
          && a.HandsOff.AsSpan().SequenceEqual(b.HandsOff); // a changed list cancels a drag, too

    public static void Create()
    {
        var inst = GetModuleHandleW(null);
        fixed (char* cls = Class)
        fixed (char* title = "Focus drop strip")
        {
            var wc = new WNDCLASSEXW { cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &WndProc, hInstance = inst, lpszClassName = cls };
            if (RegisterClassExW(&wc) == 0) return;
            _hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_NOACTIVATE | (uint)(WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT),
                cls, title, WS_POPUP | WS_DISABLED, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        }
        if (_hwnd != IntPtr.Zero) SetLayeredWindowAttributes(_hwnd, 0, 255, LWA_ALPHA); // opaque; layered only to pass clicks through
    }

#if HELPER_TEST
    static long _testCursor = long.MinValue; // smoke-test build only: a cursor point set over the pipe
    public static Status SetTestCursor(bool on, int x, int y)
    {
        System.Threading.Interlocked.Exchange(ref _testCursor, on ? ((long)x << 32) | (uint)y : long.MinValue);
        return Status.Ok;
    }
#endif

    static bool Cursor(out POINT c)
    {
#if HELPER_TEST
        var t = System.Threading.Interlocked.Read(ref _testCursor);
        if (t != long.MinValue) { c = new POINT { X = (int)(t >> 32), Y = (int)t }; return true; }
#endif
        return GetCursorPos(out c);
    }

    /// A real START of an admin window the helper may adopt (in its move loop): follow it. Another START
    /// for the window already followed, while its loop still runs, is the same drag (or forged): ignored,
    /// so a flood of them can't restart the drag and break the drop.
    public static void Track(IntPtr drag, uint thread)
    {
        if (drag == _drag && thread == _thread && _loopOverAt == 0) return;
        StripSetup? s;
        lock (Lock) s = _setup;
        if (s == null || _hwnd == IntPtr.Zero || !GetWindowRect(drag, out var r) || !Cursor(out var c)) return;
        if (_drag != IntPtr.Zero) Cancel("another drag started");
        (_drag, _thread, _shown, _last, _move, _held, _lastHot) = (drag, thread, s, r, false, false, -1);
        _grab = _startGrab = _anchor = new POINT { X = c.X - r.Left, Y = c.Y - r.Top };
        (_startedAt, _endAt, _loopOverAt, _ticks) = (Environment.TickCount64, 0, 0, 0);
        (_loggedOn, _loggedHot, _logBudget) = (-1, false, 40);
        SetTimer(_hwnd, TimerId, TickMs, IntPtr.Zero);
    }

    static void Show(POINT c)
    {
        var s = _shown!;
        var mon = MonitorFromPoint(s.CursorMonitor ? c : new POINT { X = s.X, Y = s.Y }, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = sizeof(MONITORINFO) };
        if (!GetMonitorInfoW(mon, ref mi)) { Cancel("couldn't read the monitor"); return; }
        _dpi = GetDpiForMonitor(mon, 0, out var dx, out _) == 0 && dx > 0 ? (int)dx : 96; // MDT_EFFECTIVE_DPI
        var (x, y) = Lay(s, mi.rcWork);
        SetWindowRgn(_hwnd, CreateRoundRectRgn(0, 0, _w + 1, _h + 1, S(24), S(24)), 0); // the window owns the region
        _origin = new POINT { X = x, Y = y };
        _hot = -1;
        SetWindowPos(_hwnd, HWND_TOPMOST, x, y, _w, _h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        InvalidateRect(_hwnd, null, 0);
        Ops.NoteStripShown(_drag);
        Log($"strip shown for {_drag:x}: {s.Targets.Length} targets, {_w}x{_h} at {x},{y}, dpi {_dpi}; grab offset {_startGrab.X},{_startGrab.Y} at the start, {_grab.X},{_grab.Y} now");
    }

    /// One line in Focus's debug.log, at most 40 per drag (a cursor going back and forth over targets).
    static void Log(string text)
    {
        if (_logBudget <= 0) return;
        if (--_logBudget == 0) text += " (no more lines for this drag)";
        Program.Log(text);
    }

    static string Name(int target) => _shown is { } s && target >= 0 && target < s.Targets.Length ? $"target {target} '{s.Targets[target].Label}'" : $"target {target}";

    /// MOVESIZEEND for drag. With the loop over, the drop is read now. During the loop it is only noted
    /// (forged, or a real one just ahead of the loop flag): the first tick that finds the loop over decides.
    public static void NoteEnd(IntPtr drag)
    {
        if (_drag == IntPtr.Zero || _drag != drag) return;
        _endAt = Environment.TickCount64;
        if (!Ops.InMoveSize(_drag, _thread)) Decide();
    }

    static void Decide()
    {
        var (drag, hot, shown) = (_drag, _lastHot, IsWindowVisible(_hwnd));
        var why = DropRefusal(out var at);
        Cancel(null);
        // Dropped first: Program.Log writes to the pipe synchronously, and a write that times out pauses
        // every send for 5 s, so a log line sent ahead of the event could cost Focus the drop.
        if (why == null) { Ops.NoteDropped(drag, hot); Log($"drop on {Name(hot)} at {at.X},{at.Y}"); }
        else if (shown) Log($"drag ended, no drop: {why}");
    }

    /// Why the drag's end isn't a drop on the target hot on the loop's last tick; null: it is.
    static string? DropRefusal(out POINT c)
    {
        c = default;
        if (!IsWindowVisible(_hwnd)) return "the strip wasn't shown";
        if (!_held || _lastHot < 0) return "no target was hot on the drag's last tick";
        if (Environment.TickCount64 - _endAt > EndFreshMs) return "the move-end came too early";
        if (!Cursor(out c) || !GetWindowRect(_drag, out var r)) return "couldn't read the cursor or the window";
        if (r.Width != _last.Width || r.Height != _last.Height) return "the window changed size as it was let go";
        var off = new POINT { X = c.X - r.Left, Y = c.Y - r.Top };
        if (!Near(off, _grab)) return $"the window's offset from the cursor moved {off.X - _grab.X},{off.Y - _grab.Y} px after the last tick";
        if (!Steady(off)) return $"the window's offset from the cursor crept {off.X - _anchor.X},{off.Y - _anchor.Y} px from where the window last moved";
        var at = HitTest(c);
        return at == _lastHot ? null : $"the cursor is on {(at < 0 ? "no target" : Name(at))} at {c.X},{c.Y}, not {Name(_lastHot)}";
    }

    static bool Near(POINT a, POINT b) => Math.Abs(a.X - b.X) <= S(6) && Math.Abs(a.Y - b.Y) <= S(6);

    /// The offset is within S(64) px (each axis) of the anchor. Why an anchor and not N steady ticks in a
    /// row: a cursor creeping under S(6) px a tick is steady on every tick, so a run of steady ticks never
    /// breaks it, while the anchor bounds the creep. The anchor moves only on ticks where the window itself
    /// moved, so ExitLag (a Qt Quick window that lags the cursor while moving, then catches up once the
    /// cursor rests on a row) still turns hot: its catch-up tick moves the window and re-anchors, and the
    /// next tick, window and cursor at rest, passes both checks. A window stopped at the screen edge while
    /// the cursor goes on stays hot only while the cursor is within S(64) px of where the window stopped.
    static bool Steady(POINT off) => Math.Abs(off.X - _anchor.X) <= S(64) && Math.Abs(off.Y - _anchor.Y) <= S(64);

    /// Ends the drag; why (when the strip was shown) goes to debug.log.
    static void Cancel(string? why)
    {
        if (why != null && IsWindowVisible(_hwnd)) Log($"drag cancelled: {why}");
        KillTimer(_hwnd, TimerId);
        ShowWindow(_hwnd, SW_HIDE);
        _drag = IntPtr.Zero;
        _rects = [];
        _hot = _lastHot = -1;
    }

    /// The target at screen point c, by the helper's own layout; -1 for none (the header is none).
    static int HitTest(POINT c)
    {
        int x = c.X - _origin.X, y = c.Y - _origin.Y;
        for (var i = 0; i < _rects.Length; i++)
        {
            var r = _rects[i];
            if (x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom) return i;
        }
        return -1;
    }

    static int S(int v) => v * _dpi / 96;

    /// Sizes and target rects (client pixels) at _dpi; returns the window's screen position. Like Focus's
    /// strip: a column at the left or right, a row at the top or bottom (a column if the row won't fit),
    /// 24 px in from the edge so the cursor reaches a target before Windows' edge snapping.
    static (int X, int Y) Lay(StripSetup s, RECT work)
    {
        if (_font != IntPtr.Zero) DeleteObject(_font);
        if (_headFont != IntPtr.Zero) DeleteObject(_headFont);
        _font = Font(13, 400);
        _headFont = Font(11, 600);
        var n = s.Targets.Length;
        int pad = S(8), gap = S(6), th = S(42), lead = S(14) + S(20);
        var dc = GetDC(_hwnd);
        var old = SelectObject(dc, _font);
        var tw = S(170);
        foreach (var t in s.Targets) tw = Math.Max(tw, lead + Math.Min(TextWidth(dc, t.Label), S(220)) + S(14));
        SelectObject(dc, _headFont);
        var hw = Math.Min(TextWidth(dc, Header), S(200));
        SelectObject(dc, old);
        ReleaseDC(_hwnd, dc);

        var across = s.Edge >= 2;
        if (across && pad * 2 + hw + S(14) + n * tw + (n - 1) * gap > work.Width - S(48)) across = false;
        _rects = new RECT[n];
        if (across)
        {
            (_w, _h) = (pad * 2 + hw + S(14) + n * tw + (n - 1) * gap, pad * 2 + th);
            _headRect = new RECT { Left = pad + S(4), Top = pad, Right = pad + S(4) + hw, Bottom = pad + th };
            for (var i = 0; i < n; i++)
            {
                var l = pad + hw + S(14) + i * (tw + gap);
                _rects[i] = new RECT { Left = l, Top = pad, Right = l + tw, Bottom = pad + th };
            }
        }
        else
        {
            var headH = S(18);
            (_w, _h) = (pad * 2 + Math.Max(tw, hw), pad * 2 + headH + gap + n * th + (n - 1) * gap);
            _headRect = new RECT { Left = pad + S(4), Top = pad, Right = _w - pad, Bottom = pad + headH };
            for (var i = 0; i < n; i++)
            {
                var t = pad + headH + gap + i * (th + gap);
                _rects[i] = new RECT { Left = pad, Top = t, Right = _w - pad, Bottom = t + th };
            }
        }
        int midX = work.Left + (work.Width - _w) / 2, midY = work.Top + (work.Height - _h) / 2, inset = S(24);
        var (x, y) = s.Edge switch
        {
            1 => (work.Left + inset, midY),
            2 => (midX, work.Top + inset),
            3 => (midX, work.Bottom - _h - inset),
            _ => (work.Right - _w - inset, midY),
        };
        // Too many targets for the screen: keep the top (header and first targets) on it.
        return (Math.Max(work.Left, x), Math.Max(work.Top, y));
    }

    static IntPtr Font(int px, int weight)
    {
        fixed (char* face = "Segoe UI")
            return CreateFontW(-S(px), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, face); // DEFAULT_CHARSET, CLEARTYPE_QUALITY
    }

    static int TextWidth(IntPtr dc, string s)
    {
        fixed (char* p = s) return GetTextExtentPoint32W(dc, p, s.Length, out var size) ? size.cx : 0;
    }

    [UnmanagedCallersOnly]
    static IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            switch (msg)
            {
                case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
                case WM_NCHITTEST: return HTTRANSPARENT;
                case WM_ERASEBKGND: return 1;
                case WM_DPICHANGED: return IntPtr.Zero; // sized in physical pixels for its monitor already
                case WM_PAINT: Paint(h); return IntPtr.Zero;
                case WM_TIMER when w == (IntPtr)TimerId: Tick(); return IntPtr.Zero;
                case WM_APP_CANCEL: if (_drag != IntPtr.Zero) Cancel("Focus changed the strip's targets"); return IntPtr.Zero;
            }
        }
        catch { /* never let an exception cross into user32 */ }
        return DefWindowProcW(h, msg, w, l);
    }

    /// From the hook, on every event: a tick, if one is due.
    public static void Poll()
    {
        if (_drag != IntPtr.Zero && Environment.TickCount64 - _tickAt >= TickMs) Tick();
    }

    static void Tick()
    {
        if (_drag == IntPtr.Zero) { KillTimer(_hwnd, TimerId); return; }
        var now = _tickAt = Environment.TickCount64;
        var why = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0 ? "Esc" : !IsWindow(_drag) ? "the window went"
            : now - _startedAt > TimeoutMs ? "too long" : null;
        if (why != null || !GetWindowRect(_drag, out var r) || !Cursor(out var c)) { Cancel(why ?? "couldn't read the cursor or the window"); return; }
        if (!Ops.InMoveSize(_drag, _thread))
        {
            if (_endAt != 0 && now - _endAt <= EndFreshMs) { Decide(); return; }
            if (_loopOverAt == 0) _loopOverAt = now;
            else if (now - _loopOverAt > NoEndMs) Cancel("the move ended with no move-end event"); // not a drop
            return;
        }
        _loopOverAt = 0;
        var sameSize = r.Width == _last.Width && r.Height == _last.Height;
        var moved = r.Left != _last.Left || r.Top != _last.Top;
        if (_move && !sameSize) { Cancel("the move turned into a resize"); return; }
        if (!_move && sameSize && moved) _move = true; // a resize changes the size whenever the position changes
        var off = new POINT { X = c.X - r.Left, Y = c.Y - r.Top };
        if (moved) _anchor = off; // the window moved itself this tick: re-anchor (see Steady)
        var step = Near(off, _grab);
        _held = sameSize && step && Steady(off); // the window kept up with the cursor
        var drift = step ? new POINT { X = off.X - _anchor.X, Y = off.Y - _anchor.Y } : new POINT { X = off.X - _grab.X, Y = off.Y - _grab.Y };
        (_grab, _last) = (off, r);
        if (!_move) return;
        if (!IsWindowVisible(_hwnd)) { Show(c); if (_drag == IntPtr.Zero) return; }
        var on = HitTest(c);
        _lastHot = _held ? on : -1;
        if (_lastHot != _hot) { _hot = _lastHot; InvalidateRect(_hwnd, null, 0); }
        if (on != _loggedOn || (on >= 0 && _held != _loggedHot))
        {
            Log(on < 0 ? "cursor off the targets"
                : _held ? $"{Name(on)} hot"
                : $"cursor on {Name(on)}, not hot: the window {(sameSize ? $"isn't keeping up with the cursor (offset moved {drift.X},{drift.Y} px {(step ? "from where the window last moved" : "since the last tick")})" : "changed size")}");
            (_loggedOn, _loggedHot) = (on, _held);
        }
        // Stay above any topmost window shown later (a Medium one can't move ours, but can show its own).
        if (++_ticks % 8 == 0) SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    static void Paint(IntPtr h)
    {
        PAINTSTRUCT ps;
        var dc = BeginPaint(h, &ps);
        var s = _shown;
        if (s != null && _w > 0)
        {
            var mem = CreateCompatibleDC(dc);
            var bmp = CreateCompatibleBitmap(dc, _w, _h);
            var oldBmp = SelectObject(mem, bmp);
            uint surface = s.Colours[0], stroke = s.Colours[1], subtle = s.Colours[2], fg = s.Colours[3], muted = s.Colours[4];
            Box(mem, new RECT { Right = _w, Bottom = _h }, surface, stroke, S(24));
            SetBkMode(mem, 1); // TRANSPARENT
            var oldFont = SelectObject(mem, _headFont);
            Text(mem, Header, _headRect, muted);
            SelectObject(mem, _font);
            for (var i = 0; i < _rects.Length && i < s.Targets.Length; i++)
            {
                var t = s.Targets[i];
                var hot = i == _hot;
                var r = _rects[i];
                Box(mem, r, hot ? t.Colour : subtle, hot ? t.Colour : subtle, S(16));
                var text = hot ? OnColour(t.Colour) : fg;
                int cx = r.Left + S(14), cy = (r.Top + r.Bottom) / 2;
                if (t.Add) Text(mem, "+", new RECT { Left = cx, Top = r.Top, Right = cx + S(14), Bottom = r.Bottom }, text);
                else Dot(mem, cx, cy - S(5), S(10), t.Colour, hot ? text : t.Colour);
                Text(mem, t.Label, new RECT { Left = cx + S(20), Top = r.Top, Right = r.Right - S(14), Bottom = r.Bottom }, text);
            }
            SelectObject(mem, oldFont);
            BitBlt(dc, 0, 0, _w, _h, mem, 0, 0, SRCCOPY);
            SelectObject(mem, oldBmp);
            DeleteObject(bmp);
            DeleteDC(mem);
        }
        EndPaint(h, &ps);
    }

    static void Box(IntPtr dc, RECT r, uint fill, uint edge, int radius)
    {
        var brush = CreateSolidBrush(fill);
        var pen = CreatePen(0, Math.Max(1, S(1)), edge);
        var ob = SelectObject(dc, brush);
        var op = SelectObject(dc, pen);
        RoundRect(dc, r.Left, r.Top, r.Right, r.Bottom, radius, radius);
        SelectObject(dc, ob);
        SelectObject(dc, op);
        DeleteObject(brush);
        DeleteObject(pen);
    }

    static void Dot(IntPtr dc, int x, int y, int d, uint fill, uint ring)
    {
        var brush = CreateSolidBrush(fill);
        var pen = CreatePen(0, Math.Max(1, S(3) / 2), ring);
        var ob = SelectObject(dc, brush);
        var op = SelectObject(dc, pen);
        Ellipse(dc, x, y, x + d, y + d);
        SelectObject(dc, ob);
        SelectObject(dc, op);
        DeleteObject(brush);
        DeleteObject(pen);
    }

    /// Plain text: one line, no & prefixes, cut with an ellipsis.
    static void Text(IntPtr dc, string s, RECT r, uint colour)
    {
        SetTextColor(dc, colour);
        fixed (char* p = s) DrawTextW(dc, p, s.Length, &r, DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
    }

    /// White text on a dark target colour, near-black on a light one (0x00BBGGRR).
    static uint OnColour(uint c)
    {
        int r = (int)(c & 0xFF), g = (int)((c >> 8) & 0xFF), b = (int)((c >> 16) & 0xFF);
        return r * 299 + g * 587 + b * 114 > 150_000 ? 0x1A1A1Au : 0xFFFFFFu;
    }
}
