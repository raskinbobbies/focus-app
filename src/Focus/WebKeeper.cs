using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FocusApp;

/// The hidden window every web page is born in. The WPF WebView2 remembers the window it was first
/// initialised in and disposes itself when that window closes, even after it moved to another one. So
/// pages start here, in a window that lives until Focus ends, and then move into a view's window, which
/// they can leave again later with no reload. Since this window outlives the views, whoever closes a
/// page (a tab, a view, its window, Quit) must Dispose it.
public sealed class WebKeeper : Window
{
    readonly Grid _root = new();

    public WebKeeper()
    {
        Title = "Focus web pages";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // Somewhere off-screen until OnSourceInitialized places it next to the primary monitor.
        Width = 400;
        Height = 300;
        Left = SystemParameters.VirtualScreenLeft - 10000;
        Top = SystemParameters.VirtualScreenTop - 10000;
        Content = _root;
        Theme.Changed += SchemeAll;
    }

    // Every page started here that may still be open. They all share one profile, so the colour scheme is set on it
    // through any one that is alive.
    readonly List<WeakReference<CoreWebView2>> _cores = new();

    /// Settings → Appearance for web pages (prefers-color-scheme). Held apps keep their own themes.
    static bool Scheme(CoreWebView2 core)
    {
        try
        {
            core.Profile.PreferredColorScheme = Theme.Web switch
            {
                WebScheme.Light => CoreWebView2PreferredColorScheme.Light,
                WebScheme.Dark => CoreWebView2PreferredColorScheme.Dark,
                _ => CoreWebView2PreferredColorScheme.Auto,
            };
            return true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or COMException)
        {
            return false; // closed, or its browser process is gone
        }
    }

    void SchemeAll()
    {
        _cores.RemoveAll(w => !w.TryGetTarget(out var c) || !Scheme(c));
    }

    const int W = 400, H = 300, Gap = 50;

    /// Just outside the primary monitor (physical pixels), on a side no other monitor is nearer to, so
    /// Windows counts the keeper (and the DPI pages start with) on the primary monitor.
    static (int X, int Y) OffScreenBesidePrimary()
    {
        var monitors = new List<RECT>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr _, IntPtr _, ref RECT r, IntPtr _) => { monitors.Add(r); return true; }, IntPtr.Zero);
        var primary = monitors.FirstOrDefault(m => m.Left == 0 && m.Top == 0);
        if (primary.Right == 0) return (-32000, -32000);
        var others = monitors.Where(m => !(m.Left == 0 && m.Top == 0)).ToList();
        (int X, int Y)[] sides =
        [
            (primary.Left, primary.Top - H - Gap),     // above
            (primary.Left, primary.Bottom + Gap),      // below
            (primary.Left - W - Gap, primary.Top),     // left
            (primary.Right + Gap, primary.Top),        // right
        ];
        foreach (var (x, y) in sides)
            if (others.All(m => Distance(m, x, y) > Gap + 1)) return (x, y);
        return sides[0];
    }

    // Distance from monitor m to the keeper rect at (x, y).
    static double Distance(RECT m, int x, int y)
    {
        var dx = Math.Max(0, Math.Max(m.Left - (x + W), x - m.Right));
        var dy = Math.Max(0, Math.Max(m.Top - (y + H), y - m.Bottom));
        return Math.Sqrt((double)dx * dx + (double)dy * dy);
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Never in Alt+Tab, never activated, even in the moment it is shown.
        const long WS_EX_NOACTIVATE = 0x08000000;
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
        var (x, y) = OffScreenBesidePrimary();
        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, W, H, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// Make the window real. A WebView2 initialised in a window that was never shown hangs, so it is
    /// shown once (off-screen) and hidden straight away.
    public void Prepare()
    {
        Show();
        Hide();
    }

    /// Initialise a new page here and take it out again, ready for a view window's Host.
    /// False if the page is no longer wanted (its tab or window closed and disposed it meanwhile), or
    /// failed to start (logged; the caller drops it so the next show tries again).
    public async Task<bool> Init(WebView2 view, CoreWebView2Environment env, Func<bool> wanted)
    {
        if (!wanted()) return false; // closed while the environment was starting: already disposed
        _root.Children.Add(view);
        try { await view.EnsureCoreWebView2Async(env); }
        catch (Exception ex)
        {
            if (wanted()) Store.Log($"web page failed to start: {ex.Message}"); // else disposed mid-way: expected
            return false;
        }
        finally { if (view.Parent == _root) _root.Children.Remove(view); }
        if (!wanted() || view.CoreWebView2 is not { } core) return false;
        _cores.RemoveAll(w => !w.TryGetTarget(out _)); // pages closed since
        if (Scheme(core)) _cores.Add(new(core));
        return true;
    }
}
