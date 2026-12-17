using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FocusApp;

/// The email panel as an overlay (Decision 1, changed 2026-11-27): shown, it lies over the right side of
/// the content area, and the attached app window or web page under it keeps its size and place. Like the
/// sidebar (ViewWindow.Sidebar.cs) it lives in an OverlayWindow, since an attached window would hide
/// anything drawn in this one. EmailPanel itself is unchanged: it is re-hosted, and still shows or hides
/// itself (Shown, Reveal, per view); the overlay follows. It slides in from the right over 160 ms while
/// Ui.Animate; hiding is instant. Esc in it hides it; F6 moves between the sidebar, the panel and the view.
public partial class ViewWindow
{
    const double MailWidth = 320; // EmailPanel.xaml
    OverlayWindow _mail = null!;
    readonly TranslateTransform _mailSlide = new();

    void InitMailPanel()
    {
        Emails.RenderTransform = _mailSlide;
        Emails.SetResourceReference(Ui.AnimateProperty, SystemParameters.ClientAreaAnimationKey);
        _mail = new OverlayWindow(Emails, "Emails");
        _mail.PreviewKeyDown += MailKey;
        Emails.ShownChanged += () =>
        {
            Store.Log($"email panel: {(Emails.Shown ? "opened" : "closed")} ({_mailWhy})");
            PlaceMail(_mailWhy, slide: true);
            if (_sideWide) PlaceSide(); // an open sidebar stops short of it (or has its width back)
        };
        // It follows the content area: this window moved, resized, minimised or hidden, a tab strip, the rail
        // or the address bar shown, DPI.
        Host.SizeChanged += (_, _) => PlaceMail("content area resized");
        LocationChanged += (_, _) => PlaceMail("view window moved");
        IsVisibleChanged += (_, _) => PlaceMail(IsVisible ? "view window shown" : "view window hidden");
        StateChanged += (_, _) => PlaceMail($"view window {WindowState}");
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => PlaceMail("view window DPI"), DispatcherPriority.Loaded);
        _mail.DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => PlaceMail("panel DPI"), DispatcherPriority.Loaded);
        var closed = false; // Windows destroys owned windows with their owner
        _mail.Closed += (_, _) => closed = true;
        Closed += (_, _) => { _mailHide.Stop(); KeepEmailPanelOpenChanged -= MailPinChanged; if (!closed) _mail.CloseForGood(); };
        InitMailAutoHide();
    }

    // Auto-hide (MailAutoHide): a one-shot countdown, started when the panel appears or the pointer leaves it,
    // stopped when the pointer comes onto it or it hides. Nothing runs while it is hidden or pointed at.
    readonly DispatcherTimer _mailHide = new();
    long _mailFreeSince;  // Environment.TickCount64 when nothing last held it open
    bool _mailPressed;    // a mouse button went down in it, maybe still held (a drag from it)
    bool _mailByKeys;     // F6 brought the keys in; until it loses them
    // Why Emails.Shown is about to change, for debug.log (owner, build 27r: "kinda flickering sometimes"):
    // each change Focus makes goes through MailShown, logged by ShownChanged.
    const string MailWhyUnknown = "Shown set elsewhere";
    string _mailWhy = MailWhyUnknown;
    void MailShown(string why, Action change)
    {
        _mailWhy = why;
        try { change(); }
        finally { _mailWhy = MailWhyUnknown; }
    }
    static readonly HashSet<ContextMenu> OpenMenus = [];
    static bool _menusTracked;

    void InitMailAutoHide()
    {
        if (!_menusTracked)
        {
            _menusTracked = true; // every menu in the app; MailMenuOpen picks the panel's by where it was opened
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
                new RoutedEventHandler((s, _) => OpenMenus.Add((ContextMenu)s)));
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent,
                new RoutedEventHandler((s, _) => OpenMenus.Remove((ContextMenu)s)));
        }
        _mailHide.Tick += (_, _) => MailHideTick();
        KeepEmailPanelOpenChanged += MailPinChanged;
        _mail.MouseEnter += (_, _) => { if (!_mailPressed) _mailHide.Stop(); };
        _mail.MouseLeave += (_, _) => StartMailCountdown();
        _mail.PreviewMouseDown += (_, _) => _mailPressed = true;
        _mail.Deactivated += (_, _) =>
        {
            if (!_mailByKeys) return;
            _mailByKeys = false;
            if (!_mail.IsMouseOver) StartMailCountdown();
        };
        _mail.IsVisibleChanged += (_, _) =>
        {
            if (_mail.IsVisible) StartMailCountdown(); // shown by the button, a shortcut or a view switch
            else { _mailHide.Stop(); _mailPressed = _mailByKeys = false; }
        };
    }

    /// "Keep email panel open" changed on the settings page (Settings.KeepEmailPanelOpen); every view window
    /// applies it to its panel at once (MailAutoHide.OnPinChanged).
    public static event Action? KeepEmailPanelOpenChanged;
    public static void RaiseKeepEmailPanelOpenChanged() => KeepEmailPanelOpenChanged?.Invoke();

    void MailPinChanged()
    {
        switch (MailAutoHide.OnPinChanged(Settings.Current.KeepEmailPanelOpen, _mail.IsVisible))
        {
            case PinChange.StopCountdown: _mailHide.Stop(); break;
            case PinChange.StartCountdown: StartMailCountdown(); break;
        }
    }

    void StartMailCountdown()
    {
        if (!_mail.IsVisible || Settings.Current.KeepEmailPanelOpen) return;
        _mailFreeSince = Environment.TickCount64;
        _mailHide.Stop();
        _mailHide.Interval = MailAutoHide.Delay;
        _mailHide.Start();
    }

    void MailHideTick()
    {
        if (!_mail.IsVisible || !Emails.Shown || _mailByKeys) { _mailHide.Stop(); return; } // Deactivated restarts it
        if (_mailPressed && !Native.AnyButtonDown) _mailPressed = false;
        // The cursor is the final word: a missed MouseEnter mustn't hide it while the pointer is on it.
        var placed = Native.GetWindowRect(_mail.Handle, out var r);
        var pointerIn = Native.GetCursorPos(out var p) && placed
            && p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
        if (pointerIn && _mail.IsMouseOver && !_mailPressed) { _mailHide.Stop(); return; } // MouseLeave starts it again
        var pinned = Settings.Current.KeepEmailPanelOpen;
        var menu = MailMenuOpen();
        var now = Environment.TickCount64;
        var held = MailAutoHide.Holds(pointerIn, menu, _mailPressed, _mailByKeys);
        if (held) _mailFreeSince = now;
        var free = TimeSpan.FromMilliseconds(now - _mailFreeSince);
        if (MailAutoHide.ShouldHide(pinned, pointerIn, menu, _mailPressed, _mailByKeys, free))
        {
            _mailHide.Stop();
            var hadKeys = _mail.IsActive;
            MailShown($"auto-hide: nothing held it for {free.TotalSeconds:0.0} s, pointer at {p.X},{p.Y}, panel {r.Left},{r.Top}-{r.Right},{r.Bottom}{(hadKeys ? ", had the keys" : "")}",
                () => Emails.Shown = false); // as Esc does
            if (hadKeys) { Activate(); PositionActiveWindow(activate: true); } // else the keys stay where they are
            return;
        }
        if (MailAutoHide.NextCheck(pinned, held, free) is { } next) _mailHide.Interval = next; // restarts it
        else _mailHide.Stop();
    }

    /// A context menu opened from the panel (an email's, a tab's) is open.
    bool MailMenuOpen() => OpenMenus.Any(m => m.PlacementTarget is { } t && (t == Emails || t.IsDescendantOf(Emails)));

    /// Lay the panel over the content area's right side (screen pixels), or hide it. slide: it was just
    /// shown, so it slides in (while Ui.Animate).
    /// why: what asked, for debug.log when the panel's window appears or goes.
    void PlaceMail(string why, bool slide = false)
    {
        if (_mail == null) return; // before InitMailPanel
        var heldFull = HeldAppFullScreen();
        if (heldFull) _heldFullScreen = true;
        if (!IsVisible || WindowState == WindowState.Minimized || _hwnd == IntPtr.Zero || Native.IsIconic(_hwnd) || !Host.IsVisible
            || FullScreenRule.ShouldHideOverlays(heldFull) || MailSpot() is not (var left, var tl, var br))
        {
            if (_mail.IsVisible)
                Store.Log($"email panel window: hidden ({why}; " + (!Emails.Shown ? "panel closed" : !IsVisible ? "view window hidden"
                    : WindowState == WindowState.Minimized ? "minimised" : !Host.IsVisible ? "content area hidden"
                    : heldFull ? "held app full screen" : "content area has no size") + ")");
            _mail.Hide();
            SyncFullScreenWatch();
            return;
        }
        var appearing = !_mail.IsVisible;
        if (appearing) Store.Log($"email panel window: shown ({why}{(slide && Ui.GetAnimate(Emails) ? ", slides in" : "")})");
        _mail.Place(_hwnd, new Native.RECT
        {
            Left = (int)Math.Round(left), Top = (int)Math.Round(tl.Y),
            Right = (int)Math.Round(br.X), Bottom = (int)Math.Round(br.Y),
        }, ZPlace);
        if (_mail.IsTopmost) _topWatch.Start();
        if (_toast is { IsVisible: true }) PlaceToast(); // placing the panel may raise it over a toast: the toast goes back on top
        if (appearing && slide && Ui.GetAnimate(Emails))
            _mailSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(MailWidth, 0, TimeSpan.FromMilliseconds(160))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        SyncFullScreenWatch();
    }

    /// Where the panel goes on screen (pixels), worked out from the content area's current layout: its left
    /// edge, and the content area's corners. Null while it is hidden or the content area has no size.
    (double Left, Point TopLeft, Point BottomRight)? MailSpot()
    {
        if (!Emails.Shown || Host.ActualWidth < 1 || Host.ActualHeight < 1 || PresentationSource.FromVisual(Host) == null) return null;
        var tl = Host.PointToScreen(new Point(0, 0));
        var br = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
        return (br.X - Math.Min(MailWidth * (br.X - tl.X) / Host.ActualWidth, br.X - tl.X), tl, br);
    }

    /// The panel's left edge on screen, for the open sidebar to stop at: from the same layout as the sidebar's
    /// own placement, not the panel window, which may not have moved yet on this size change.
    double? MailLeft() => _mail.IsVisible && MailSpot() is (var left, _, _) ? left : null;

    /// F6 into the panel (when it's shown): keyboard focus on its first email.
    bool FocusMail()
    {
        if (!_mail.IsVisible) return false;
        _mailByKeys = true; // no auto-hide while it has the keys
        _mailHide.Stop();
        _mail.Activate();
        Dispatcher.BeginInvoke(() => Emails.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)),
            DispatcherPriority.Loaded);
        return true;
    }

    /// Esc hides the panel, F6 goes back to the view; the view's own shortcuts work from here too.
    void MailKey(object sender, KeyEventArgs e)
    {
        var bare = Keyboard.Modifiers == ModifierKeys.None;
        if (bare && e.Key == Key.F6 && FocusToast()) e.Handled = true; // on to a shown toast
        else if (bare && e.Key is Key.Escape or Key.F6)
        {
            if (e.Key == Key.Escape) MailShown("Esc", () => Emails.Shown = false);
            Activate();
            PositionActiveWindow(activate: true);
            e.Handled = true;
        }
        else if (e.Key != Key.F2) OnPreviewKeyDown(e);
    }
}
