namespace FocusApp;

/// Hidden title bars (Decision 12). While a view hides them, its active app window is laid out so
/// its title bar sits just above the content area, and a window region cuts away the title bar and
/// frame. DWM's frame is turned off while cropped (without that, 26H2 draws the title bar and the
/// drop shadow through the region). The app's styles are never changed, so giving the window back only
/// removes the region and turns the frame back on (AttachedWindow.ApplyCrop / ClearCrop), and the
/// window keeps its size. A window whose bar is shown but that draws its own (DrawsOwnFrame) gets the same
/// treatment with a region round its visible frame (ViewWindow.PlaceFrameless): no shadow over Focus's chrome.
public static class TitleBars
{
    /// How much of the window to cut away on each side (physical pixels from its outer edges).
    public readonly record struct Crop(int Left, int Top, int Right, int Bottom);

    // Hit-test answers that belong to a title bar: nowhere/border, caption, system menu, the caption
    // buttons and the top resize edge. HTMENU (a classic menu bar) and HTCLIENT end it.
    static readonly HashSet<long> CaptionHits = [0, 2, 3, 8, 9, 12, 13, 14, 18, 20, 21];
    /// At 96 DPI. A "title bar" taller than this (an app that answers caption everywhere) is left alone.
    const int MaxCaption = 160;
    /// Total time the hit tests may take on the UI thread.
    const int BudgetMs = 150;

    /// Where the window's content starts, found by asking the app what is at each point down its
    /// right-hand edge (where the ✕ is) and down its middle: classic apps and apps that draw their own
    /// title bar (Office, Chrome, Edge, Teams, the new Notepad) all answer WM_NCHITTEST with
    /// HTCAPTION / HTCLOSE there, because Windows needs that for dragging and Snap.
    /// Null when it can't be told (hung, elevated, or no title bar found); then the bar is left alone.
    /// b: the window's invisible borders (AttachedWindow.Borders: DWM reads none while its frame is off).
    public static Crop? Measure(IntPtr h, Native.RECT b)
    {
        if (!Native.GetWindowRect(h, out var wr) || !Native.GetClientRect(h, out var cr)) return null;
        var origin = new Native.POINT();
        if (!Native.ClientToScreen(h, ref origin)) return null;
        if (ContentTop(h, wr, b) is not { } top) return null;
        // The sides and bottom: the client area's edges, or the invisible resize borders if wider
        // (an app that draws into its whole window).
        var left = Math.Max(origin.X - wr.Left, b.Left);
        var right = Math.Max(wr.Right - (origin.X + cr.Width), b.Right);
        var bottom = Math.Max(wr.Bottom - (origin.Y + cr.Height), b.Bottom);
        if (left < 0 || right < 0 || bottom < 0 || left + right >= wr.Width || top + bottom >= wr.Height) return null;
        return new Crop(left, top, right, bottom);
    }

    /// The window paints its own title bar and caption buttons (CropRules.DrawsOwnFrame), so DWM's frame may go off
    /// while the bar is shown. b: its invisible borders (AttachedWindow.Borders). Never asks the app anything.
    public static bool DrawsOwnFrame(IntPtr h, Native.RECT b) => DrawsOwnFrame(h, b, out _);

    /// As DrawsOwnFrame. notOwn: when it says no after reading everything, what it decided on (the same reads, no
    /// new call): the window class, the client area's top below the window's top, and b.Top. Null otherwise.
    public static bool DrawsOwnFrame(IntPtr h, Native.RECT b, out (string Class, int ClientOffset, int BordersTop)? notOwn)
    {
        notOwn = null;
        if (HandsOff.Window(h) || !Native.GetWindowRect(h, out var wr)) return false; // Decision 18
        var origin = new Native.POINT();
        if (!Native.ClientToScreen(h, ref origin)) return false;
        var cls = Native.GetClass(h);
        if (CropRules.DrawsOwnFrame(cls, origin.Y, wr.Top + b.Top)) return true;
        notOwn = (cls, origin.Y - wr.Top, b.Top);
        return false;
    }

    /// Why the crop didn't take, checked with it in place; null when it did. Two causes have been seen
    /// on this PC's Windows 11 26H2, and they disagree, so each is logged on its own to settle it on
    /// real apps (PRs #32 and #39):
    /// - "no region after SetWindowRgn": a spike (2026-11-26) read RGN_ERROR straight after a
    ///   successful SetWindowRgn on another process's window (Chrome, Edge, VS Code, a WinForms window),
    ///   while the same call on its own window worked. Unconfirmed: PR #32 read a region back from a live
    ///   Brave window. Chromium may reset its own region on size or position changes, which could
    ///   explain both readings.
    /// - "DWM frame still drawn": on builds that honour regions, setting one turns DWM's frame off; here
    ///   it stays on, and the caption, its buttons and a self-drawn title bar's backdrop (Chromium's Mica
    ///   bar, Explorer's tab row) show where the region cut them away, over Focus's pill and tab strip.
    ///   Fails safe: if DWM can't be asked, assume it draws the frame (the window keeps its title bar).
    /// Without the first check, an app whose DWM frame reads "off" would sit uncut over Focus's top row.
    public static string? CropFailure(IntPtr h)
    {
        if (Native.GetWindowRgnBox(h, out _) == Native.RGN_ERROR) return "no region after SetWindowRgn";
        if (Native.DwmGetWindowAttribute(h, Native.DWMWA_NCRENDERING_ENABLED, out var on, 4) != 0 || on != 0)
            return "DWM frame still drawn";
        return null;
    }

    /// Rows from the window's top edge to the first row that isn't title bar, on both columns
    /// (the lower one wins: Chrome's tabs end the bar early in the middle but not by the ✕).
    static int? ContentTop(IntPtr h, Native.RECT wr, Native.RECT b)
    {
        if (HandsOff.Window(h)) return null; // not asked (Decision 18)
        var v = new Native.RECT { Left = wr.Left + b.Left, Top = wr.Top + b.Top, Right = wr.Right - b.Right, Bottom = wr.Bottom - b.Bottom };
        // The monitor's DPI, not the window's: a DPI-unaware app reads 96 on a 150% monitor, and its
        // title bar is still drawn scaled up there.
        var dpi = GetDpiForMonitor(Native.MonitorFromWindow(h, Native.MONITOR_DEFAULTTONEAREST), 0, out var mx, out _) == 0 && mx > 0
            ? (int)mx : (int)Native.GetDpiForWindow(h); // 0: MDT_EFFECTIVE_DPI
        if (dpi <= 0) dpi = 96;
        var limit = MaxCaption * dpi / 96;
        var budget = System.Diagnostics.Stopwatch.StartNew();
        var top = 0;
        foreach (var x in new[] { v.Right - 16 * dpi / 96, (v.Left + v.Right) / 2 })
        {
            int? stop = null;
            for (var y = v.Top; y < v.Top + limit; y++)
            {
                var left = BudgetMs - (int)budget.ElapsedMilliseconds;
                if (left <= 0) return null;
                // A DPI-unaware app takes its own (logical) coordinates; Focus works in physical pixels
                // (as EdgeBlockers.HitAt). A no-op for a per-monitor aware app.
                var q = new Native.POINT { X = x, Y = y };
                PhysicalToLogicalPointForPerMonitorDPI(h, ref q);
                var lp = new IntPtr((q.Y << 16) | (q.X & 0xFFFF));
                if (Native.SendMessageTimeout(h, Native.WM_NCHITTEST, IntPtr.Zero, lp, Native.SMTO_ABORTIFHUNG,
                        (uint)left, out var hit) == IntPtr.Zero) return null; // hung, slow, or elevated (UIPI)
                if (CaptionHits.Contains((short)hit.ToInt64())) continue;
                stop = y;
                break;
            }
            if (stop is not { } s) return null; // all "title bar": not one we can tell apart from content
            top = Math.Max(top, s - wr.Top);
        }
        return top;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr h, ref Native.POINT p);
    [System.Runtime.InteropServices.DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
}
