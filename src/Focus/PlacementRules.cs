namespace FocusApp;

/// Pure checks behind window placement and the taskbar worker, so the tests can run them.
public static class PlacementRules
{
    /// A rectangle in screen pixels (left, top, right, bottom), as Native.RECT holds it, or the four borders.
    public readonly record struct Edges(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    /// The widest invisible border believed, at 96 DPI (Windows 11 draws about 8 px at 100%).
    public const int MaxBorderAt96 = 64;

    /// Size and minimum size (in DIPs) for the "No views yet" compact empty window and the default full workspace window.
    public const int EmptyWidthDip = 560, EmptyHeightDip = 360;
    public const int EmptyMinWidthDip = 480, EmptyMinHeightDip = 300;
    public const int DefaultWidthDip = 1280, DefaultHeightDip = 820;
    public const int DefaultMinWidthDip = 980, DefaultMinHeightDip = 400;

    /// A rectangle of widthDip x heightDip (scaled by dpiScale to physical pixels, clamped to workArea)
    /// centered inside workArea.
    public static Box CenteredBox(Box workArea, int widthDip, int heightDip, double dpiScale)
    {
        var scale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;
        var availW = Math.Max(1, workArea.Width);
        var availH = Math.Max(1, workArea.Height);
        var w = Math.Min(availW, Math.Max(1, (int)Math.Round(widthDip * scale)));
        var h = Math.Min(availH, Math.Max(1, (int)Math.Round(heightDip * scale)));
        var left = workArea.Left + (availW - w) / 2;
        var top = workArea.Top + (availH - h) / 2;
        return new Box(left, top, left + w, top + h);
    }

    /// The invisible resize borders round a window: how far its visible frame (DWM's extended frame bounds)
    /// sits inside its outer rectangle (GetWindowRect) on each side. Null when the readings can't be trusted:
    /// either rectangle empty ({0,0,0,0} from a window not shown yet, or mid-move), or a border negative or
    /// wider than MaxBorderAt96 at this DPI (a stale frame from before a move). Placing by such a border would
    /// put the window off screen, so the caller falls back to a value it kept or the system's default frame.
    public static Edges? Borders(Edges outer, Edges visible, uint dpi)
    {
        if (outer.Width <= 0 || outer.Height <= 0 || visible.Width <= 0 || visible.Height <= 0) return null;
        var b = new Edges(visible.Left - outer.Left, visible.Top - outer.Top, outer.Right - visible.Right, outer.Bottom - visible.Bottom);
        var max = MaxBorderAt96 * (int)(dpi == 0 ? 96 : dpi) / 96;
        if (b.Left < 0 || b.Right < 0 || b.Top < 0 || b.Bottom < 0) return null;
        if (b.Left > max || b.Right > max || b.Top > max || b.Bottom > max) return null;
        return b;
    }

    /// A view window shown again from the tray (or a hidden pop-out) that now lies on no monitor: its monitor was
    /// unplugged or undocked while it was hidden, and Windows moves only shown windows off a removed monitor. It
    /// is placed again as at start (sweep3 finding 3). A minimised one is left alone: its restore place counts.
    public static bool ReplaceOnShow(bool wasHidden, bool minimised, bool onAMonitor) => wasHidden && !minimised && !onAMonitor;

    /// Where ApplyPlacement puts a window with outer rectangle b in the work area work, given its invisible borders e:
    /// no bigger than the work area plus the borders, its visible frame kept inside. Max last: a window wider (taller)
    /// than the work area keeps its left (top) edge on screen.
    public static Edges Clamp(Edges b, Edges work, Edges e)
    {
        var w = Math.Min(b.Width, work.Width + e.Left + e.Right);
        var h = Math.Min(b.Height, work.Height + e.Top + e.Bottom);
        var x = Math.Max(work.Left - e.Left, Math.Min(b.Left, work.Right + e.Right - w));
        var y = Math.Max(work.Top - e.Top, Math.Min(b.Top, work.Bottom + e.Bottom - h));
        return new Edges(x, y, x + w, y + h);
    }

    /// The taskbar worker's memory of its last AddTab per window (_posted when it started, and its note).
    /// A job posted before that AddTab started is covered by it: the same window queued twice.
    public static bool Covered(IReadOnlyDictionary<IntPtr, (long At, string Note)> last, IntPtr h, long seq, out string note)
    {
        if (last.TryGetValue(h, out var l) && l.At >= seq) { note = l.Note; return true; }
        note = "";
        return false;
    }

    /// Remember an AddTab only when the button was added. Anything else (hidden, so "added when it shows",
    /// or a failure) must not cover a job queued meanwhile: that job is the recheck that adds the button.
    public static void Record(Dictionary<IntPtr, (long At, string Note)> last, IntPtr h, long at, string note, bool added)
    {
        if (added) last[h] = (at, note);
        else last.Remove(h);
    }

    /// The same window as a cached reading: an HWND is only that window while its process (pid and start
    /// time) is the same; a handle or pid Windows hands out again is someone else's.
    public static bool SameOwner(uint pid, long start, uint nowPid, long nowStart) => pid == nowPid && start == nowStart;

    /// How long a pid match alone is trusted before the start time is read again (opening the process).
    public const long OwnerCheckMs = 5000;

    /// The cheap part of SameOwner, for a check made on every layout: another pid is another window; the
    /// same pid, with the start time read within OwnerCheckMs, is the same one. Null: read the start time.
    public static bool? SameOwnerCheap(uint pid, uint nowPid, long checkedAt, long now) =>
        pid != nowPid ? false : now - checkedAt < OwnerCheckMs ? true : null;
}
