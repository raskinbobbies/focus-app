using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace FocusApp;

/// The taskbar thumbnail and Aero Peek of this window (docs/PLAN.md, "Taskbar previews"): the view as you
/// see it. DWM asks only when you hover the taskbar button (WM_DWMSENDICONIC*), and the picture is made then:
/// Focus's own chrome drawn by WPF, with each pane's shown app window (PrintWindow, off the UI thread) or web page
/// (CapturePreviewAsync) laid into its body, and the rail and email panel overlays on top. Nothing
/// runs while idle: tab and view switches, renames and resizes only tell DWM to ask again (at most every
/// 500 ms). An admin window (Medium can't read it) or one with no picture yet shows its icon and title.
public partial class ViewWindow
{
    /// A shown tab's picture as last captured, cut to what its pane's body showed, where it goes in DIPs from the
    /// body's top-left, and when (Environment.TickCount64). Kept for when a new one can't be had: Focus minimised
    /// (Windows hides the app windows, and pages are suspended), a hung app, a capture that timed out. Only of the
    /// tabs shown, one per pane, since the taskbar button shows only the view on screen here.
    sealed record ContentFrame(BitmapSource Image, Rect At, long Taken);
    readonly Dictionary<TabBase, ContentFrame> _frames = [];
    IntPtr _lastForeground;
    Native.POINT _peekAt;             // the client area's top-left from the window's (pixels), for Peek
    bool _previewBusy;
    (int W, int H)? _thumbWanted;     // DWM asked for a thumbnail no larger than this
    bool _peekWanted;
    long _previewInvalidAt;
    readonly DispatcherTimer _previewTimer = new();
    // After an answer: hovering doesn't move the foreground, so typing in the app and then hovering would keep
    // the old picture. DWM re-asks only while a preview shows, so this costs nothing once the hover ends.
    readonly DispatcherTimer _reaskTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    const int CaptureTimeoutMs = 400, InvalidateEveryMs = 500, FreshFrameMs = 2000, RecaptureMs = 500;
    bool _closed;
    // Pages with a capture still running: one at a time each, until it lands or WebCaptureCapMs passes.
    readonly Dictionary<WebTab, WebCapture> _webCapturing = [];
    const int WebCaptureCapMs = 10_000;
    // The last composed pictures, reused while nothing they show changed (a re-ask with no new frame).
    sealed record Composed(object Key, BitmapSource Image);
    Composed? _thumbComposed, _peekComposed;
    int _layoutEpoch;                 // bumped by every InvalidatePreviews: the chrome may have changed

    void InitThumbnails()
    {
        IconicBitmaps.Enable(_hwnd);
        // changed false: a real change already bumped the epoch when it was asked for; a re-ask must not.
        _previewTimer.Tick += (_, _) => { _previewTimer.Stop(); InvalidatePreviews(changed: false); };
        _reaskTimer.Tick += (_, _) => { _reaskTimer.Stop(); InvalidatePreviews(changed: false); };
        _views.ForegroundChanged += ForegroundLeft;
        // Light/Dark switched: the kept composites still wear the old colours.
        void Themed() => InvalidatePreviews();
        Theme.Changed += Themed;
        Closed += (_, _) =>
        {
            Theme.Changed -= Themed;
            _closed = true;
            _previewTimer.Stop();
            _reaskTimer.Stop();
            _thumbComposed = _peekComposed = null;
            _views.ForegroundChanged -= ForegroundLeft;
        };
    }

    /// Each pane's shown tab with that pane, as PlaceOtherPanes lays them out: the focused pane's is _active, any
    /// other's is its PaneShown entry (not the tab's PaneId). A tab two entries hold is in the last. Released and
    /// popped-out windows aren't shown here. Focus's records only: no call on a window.
    List<(Guid Pane, TabBase Tab)> ShownTabs()
    {
        var layout = ShownLayout();
        var focus = ShownRules.PaneOf(layout, _ws?.FocusedPane ?? Guid.Empty);
        return SplitTree.Panes(layout)
            .Select(p => (Pane: p.Id, Tab: p.Id == focus ? _active : _ws?.PaneShown.GetValueOrDefault(p.Id)))
            .Where(s => s.Tab is not (null or WindowTab { Released: true } or WindowTab { PoppedOut: true })
                && (s.Pane == focus || s.Tab != _active))
            .GroupBy(s => s.Tab!).Select(g => (g.Last().Pane, g.Key)).ToList();
    }

    /// Each shown tab with its pane's body, in DIPs from the content area's top-left (one pane: all of it).
    List<(TabBase Tab, Rect Body)> ShownBodies()
    {
        var px = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var bodies = PaneBodies(new Point(), new Point(Host.ActualWidth * px, Host.ActualHeight * px));
        var whole = new Rect(0, 0, Host.ActualWidth, Host.ActualHeight);
        return ShownTabs().Select(s =>
        {
            if (bodies == null) return (s.Tab, whole);
            var b = bodies[s.Pane];
            return (s.Tab, new Rect(b.Left / px, b.Top / px, Math.Max(0, b.Width) / px, Math.Max(0, b.Height) / px));
        }).ToList();
    }

    bool IsShownTab(TabBase tab) => ShownTabs().Any(s => s.Tab == tab);

    /// Every shown tab that can be captured now has a picture younger than ms (one that can't, an admin or Hands off
    /// window, would otherwise have the other panes captured again on every ask).
    bool Fresh(int ms) => ShownTabs().All(s =>
        (_frames.TryGetValue(s.Tab, out var f) && Environment.TickCount64 - f.Taken < ms)
        || !(s.Tab is WindowTab win ? Capturable(win) : s.Tab is WebTab { View.IsVisible: true }));

    /// Work in the shown tab (reading on in a page, typing) changes the picture without any switch: when the
    /// foreground leaves this window or its shown app, DWM is told to ask again, so the next hover is current.
    void ForegroundLeft(IntPtr fg)
    {
        var was = _lastForeground;
        _lastForeground = fg;
        if (was != fg && (was == _hwnd || ShownWindowsHere().Any(w => w.Hwnd == was))) InvalidatePreviews();
    }

    /// A tab closed or given back: drop its picture.
    void ForgetFrame(TabBase tab)
    {
        _frames.Remove(tab);
        if (tab is WebTab web) _webCapturing.Remove(web);
    }

    /// Why the shown app window gets the icon card instead of a picture; null when it can be captured.
    /// No call takes the window's handle before the overview's own gate (LastSeen.Gate: Hands off, then its pid);
    /// a gate that throws gives the card.
    string? NoPicture(WindowTab win)
    {
        if (win.Saved.ViaHelper || win.HelperStopped) return "Runs as administrator: no preview";
        LastSeenEnd end;
        try { end = LastSeen.Gate(win, _hwnd, adoptPid: true); } // a tab with no saved pid keeps its preview
        catch { end = LastSeenEnd.NotLastSeen; }
        return LastSeenRules.TaskbarCard(end, () => IconicBitmaps.Protected(win.Hwnd),
            () => IconicBitmaps.Virtualized(win.Hwnd, Native.GetDpiForWindow(_hwnd)));
    }

    /// DWM's requests: answered after the message returns, since the picture takes a moment.
    bool ThumbnailMessage(int msg, IntPtr lParam)
    {
        if (msg == IconicBitmaps.WM_DWMSENDICONICTHUMBNAIL)
        {
            var l = lParam.ToInt64();
            _thumbWanted = ((int)((l >> 16) & 0xFFFF), (int)(l & 0xFFFF)); // high word: max width; low: max height
        }
        else if (msg == IconicBitmaps.WM_DWMSENDICONICLIVEPREVIEWBITMAP) _peekWanted = true;
        else return false;
        if (!_previewBusy) _ = SendPreviews();
        return true;
    }

    /// Tell DWM the picture changed (tab or view switch, rename, resize): it asks again when it next shows
    /// one. At most one per InvalidateEveryMs; the last change within that time still gets through.
    /// changed false: only a re-ask (the app may have drawn), so composed pictures of the same frame stay good.
    void InvalidatePreviews(bool changed = true)
    {
        if (_hwnd == IntPtr.Zero || _closed) return;
        if (changed) { _layoutEpoch++; _thumbComposed = _peekComposed = null; }
        var since = Environment.TickCount64 - _previewInvalidAt;
        if (since >= InvalidateEveryMs)
        {
            _previewTimer.Stop();
            _previewInvalidAt = Environment.TickCount64;
            IconicBitmaps.Invalidate(_hwnd);
        }
        else if (!_previewTimer.IsEnabled)
        {
            _previewTimer.Interval = TimeSpan.FromMilliseconds(InvalidateEveryMs - since);
            _previewTimer.Start();
        }
    }

    async Task SendPreviews()
    {
        _previewBusy = true;
        try
        {
            while (_thumbWanted != null || _peekWanted)
            {
                var thumb = _thumbWanted;
                var peek = _peekWanted;
                _thumbWanted = null;
                _peekWanted = false;
                // Thumbnail and Peek asked one after the other: one capture serves both.
                if (!Fresh(RecaptureMs)) await RefreshFrame();
                if (_closed || _ws == null) return; // closing, or nothing to show: DWM keeps its own
                if (thumb is { } size && CachedCompose(ref _thumbComposed, size.W, size.H) is { } t) IconicBitmaps.SetThumbnail(_hwnd, t);
                if (peek && CachedCompose(ref _peekComposed, int.MaxValue, int.MaxValue) is { } p)
                {
                    if (WindowState != WindowState.Minimized && Native.GetWindowRect(_hwnd, out var wr))
                    {
                        var o = new Native.POINT();
                        if (Native.ClientToScreen(_hwnd, ref o)) _peekAt = new Native.POINT { X = o.X - wr.Left, Y = o.Y - wr.Top };
                    }
                    IconicBitmaps.SetLivePreview(_hwnd, p, _peekAt);
                }
                // One re-ask later, while the app can still change; minimised, nothing new can be captured.
                // Only for the thumbnail: DWM asks for Peek again with it while Peek shows, and Peek alone
                // (the full-size picture) isn't worth a timer of its own.
                if (thumb != null && WindowState != WindowState.Minimized && !_closed) { _reaskTimer.Stop(); _reaskTimer.Start(); }
            }
        }
        catch (Exception ex) { Store.Log($"taskbar preview failed: {ex.Message}"); }
        finally { _previewBusy = false; }
    }

    /// Capture the shown tabs again if they are on screen; otherwise their frames stay as they were.
    /// invalidate: tell DWM once a new frame is kept (the minimise path, which answers no request itself).
    async Task RefreshFrame(bool invalidate = false)
    {
        if (!IsVisible || WindowState == WindowState.Minimized || !Host.IsVisible) return;
        var shown = ShownBodies();
        foreach (var gone in _frames.Keys.Where(t => shown.All(s => s.Tab != t)).ToList()) _frames.Remove(gone);
        // All started at once: on the minimise path every window must be asked before it hides.
        await Task.WhenAll(shown.Select(s => CaptureShown(s.Tab, s.Body, invalidate)).ToList());
    }

    async Task CaptureShown(TabBase tab, Rect body, bool invalidate)
    {
        try
        {
            switch (tab)
            {
                case WindowTab win when Capturable(win):
                    // Where the pane's body is on screen now: after the await the window may be minimised (the
                    // minimise path) and its place on screen gone.
                    var area = (Host.PointToScreen(body.TopLeft), Host.PointToScreen(body.BottomRight), VisualTreeHelper.GetDpi(this).DpiScaleX);
                    if (await IconicBitmaps.CaptureAsync(win.Hwnd, CaptureTimeoutMs) is { } shot && IsShownTab(tab) && !_closed)
                    {
                        KeepWindowFrame(win, shot, area);
                        if (invalidate) InvalidatePreviews();
                    }
                    break;
                case WebTab { View: { IsVisible: true, CoreWebView2: { } core } view } web:
                    await KeepWebFrame(web, view, core, body.TopLeft, invalidate);
                    break;
            }
        }
        catch (Exception ex) { Store.Log($"taskbar preview capture failed: {ex.Message}"); }
    }

    sealed class WebCapture { public bool Late; public long Started = Environment.TickCount64; }

    /// Capture the page, waiting at most CaptureTimeoutMs. A capture that takes longer still lands: its
    /// frame is kept and DWM told to ask again. One per page at a time, so a slow page isn't asked again
    /// on every re-ask while its last capture still runs.
    async Task KeepWebFrame(WebTab web, Microsoft.Web.WebView2.Wpf.WebView2 view, CoreWebView2 core, Point body, bool invalidate)
    {
        // Still running: it invalidates when it lands. One stuck past WebCaptureCapMs (a hung renderer, a
        // page hidden mid-capture) is abandoned: its result, if it ever comes, is ignored.
        if (_webCapturing.TryGetValue(web, out var running) && Environment.TickCount64 - running.Started < WebCaptureCapMs) return;
        // Laid over the page's own place, whatever pixel size the capture came at. Before the entry is
        // made: this throws while the page isn't under Host (in the keeper window during a move).
        var at = new Rect(view.TranslatePoint(new Point(), Host), view.RenderSize);
        at.Offset(-body.X, -body.Y);
        var capture = new WebCapture { Late = invalidate }; // the minimise path answers no request itself
        _webCapturing[web] = capture;
        var landing = LandWebFrame(web, core, at, capture);
        if (await Task.WhenAny(landing, Task.Delay(CaptureTimeoutMs)) != landing) capture.Late = true;
    }

    async Task LandWebFrame(WebTab web, CoreWebView2 core, Rect at, WebCapture capture)
    {
        try
        {
            using var jpeg = new MemoryStream(); // JPEG: cheaper to encode and decode than PNG
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, jpeg);
            if (jpeg.Length == 0 || !Current()) return;
            jpeg.Position = 0;
            var image = await Task.Run(() => // decoded off the UI thread
            {
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.StreamSource = jpeg;
                b.EndInit();
                b.Freeze();
                return b;
            });
            if (!Current()) return;
            _frames[web] = new ContentFrame(image, at, Environment.TickCount64);
            if (capture.Late) InvalidatePreviews();
        }
        catch (Exception ex) { Store.Log($"page preview failed: {ex.Message}"); }
        finally { if (_webCapturing.TryGetValue(web, out var c) && c == capture) _webCapturing.Remove(web); }

        // Still the shown page, and still this capture (not one abandoned for a newer one).
        bool Current() => !_closed && IsShownTab(web) && _webCapturing.TryGetValue(web, out var c) && c == capture;
    }

    /// An app window Focus can read and that is on screen. Admin windows can't be read from Medium (asking
    /// the admin helper to capture them is a later step): they get the icon card.
    bool Capturable(WindowTab win) => !win.Released && NoPicture(win) == null
        && Native.IsWindowVisible(win.Hwnd) && !Native.IsIconic(win.Hwnd);

    /// Keep what its pane's body (area) shows of the window: its visible frame (not its invisible resize borders)
    /// inside the body (a cropped window's title bar lies above it, cut away by its region).
    void KeepWindowFrame(WindowTab win, (BitmapSource Image, Native.RECT Rect) shot, (Point Tl, Point Br, double Px) area)
    {
        var (tl, br, px) = area;
        var r = shot.Rect;
        if (Native.DwmGetWindowRect(win.Hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT f,
                System.Runtime.InteropServices.Marshal.SizeOf<Native.RECT>()) == 0)
            r = new Native.RECT { Left = Math.Max(r.Left, f.Left), Top = Math.Max(r.Top, f.Top), Right = Math.Min(r.Right, f.Right), Bottom = Math.Min(r.Bottom, f.Bottom) };
        int left = Math.Max(r.Left, (int)Math.Round(tl.X)), top = Math.Max(r.Top, (int)Math.Round(tl.Y));
        int right = Math.Min(r.Right, (int)Math.Round(br.X)), bottom = Math.Min(r.Bottom, (int)Math.Round(br.Y));
        // Off the content area altogether (Show all windows put it back on the desktop): not what the view shows.
        if (right - left < 1 || bottom - top < 1) return;
        right = Math.Min(right, shot.Rect.Left + shot.Image.PixelWidth);
        bottom = Math.Min(bottom, shot.Rect.Top + shot.Image.PixelHeight);
        // A copy of just the part, so the full window capture isn't kept alive with it.
        var crop = new CroppedBitmap(shot.Image, new Int32Rect(left - shot.Rect.Left, top - shot.Rect.Top, right - left, bottom - top));
        var stride = crop.PixelWidth * 4;
        var pixels = new byte[stride * crop.PixelHeight];
        crop.CopyPixels(pixels, stride, 0);
        var part = BitmapSource.Create(crop.PixelWidth, crop.PixelHeight, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
        part.Freeze();
        _frames[win] = new ContentFrame(part, new Rect((left - tl.X) / px, (top - tl.Y) / px, (right - left) / px, (bottom - top) / px),
            Environment.TickCount64);
    }

    /// Just before a minimise hides the app windows: the minimised window's preview should show the shown
    /// tab. Nothing waits here, since this runs inside the WndProc. Pointing at the minimise button already
    /// started a capture (MinimizeHover), and a frame from moments ago (the hover that led here, say) is
    /// good enough. Otherwise a capture starts now, and is kept (and DWM told) if it lands before the
    /// window hides; if not, the last frame stays. Win+D and Win+M minimise without SC_MINIMIZE: the last
    /// capture stays.
    void CaptureBeforeMinimize()
    {
        try
        {
            if (!Fresh(FreshFrameMs)) _ = RefreshFrame(invalidate: true);
        }
        catch (Exception ex) { Store.Log($"taskbar preview capture failed: {ex.Message}"); }
        finally { InvalidatePreviews(); } // the minimised window's preview is asked for again
    }

    /// The pointer is on the minimise button: capture the shown tab now, while it is on screen, so a click
    /// finds a fresh frame.
    void MinimizeHover(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_closed || Fresh(RecaptureMs)) return;
        _ = RefreshFrame();
    }

    /// What the chrome shows that changes without an InvalidatePreviews: tab titles and icons, the new-email badge.
    string ChromeVersion()
    {
        var sb = new System.Text.StringBuilder(EmailBadge.IsVisible ? EmailBadgeText.Text : "");
        foreach (var t in _ws?.Tabs ?? []) sb.Append('|').Append(t.Title).Append('#').Append(t.Icon?.GetHashCode());
        return sb.ToString();
    }

    /// Compose, or the last picture composed for the same frame, chrome and size: a re-ask with no new
    /// frame (a capture skipped, or minimised) costs nothing.
    BitmapSource? CachedCompose(ref Composed? cache, int maxW, int maxH)
    {
        // Per pane: which tab, where, its frame's time, and why it has no picture.
        var panes = string.Join(';', ShownBodies().Select(s => $"{s.Tab.GetHashCode()} {s.Body} "
            + $"{_frames.GetValueOrDefault(s.Tab)?.Taken} {(s.Tab is WindowTab w ? NoPicture(w) : null)}"));
        var key = (panes, _active, _layoutEpoch, maxW, maxH, Emails.Shown, _leftShown,
            (Content as FrameworkElement)?.RenderSize, VisualTreeHelper.GetDpi(this).DpiScaleX, ChromeVersion());
        if (cache is { } c && c.Key.Equals(key)) return c.Image;
        var image = Compose(maxW, maxH);
        cache = image != null ? new Composed(key, image) : null;
        return image;
    }

    /// The view as on screen, scaled to fit maxW x maxH (never up), in pixels. Laid out in DIPs, so it works
    /// minimised too (WPF keeps the restored layout).
    BitmapSource? Compose(int maxW, int maxH)
    {
        if (Content is not FrameworkElement root || root.ActualWidth < 1 || root.ActualHeight < 1) return null;
        var px = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double fullW = root.ActualWidth * px, fullH = root.ActualHeight * px;
        var scale = Math.Min(1, Math.Min(maxW / fullW, maxH / fullH));
        int w = Math.Max(1, (int)Math.Floor(fullW * scale)), h = Math.Max(1, (int)Math.Floor(fullH * scale));
        var bounds = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(w / root.ActualWidth, h / root.ActualHeight));
            dc.DrawRectangle(Background ?? Brushes.Black, null, bounds);
            dc.DrawRectangle(Snapshot(root, root.ActualWidth, root.ActualHeight), null, bounds);
            var host = new Rect(Host.TranslatePoint(new Point(), root), new Size(Host.ActualWidth, Host.ActualHeight));
            if (Host.IsVisible && host.Width >= 1 && host.Height >= 1)
            {
                dc.PushClip(new RectangleGeometry(host));
                foreach (var (tab, body) in ShownBodies())
                {
                    var pane = Rect.Offset(body, host.X, host.Y);
                    var noPicture = tab is WindowTab win ? NoPicture(win) : null;
                    dc.PushClip(new RectangleGeometry(pane));
                    if (noPicture == null && _frames.TryGetValue(tab, out var f))
                        dc.DrawImage(f.Image, new Rect(pane.X + f.At.X, pane.Y + f.At.Y, f.At.Width, f.At.Height));
                    else if (tab is WindowTab or WebTab) DrawCard(dc, pane, tab, noPicture, px);
                    dc.Pop();
                }
                // The email panel's overlay, over the content area's right side.
                if (Emails.Shown)
                {
                    var mw = Math.Min(MailWidth, host.Width);
                    dc.DrawRectangle(Snapshot(Emails, mw, host.Height), null, new Rect(host.Right - mw, host.Y, mw, host.Height));
                }
                dc.Pop();
            }
            // The left tab area's rail: an overlay window over the rail's space.
            if (_leftShown && SideRail.IsVisible && SideRail.ActualWidth >= 1)
            {
                var rail = new Rect(SideRail.TranslatePoint(new Point(), root), new Size(SideRail.ActualWidth, SideRail.ActualHeight));
                dc.DrawRectangle(Snapshot(_sidePanel, rail.Width, rail.Height), null, rail);
            }
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    /// v's top-left w x h DIPs, as drawn on screen (WPF's own drawing: windows inside it show their background).
    static VisualBrush Snapshot(Visual v, double w, double h) => new(v)
    {
        ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w, h),
        Stretch = Stretch.Fill, TileMode = TileMode.None,
    };

    /// No picture of the tab: its icon and title in the middle of the content area, and why when it can't have one.
    void DrawCard(DrawingContext dc, Rect host, TabBase tab, string? reason, double px)
    {
        var fg = TryFindResource("Fg") as Brush ?? Brushes.Gray;
        var face = new Typeface("Segoe UI");
        const double icon = 48;
        var title = new FormattedText(tab.Title, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 18, fg, px)
            { MaxTextWidth = Math.Max(1, host.Width - 48), MaxLineCount = 2, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center };
        var why = reason != null
            ? new FormattedText(reason, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 13, fg, px)
                { MaxTextWidth = Math.Max(1, host.Width - 48), TextAlignment = TextAlignment.Center }
            : null;
        var height = icon + 16 + title.Height + (why != null ? 6 + why.Height : 0);
        var y = host.Y + (host.Height - height) / 2;
        if (tab.Icon is { } img) dc.DrawImage(img, new Rect(host.X + (host.Width - icon) / 2, y, icon, icon));
        y += icon + 16;
        dc.DrawText(title, new Point(host.X + 24, y));
        if (why == null) return;
        dc.PushOpacity(0.7);
        dc.DrawText(why, new Point(host.X + 24, y + title.Height + 6));
        dc.Pop();
    }
}
