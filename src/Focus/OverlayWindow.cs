using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;

namespace FocusApp;

/// A panel floating over a view window's content area (Decision 1, overlays): the left tab area's rail and
/// open sidebar. Attached app windows and web pages are windows of their own, above anything WPF draws in
/// the view window, so the panel needs a window too. Owned by the view window, so Windows minimises and
/// restores it with the view; placed in screen pixels by the view window, which also hides it with the
/// view. Never in the taskbar or Alt+Tab, and showing or moving it never activates it: only a click in it
/// does. See-through where nothing is drawn, so a panel can be revealed by sliding.
sealed class OverlayWindow : Window
{
    const int WM_MOUSEACTIVATE = 0x21, WM_LBUTTONDOWN = 0x201, MA_NOACTIVATE = 3;
    const long WS_SYSMENU = 0x80000;
    IntPtr _hwnd;
    bool _closing, _closed;

    public IntPtr Handle => _hwnd;
    /// Asked on a left click: true leaves activation where it is (the view or its app keeps the keys).
    public Func<bool>? ClickWithoutActivating { get; set; }

    public OverlayWindow(UIElement content, string name)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Title = name;
        AutomationProperties.SetName(this, name);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "Fg");
        Content = content;
        Theme.Track(this);
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW));
            // No system menu, so no Alt+Space; Alt+F4 is refused in OnClosing.
            var style = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_STYLE);
            Native.SetWindowLongPtr(_hwnd, Native.GWL_STYLE, new IntPtr(style & ~WS_SYSMENU));
            Native.SetTransitionsDisabled(_hwnd, true);
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        };
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            if (msg != WM_MOUSEACTIVATE || ((lParam.ToInt64() >> 16) & 0xFFFF) != WM_LBUTTONDOWN
                || ClickWithoutActivating?.Invoke() != true) return IntPtr.Zero;
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }
        catch (Exception ex)
        {
            WndProcFailures.Log("overlay", msg, ex); // never ends Focus: the click activates as usual
            handled = false;
            return IntPtr.Zero;
        }
    }

    /// Alt+F4 (or anything else) can't close it: only CloseForGood, as its view window goes. Windows
    /// destroying it along with its owner doesn't come through here.
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closing) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }

    /// Its view window is closing for real.
    public void CloseForGood()
    {
        if (_closed) return;
        _closing = true;
        Close();
    }

    public new void Hide()
    {
        if (!_closed && IsVisible) base.Hide();
    }

    /// Show it at r (screen pixels) without activating it. plan says where this window goes in the z-order
    /// (ViewWindow.ZPlace). The first call makes it owned by owner.
    public void Place(IntPtr owner, Native.RECT r, Func<IntPtr, ZPlan> plan)
    {
        if (_closed) return;
        if (_hwnd == IntPtr.Zero)
        {
            var helper = new WindowInteropHelper(this) { Owner = owner };
            _hwnd = helper.EnsureHandle(); // runs SourceInitialized
        }
        var z = plan(_hwnd);
        Put(z, r);
        if (!IsVisible) Show(); // may put it at the top of its band
        if (z.Guarded) CheckCovers(plan);
    }

    /// Where it really is now: one more try if that covers a Hands off window (Decision 18). If that fails too,
    /// it's left there.
    void CheckCovers(Func<IntPtr, ZPlan> plan)
    {
        if (plan(_hwnd) is { Covers: true } z) Put(z, null);
    }

    /// Into z's place in the z-order, and to r if given. Guarded: its view doesn't move with it.
    void Put(ZPlan z, Native.RECT? r)
    {
        const uint keep = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        var alone = z.Guarded ? Native.SWP_NOOWNERZORDER : 0;
        var go = z.Go is not (ZGo.Keep or ZGo.Unsure);
        var insert = IntPtr.Zero;
        if (go)
        {
            // Into or out of the topmost band first: going just below a window doesn't always move it there.
            // The spot below is set straight after, so it never stays at the top of the band.
            if (IsTopmost != z.Topmost)
                Native.SetWindowPos(_hwnd, z.Topmost ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST, 0, 0, 0, 0, keep | alone);
            // Top: nothing is above the held window in its band, so the top of that band is just above it.
            insert = z.Go != ZGo.Top ? z.Anchor : z.Topmost ? Native.HWND_TOPMOST : IntPtr.Zero; // zero: HWND_TOP
            if (insert == _hwnd) go = false; // already right there
        }
        var flags = Native.SWP_NOACTIVATE | alone | (r == null ? Native.SWP_NOMOVE | Native.SWP_NOSIZE : 0);
        var to = r ?? default;
        // The window to go below may have been destroyed since it was looked up: then the place still counts.
        if (!Native.SetWindowPos(_hwnd, insert, to.Left, to.Top, to.Width, to.Height, flags | (go ? 0 : Native.SWP_NOZORDER)) && go)
        {
            Native.SetWindowPos(_hwnd, IntPtr.Zero, to.Left, to.Top, to.Width, to.Height, flags | Native.SWP_NOZORDER);
            return;
        }
        // The second half of a Swap, only once Windows really did the first: Anchor (an edge blocker of this
        // thread's, in the same band) goes down below this one, so nothing goes up.
        if (z.Go == ZGo.Swap && IsTopmost == Native.IsTopmost(z.Anchor) && ZRules.RightBelow(Native.TopDown(), z.Anchor, _hwnd))
            Native.SetWindowPos(z.Anchor, _hwnd, 0, 0, 0, 0, keep | alone);
    }

    public bool IsTopmost => Native.IsTopmost(_hwnd);

    /// Out of the topmost band (its held always-on-top app is gone, or another app is in front), and just
    /// below the window in front, fg, rather than over every ordinary window. A Hands off fg can't be used, and
    /// going below fg could pass one above the view: then it goes where plan (ZWhen.Demote) says.
    public void Demote(IntPtr fg, Func<IntPtr, ZPlan> plan)
    {
        if (!IsTopmost) return;
        var z = plan(_hwnd);
        if (z.Guarded || HandsOff.WindowOrUnknown(fg))
        {
            Put(z with { Guarded = true }, null);
            CheckCovers(plan);
            return;
        }
        const uint keep = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        Native.SetWindowPos(_hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, keep);
        if (fg != IntPtr.Zero && fg != _hwnd && !Native.IsTopmost(fg))
            Native.SetWindowPos(_hwnd, fg, 0, 0, 0, 0, keep);
    }
}
