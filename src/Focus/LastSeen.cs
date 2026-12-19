using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FocusApp;

/// The overview's last-seen pictures (fractal PR 8b; owner: a hidden view shows the last picture Focus took of it,
/// never of a Hands off window). Pictures are taken only while a window is on screen; hiding or switching never
/// waits for one. The overview (ViewManager.Overview.cs, 9a) calls Refresh on its throttle and OverviewOpening,
/// and Forget when a tab leaves. All members are for the UI thread.
static class LastSeen
{
    const int CaptureTimeoutMs = 1500;
    static readonly LastSeenStore<IntPtr, BitmapSource> _pictures = new();
    static readonly LastSeenThrottle<IntPtr> _throttle = new();
    static bool _gateLogged;

    /// Raised on the UI thread whenever a fresh non-blank capture is stored for a window handle.
    public static event Action<IntPtr>? Captured;

    /// The last picture of the window and when it was taken (Environment.TickCount64), for LastSeenRules.AgeLabel.
    public static (BitmapSource Image, long TakenMs)? Get(IntPtr hwnd) => _pictures.Get(hwnd);

    /// The tab's last picture, for the overview's hidden panes (its LastSeenOf, after the gate): a lookup
    /// in this store, no call on the window.
    public static BitmapSource? Of(WindowTab tab) => Get(tab.Hwnd)?.Image;

    /// The tab left its view, or Focus let the window go: its picture goes. A capture still running is dropped by
    /// its stillHere.
    public static void Forget(IntPtr hwnd)
    {
        _pictures.Forget(hwnd);
        _throttle.Forget(hwnd);
    }

    /// The throttled refresh for a shown tab: at most once a minute, only while its view is in front and Focus
    /// isn't dragging or animating. stillHere: whether the tab is still shown when the picture comes back.
    public static void Refresh(WindowTab tab, IntPtr viewHwnd, bool inFront, bool busy, Func<bool> stillHere)
    {
        if (_throttle.Due(tab.Hwnd, Environment.TickCount64, inFront, busy)) _ = Capture(tab, viewHwnd, stillHere);
    }

    /// The overview is opening: try each shown tab now, whatever the throttle says. Never waited for.
    public static void OverviewOpening(IEnumerable<WindowTab> shown, IntPtr viewHwnd, Func<WindowTab, bool> stillHere)
    {
        foreach (var tab in shown)
            if (_throttle.Due(tab.Hwnd, Environment.TickCount64, true, false, overviewOpening: true)) _ = Capture(tab, viewHwnd, () => stillHere(tab));
    }

    /// A view is about to hide on a view switch: try each shown tab now, behind the gate and throttle. Never waited for.
    public static void ViewLeaving(IEnumerable<WindowTab> shown, IntPtr viewHwnd, bool busy, Func<WindowTab, bool> stillHere)
    {
        foreach (var tab in shown)
            if (_throttle.Due(tab.Hwnd, Environment.TickCount64, true, busy)) _ = Capture(tab, viewHwnd, () => stillHere(tab));
    }

    /// The fail-closed gate every picture of a held window goes through, the overview's and the taskbar preview's
    /// (LastSeenRules.Check, whose first line is OverviewRules.Preview). May throw: the caller then draws nothing.
    public static LastSeenEnd Gate(WindowTab tab, IntPtr viewHwnd, bool adoptPid = false) =>
        LastSeenRules.Check(Facts(tab), Settings.Current.HandsOffApps, tab.Saved.Pid,
            () => Native.GetPid(tab.Hwnd), pid => HandsOff.LookPid(pid, tab.Saved.Pid),
            () => Native.IsWindowVisible(tab.Hwnd) && !Native.IsIconic(tab.Hwnd),
            () => IconicBitmaps.Protected(tab.Hwnd),
            () => IconicBitmaps.Virtualized(tab.Hwnd, Native.GetDpiForWindow(viewHwnd)), adoptPid);

    /// The only overview caller of IconicBitmaps.CaptureAsync. Its first call is the gate (Gate above); no call
    /// takes the window's handle before it.
    static async Task<LastSeenEnd> Capture(WindowTab tab, IntPtr viewHwnd, Func<bool> stillHere)
    {
        var hwnd = tab.Hwnd;
        LastSeenEnd end;
        try
        {
            end = Gate(tab, viewHwnd);
        }
        catch (Exception ex)
        {
            // Fails closed: no capture, and its old picture goes. Logged once a run (no handle, pid or name).
            _pictures.Forget(hwnd);
            if (!_gateLogged) { _gateLogged = true; Store.Log($"last-seen gate failed: {ex.Message}"); }
            return LastSeenEnd.NotLastSeen;
        }
        if (LastSeenRules.Drops(end)) _pictures.Forget(hwnd); // never hand out a picture of a window that's now refused
        if (end == LastSeenEnd.NotVisible) _throttle.RecordFailure(hwnd, Environment.TickCount64);
        if (end != LastSeenEnd.Go) return end;
        if (Application.Current?.Dispatcher is not { } ui) return LastSeenEnd.Blank; // shutting down
        // One capture of a window at a time: a second (the overview opening mid-capture) would be refused by
        // IconicBitmaps and, ending first, make the running one's good picture Late. The running one stores it.
        if (_pictures.Capturing(hwnd)) return LastSeenEnd.Blank;
        var version = _pictures.Begin(hwnd); // a drop or a newer capture from now on makes this one stale
        try
        {
            var small = await IconicBitmaps.CaptureAsync(hwnd, CaptureTimeoutMs) is { } shot
                ? await Task.Run(() => Downscale(shot.Image)).ConfigureAwait(false) : null;
            return await ui.InvokeAsync(() =>
            {
                end = LastSeenRules.Finish(small != null, !tab.Released && stillHere());
                if (end == LastSeenEnd.Kept && !_pictures.PutIf(hwnd, version, small!, Environment.TickCount64)) end = LastSeenEnd.Late;
                if (end == LastSeenEnd.Kept) Captured?.Invoke(hwnd);
                else _pictures.End(hwnd, version);
                if (end == LastSeenEnd.Blank) _throttle.RecordFailure(hwnd, Environment.TickCount64);
                return end;
            });
        }
        catch (Exception ex)
        {
            _ = ui.BeginInvoke(() => _pictures.End(hwnd, version)); // UI thread only; or Capturing refuses every later one
            _ = ui.BeginInvoke(() => _throttle.RecordFailure(hwnd, Environment.TickCount64));
            Store.Log($"last-seen picture failed: {ex.Message}");
            return LastSeenEnd.Blank;
        }
    }

    /// Focus's own records only: nothing here asks the window.
    static PreviewFacts Facts(WindowTab tab) =>
        new(tab.ExeFile, PreviewKind.App, tab.Released, tab.Saved.ViaHelper, tab.HelperStopped);

    /// Inside a LastSeenRules.MaxSide square, copied out so the full-size pixels can go. Runs on a pool thread.
    static BitmapSource Downscale(BitmapSource image)
    {
        var (w, h) = LastSeenRules.Scaled(image.PixelWidth, image.PixelHeight);
        if (w == image.PixelWidth && h == image.PixelHeight) return image;
        var scale = new ScaleTransform((double)w / image.PixelWidth, (double)h / image.PixelHeight);
        var small = new WriteableBitmap(new TransformedBitmap(image, scale));
        small.Freeze();
        return small;
    }
}
