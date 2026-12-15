using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FocusApp;

/// Taskbar thumbnails and Aero Peek for view windows (docs/PLAN.md, "Taskbar previews"). DWM draws only a
/// window's own surface, and the app windows a view holds are windows of their own, so a view window's own
/// preview would be its empty content area. Instead the window says it draws its previews itself (iconic
/// bitmaps), and ViewWindow.Thumbnail.cs answers DWM's requests with a picture of the view.
static class IconicBitmaps
{
    const int DWMWA_FORCE_ICONIC_REPRESENTATION = 7, DWMWA_HAS_ICONIC_BITMAP = 10;
    public const int WM_DWMSENDICONICTHUMBNAIL = 0x0323, WM_DWMSENDICONICLIVEPREVIEWBITMAP = 0x0326;
    const uint PW_RENDERFULLCONTENT = 2;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmSetIconicThumbnail(IntPtr hwnd, IntPtr hbmp, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetIconicLivePreviewBitmap(IntPtr hwnd, IntPtr hbmp, ref Native.POINT client, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmInvalidateIconicBitmaps(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("user32.dll")] static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);
    const int DPI_AWARENESS_PER_MONITOR_AWARE = 2;
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    /// Ask DWM for thumbnail and Peek requests (WM_DWMSENDICONIC*) instead of drawing the window's own surface.
    public static void Enable(IntPtr hwnd)
    {
        var on = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_FORCE_ICONIC_REPRESENTATION, ref on, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_HAS_ICONIC_BITMAP, ref on, sizeof(int));
    }

    /// DWM asks again the next time it shows a preview (at once, if one is showing).
    public static void Invalidate(IntPtr hwnd) => DwmInvalidateIconicBitmaps(hwnd);

    public static void SetThumbnail(IntPtr hwnd, BitmapSource image) => WithHbitmap(image, h => DwmSetIconicThumbnail(hwnd, h, 0));

    /// client: where the bitmap's top-left lies, from the window's top-left (pixels).
    public static void SetLivePreview(IntPtr hwnd, BitmapSource image, Native.POINT client) =>
        WithHbitmap(image, h => DwmSetIconicLivePreviewBitmap(hwnd, h, ref client, 0));

    /// A 32 bpp premultiplied top-down DIB section of image (Pbgra32), as DWM wants; DWM copies it.
    static void WithHbitmap(BitmapSource image, Func<IntPtr, int> use)
    {
        if (image.Format != PixelFormats.Pbgra32) image = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
        int w = image.PixelWidth, h = image.PixelHeight;
        var hdr = Header(w, h);
        var hbmp = CreateDIBSection(IntPtr.Zero, ref hdr, 0, out var bits, IntPtr.Zero, 0);
        if (hbmp == IntPtr.Zero) return;
        try
        {
            image.CopyPixels(Int32Rect.Empty, bits, w * h * 4, w * 4);
            var hr = use(hbmp);
            if (hr != 0) Store.Log($"taskbar preview refused: 0x{hr:X8} ({w}x{h})");
        }
        finally { Native.DeleteObject(hbmp); }
    }

    static BITMAPINFOHEADER Header(int w, int h) => new()
    {
        biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, // negative: top-down
        biPlanes = 1, biBitCount = 32,
    };

    /// The window asked not to be captured (SetWindowDisplayAffinity: password managers, DRM video, Teams or
    /// Signal screen security). PrintWindow may still read it, so Focus must not: its preview could end up
    /// in a screen share. Unknown counts as protected.
    public static bool Protected(IntPtr hwnd) => !GetWindowDisplayAffinity(hwnd, out var a) || a != 0;

    /// Windows scales the window's drawing for it (DPI-unaware, or system-aware on a monitor of another
    /// scale): PrintWindow may then draw it into only part of the bitmap.
    public static bool Virtualized(IntPtr hwnd, uint monitorDpi) =>
        GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd)) != DPI_AWARENESS_PER_MONITOR_AWARE
        && Native.GetDpiForWindow(hwnd) != monitorDpi;

    static readonly HashSet<IntPtr> _capturing = [];
    const uint WM_NULL = 0, SMTO_BLOCK = 0x1;
    const int PingTimeoutMs = 100;

    /// Another app's window as it draws itself (PrintWindow with PW_RENDERFULLCONTENT, so Chromium, Office
    /// and other GPU-drawn windows come out too), with its window rectangle on screen. PrintWindow waits on
    /// the app, so it runs on a pool thread and is given up after timeoutMs. The app is pinged first
    /// (WM_NULL, PingTimeoutMs): one that doesn't answer is not asked to draw, since PrintWindow would hold
    /// the thread and a full-window bitmap until it does (IsHungAppWindow says so only after ~5 s). One whose
    /// last capture never came back isn't asked again until it does. Null when it can't be had.
    public static async Task<(BitmapSource Image, Native.RECT Rect)?> CaptureAsync(IntPtr hwnd, int timeoutMs)
    {
        if (Native.IsHungAppWindow(hwnd) || HandsOff.Window(hwnd)) return null; // never drawn (Decision 18)
        lock (_capturing) if (!_capturing.Add(hwnd)) return null;
        var job = Task.Run(() =>
        {
            try
            {
                if (Native.SendMessageTimeout(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG | SMTO_BLOCK,
                        PingTimeoutMs, out _) == IntPtr.Zero) return null; // busy or hung: keep the last picture
                return Capture(hwnd);
            }
            catch (Exception ex) { Store.Log($"taskbar preview capture failed: {ex.Message}"); return null; }
            finally { lock (_capturing) _capturing.Remove(hwnd); }
        });
        return await Task.WhenAny(job, Task.Delay(timeoutMs)).ConfigureAwait(false) == job ? job.Result : null;
    }

    static (BitmapSource, Native.RECT)? Capture(IntPtr hwnd)
    {
        if (!Native.GetWindowRect(hwnd, out var r) || r.Width <= 0 || r.Height <= 0) return null;
        int w = r.Width, h = r.Height;
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        var hdr = Header(w, h);
        var hbmp = CreateDIBSection(dc, ref hdr, 0, out var bits, IntPtr.Zero, 0);
        if (hbmp == IntPtr.Zero) { DeleteDC(dc); return null; }
        var old = SelectObject(dc, hbmp);
        try
        {
            unsafe { new Span<uint>((void*)bits, w * h).Fill(Untouched); }
            if (!PrintWindow(hwnd, dc, PW_RENDERFULLCONTENT)) return null;
            GdiFlush();
            if (Blank(bits, w, h)) return null; // a hidden window, or one that didn't draw: keep the last good one
            // A partial drawing (the frame drawn, a D3D or video client not): what it left out shows black,
            // as before the sentinel fill, not the sentinel's colour.
            unsafe { new Span<uint>((void*)bits, w * h).Replace(Untouched, 0u); }
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, bits, w * h * 4, w * 4);
            image.Freeze();
            return (image, r);
        }
        finally
        {
            SelectObject(dc, old);
            Native.DeleteObject(hbmp);
            DeleteDC(dc);
        }
    }

    /// What the bitmap holds before PrintWindow: a pixel no window draws (alpha 1 over an odd colour).
    const uint Untouched = 0x01FE01FD;

    /// PrintWindow drew nothing: every sampled pixel is still Untouched, or fully zero, alpha too (what a
    /// hidden or cloaked window gives). Black drawn by the app (a dark terminal, video) has alpha set, or
    /// some sample that isn't black, so it counts as a picture.
    static bool Blank(IntPtr bits, int w, int h)
    {
        int stepX = Math.Max(1, w / 64), stepY = Math.Max(1, h / 64);
        bool untouched = true, zero = true;
        for (var y = 0; y < h; y += stepY)
            for (var x = 0; x < w; x += stepX)
            {
                var px = (uint)Marshal.ReadInt32(bits, (y * w + x) * 4);
                untouched &= px == Untouched;
                zero &= px == 0;
                if (!untouched && !zero) return false;
            }
        return true;
    }
}
