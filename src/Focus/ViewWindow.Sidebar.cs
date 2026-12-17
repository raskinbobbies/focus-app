using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace FocusApp;

/// The left tab area as an overlay (Decision 1, changed 2026-11-27 and 2026-11-28). At rest it is a 44 px
/// icon rail, and the content area is inset by just that; hovering it changes nothing. The chevron at its
/// top expands it to its full width over the content area, without resizing the app window or page there,
/// and it stays so (each view remembers it: Settings.SidebarExpanded) until the collapse chevron, shown in
/// the same spot while the pointer is over it, takes it back to the rail. A tab dragged over the rail opens
/// it for the drop, and it closes shortly after the mouse leaves. F6 opens it with keyboard focus in it;
/// Esc, F6 again, or focus going elsewhere closes it again unless it was expanded. The rail and the open
/// sidebar are one TabBar in one OverlayWindow that only changes width: an attached app window would hide
/// anything drawn in this window. Clicks, Ctrl/Shift+click picks, drags and the tab menu work in both.
public partial class ViewWindow
{
    const double RailWidth = 44;
    const int CloseDelayMs = 350;
    SidePanel _sidePanel = null!;
    OverlayWindow _side = null!;
    bool _sideOpen;   // open, or opening
    bool _sideWide;   // the overlay window has the open width (also while it slides closed)
    bool _sideByKeys; // opened with F6: it closes on Esc or when focus leaves, not when the mouse does
    bool _sidePinned; // expanded with its button (this view's Settings.SidebarExpanded): only that button closes it
    bool _tabDrag;    // a tab drag is under way (ViewWindow.TabDrag.cs): the sidebar stays as it is
    long _sideSince;  // when the cursor went out of a sidebar a drag opened; 0: not counting
    bool _heldFullScreen;
    readonly DispatcherTimer _sideTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly DispatcherTimer _fullScreenWatch = new() { Interval = TimeSpan.FromMilliseconds(350) };

    static double SideWidth => Math.Clamp(Settings.Current.SidebarWidth, 200, 400);

    void InitSidebar()
    {
        _left.Rail = true;
        _sidePanel = new SidePanel(_left);
        _side = new OverlayWindow(_sidePanel, "Side tabs");
        _sidePanel.ToggleClicked += () => SetSidePinned(!_sidePinned);
        // The open width follows the cursor (not the grip's own deltas: the grip moves only once the window has).
        _sidePanel.GripDragged += () =>
        {
            if (RailOnScreen() is not (var tl, _, var px) || !Native.GetCursorPos(out var p)) return;
            Settings.Current.SidebarWidth = Math.Clamp((p.X - tl.X) / px, 200, 400);
            PlaceSide();
        };
        _sidePanel.GripReleased += () =>
        {
            Settings.Current.Save();
            // Popped-out views share the width: one that is open takes it now.
            foreach (var w in Application.Current.Windows.OfType<ViewWindow>()) if (w != this) w.PlaceSide();
        };
        _sideTimer.Tick += (_, _) => SideTick();
        _topWatch.Tick += (_, _) => CheckTopmost();
        _fullScreenWatch.Tick += (_, _) => CheckHeldFullScreen();
        _side.PreviewKeyDown += SideKey;
        _side.Deactivated += (_, _) => { if (_sideByKeys) LeaveSide(giveBack: false); };
        // A left click in the sidebar leaves the keys where they are while this view is in front: an app tab
        // takes the foreground as it is shown, and a web or closed tab needs this window to have them (so the
        // overlay isn't activated only for this window to take them back). Right-clicks (menus) and clicks
        // while another app is in front activate it as usual.
        // Only a plain click, which just shows a tab: Ctrl or Shift+click picks, and then the selection's
        // keys (Shift+F10, Esc) must come here.
        _side.ClickWithoutActivating = () => !_sideByKeys && !Native.CtrlOrShiftDown && ViewInFront();
        _left.Activated += _ =>
        {
            if (!_sideByKeys && _active is not WindowTab && !IsActive && (_side.IsActive || ViewInFront())) Activate();
        };
        // It follows this window: moved, resized, minimised (Windows hides owned windows), hidden, DPI.
        LocationChanged += (_, _) => PlaceSide();
        SizeChanged += (_, _) => PlaceSide();
        SideRail.SizeChanged += (_, _) => PlaceSide();
        IsVisibleChanged += (_, _) => PlaceSide();
        StateChanged += (_, _) => PlaceSide();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceSide, DispatcherPriority.Loaded);
        _side.DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceSide, DispatcherPriority.Loaded);
        // An app window of this view came to the front over it.
        _views.ForegroundChanged += RaiseSide;
        ViewOverlay.ShellFullScreen += OnShellFullScreen;
        // Windows destroys owned windows with their owner, so it may be closed already.
        var sideClosed = false;
        _side.Closed += (_, _) => sideClosed = true;
        Closed += (_, _) =>
        {
            _views.ForegroundChanged -= RaiseSide;
            ViewOverlay.ShellFullScreen -= OnShellFullScreen;
            _fullScreenWatch.Stop();
            _sideTimer.Stop();
            _topWatch.Stop();
            if (!sideClosed) _side.CloseForGood();
        };
    }

    /// Lay the overlay over the rail's space (closed) or from there over the content area (open), in screen
    /// pixels; hide it when the left area is empty or this window is off screen.
    void PlaceSide()
    {
        if (_side == null) return; // before InitSidebar
        var heldFull = HeldAppFullScreen();
        if (heldFull) _heldFullScreen = true;
        if (!_leftShown || !IsVisible || WindowState == WindowState.Minimized || _hwnd == IntPtr.Zero || Native.IsIconic(_hwnd)
            || !SideRail.IsVisible || FullScreenRule.ShouldHideOverlays(heldFull) || RailOnScreen() is not (var tl, var br, var px))
        {
            if (_sideOpen || _sideWide) Shut();
            _side.Hide();
            SyncFullScreenWatch();
            return;
        }
        if (_sidePinned && !_sideOpen) Widen(); // expanded, back on screen (restored, a tab in the area again)
        var w = _sideWide ? SideWidth * px : br.X - tl.X;
        if (_sideWide && MailLeft() is { } mailLeft) w = Math.Max(br.X - tl.X, Math.Min(w, mailLeft - tl.X));
        _side.Place(_hwnd, new Native.RECT
        {
            Left = (int)Math.Round(tl.X), Top = (int)Math.Round(tl.Y),
            Right = (int)Math.Round(tl.X + w), Bottom = (int)Math.Round(br.Y),
        }, ZPlace);
        if (_side.IsTopmost) _topWatch.Start();
        SyncFullScreenWatch();
    }

    /// The rail's space on screen (pixels), and device pixels per DIP; null while it has no size.
    (Point TopLeft, Point BottomRight, double Px)? RailOnScreen()
    {
        if (SideRail.ActualWidth < 1 || SideRail.ActualHeight < 1 || PresentationSource.FromVisual(SideRail) == null) return null;
        var tl = SideRail.PointToScreen(new Point(0, 0));
        var br = SideRail.PointToScreen(new Point(SideRail.ActualWidth, SideRail.ActualHeight));
        return (tl, br, (br.X - tl.X) / SideRail.ActualWidth);
    }

    /// The sidebar and email panel back on top of this view's app window, which came to the front (a tab
    /// was shown, or clicked).
    void RaiseSide(IntPtr fg)
    {
        _zAt = 0; // the z-order changed: look again
        if (fg != IntPtr.Zero) _lookOnce.Reset(); // the foreground changed (zero: a layout, or a wheel raise)
        CheckHeldFullScreen();
        if (!FullScreenRule.ShouldHideOverlays(_heldFullScreen) && ViewOnTop())
        {
            if (_side.IsVisible) PlaceSide();
            if (_mail.IsVisible)
            {
                // Activating a held app puts it over the panel until this re-raise: logged, as a possible flicker.
                var top = fg != IntPtr.Zero ? fg : (_active as WindowTab)?.Hwnd ?? IntPtr.Zero; // zero: a tab was shown
                if (top != IntPtr.Zero && Above(top, _mail.Handle))
                    Store.Log($"email panel: {(HandsOff.WindowOrUnknown(top) ? "a Hands off app" : $"{Native.GetClass(top)} {top}")} came over it; raised again");
                PlaceMail("foreground changed");
            }
            if (_toast is { IsVisible: true }) PlaceToast(); // last: a toast stays over the panels
        }
        CheckTopmost();
    }

    void OnShellFullScreen() => Dispatcher.BeginInvoke(CheckHeldFullScreen, DispatcherPriority.Background);

    /// Whether a held app window is currently full-screen on its monitor.
    bool IsHeldWindowFullScreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || HandsOff.WindowOrUnknown(hwnd)) return false;
        if (!Native.IsWindow(hwnd)) return false;
        var isVisible = Native.IsWindowVisible(hwnd);
        var isIconic = Native.IsIconic(hwnd);
        var isZoomed = Native.IsZoomed(hwnd);
        if (!isVisible || isIconic || isZoomed)
            return FullScreenRule.IsHeldFullScreen(true, isVisible, isIconic, isZoomed, false, false, false);
        var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONULL);
        if (mon == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var r)) return false;
        var m = Native.MonitorInfo(mon).rcMonitor;
        var coversMonitor = FullScreenRule.CoversMonitor(r.Left, r.Top, r.Right, r.Bottom, m.Left, m.Top, m.Right, m.Bottom);
        if (!coversMonitor) return false;
        var style = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE);
        var hasCaption = (style & Native.WS_CAPTION) == Native.WS_CAPTION;
        return FullScreenRule.IsHeldFullScreen(
            isHeldWindow: true,
            isVisible: isVisible,
            isIconic: isIconic,
            isZoomed: isZoomed,
            coversMonitor: coversMonitor,
            hasCaption: hasCaption,
            shellSaysFull: hasCaption && ViewOverlay.ShellSaysFull());
    }

    /// True if any live, non-released, non-popped-out held app window currently shown in this view
    /// (or currently in the foreground) has gone full-screen.
    bool HeldAppFullScreen()
    {
        if (_ws == null) return false;
        var fg = Native.GetForegroundWindow();
        var checkedFg = false;
        foreach (var w in ShownWindowsHere())
        {
            if (w.Released || w.PoppedOut) continue;
            if (w.Hwnd == fg) checkedFg = true;
            if (IsHeldWindowFullScreen(w.Hwnd)) return true;
        }
        if (!checkedFg && fg != IntPtr.Zero)
        {
            foreach (var t in _ws.Tabs)
            {
                if (t is WindowTab { Released: false, PoppedOut: false } w && w.Hwnd == fg)
                    return IsHeldWindowFullScreen(w.Hwnd);
            }
        }
        return false;
    }

    /// Hide _side and _mail while a held app in this view is full-screen; restore them (and settle the
    /// active tab back into its pane) once it leaves full-screen.
    void CheckHeldFullScreen()
    {
        if (_closed || _side == null || _mail == null) return;
        var full = IsVisible && WindowState != WindowState.Minimized && _hwnd != IntPtr.Zero && !Native.IsIconic(_hwnd) && HeldAppFullScreen();
        var wasFull = _heldFullScreen;
        _heldFullScreen = full;
        if (FullScreenRule.ShouldHideOverlays(full))
        {
            if (_sideOpen || _sideWide) Shut();
            if (_side.IsVisible) _side.Hide();
            if (_mail.IsVisible)
            {
                Store.Log("email panel window: hidden (held app full screen)");
                _mail.Hide();
            }
        }
        else if (wasFull)
        {
            PlaceSide();
            PlaceMail("left full screen");
            if (_active is WindowTab { Released: false, PoppedOut: false } activeWin && !IsHeldWindowFullScreen(activeWin.Hwnd))
                PositionActiveWindow();
        }
        SyncFullScreenWatch();
    }

    /// Runs the lightweight full-screen watcher only while this view is visible, in front, and has an overlay
    /// (or is currently hiding overlays for a full-screen held app).
    void SyncFullScreenWatch()
    {
        var run = !_closed && IsVisible && WindowState != WindowState.Minimized
            && (_leftShown || Emails.Shown || _heldFullScreen) && ViewInFront();
        if (run)
        {
            if (!_fullScreenWatch.IsEnabled) _fullScreenWatch.Start();
        }
        else if (_fullScreenWatch.IsEnabled)
        {
            _fullScreenWatch.Stop();
        }
    }

    /// An overlay is topmost only while this view is in front and its highest held window is an
    /// always-on-top app that still shows; otherwise it leaves the topmost band, below the window in
    /// front. Checked on a foreground change, a tab shown (RaiseSide), a view switch, and every 500 ms while
    /// an overlay is topmost (the held app may quit, hide or minimise with no foreground change).
    void CheckTopmost()
    {
        if (_side == null || _mail == null || _toast == null) return; // before all overlays exist
        if (_side.IsTopmost || _mail.IsTopmost || _toast.IsTopmost)
        {
            _zAt = 0;
            if (!ViewOnTop())
            {
                var fg = Native.GetForegroundWindow();
                _side.Demote(fg, ZDemote);
                _mail.Demote(fg, ZDemote);
                _toast.Demote(fg, ZDemote);
            }
            else if (ZFind(_side.Handle, ZWhen.OnTop) is { Topmost: false, Go: not ZGo.Unsure })
            {
                // In front: back just above the held windows (Place leaves the band); a hidden one just leaves it.
                if (_side.IsVisible) PlaceSide(); else _side.Demote(IntPtr.Zero, ZDemote);
                if (_mail.IsVisible) PlaceMail("topmost check"); else _mail.Demote(IntPtr.Zero, ZDemote);
                if (_toast.IsVisible) PlaceToast(); else _toast.Demote(IntPtr.Zero, ZDemote);
            }
        }
        _topWatch.IsEnabled = _side.IsTopmost || _mail.IsTopmost || _toast.IsTopmost;
    }

    readonly DispatcherTimer _topWatch = new() { Interval = TimeSpan.FromMilliseconds(500) };

    /// a lies above b in the z-order (both top-level windows).
    static bool Above(IntPtr a, IntPtr b)
    {
        // One EnumWindows list: neither window, nor any between them, is asked (Decision 18).
        return TabShowRules.Above(Native.TopDown(), a, b);
    }

    /// This view is in front: the foreground window is this window, one of its overlays or one of its
    /// attached app windows. Not their dialogs or Settings (owned by this window too): an overlay raised
    /// then would cover them.
    bool ViewInFront()
    {
        var fg = Native.GetForegroundWindow();
        return fg != IntPtr.Zero
            && (fg == _hwnd || IsOverlay(fg) || _ws?.Tabs.Any(t => t is WindowTab w && w.Hwnd == fg) == true);
    }

    /// Where the overlays go (RaiseSide, CheckTopmost, ZPlace): the view is in front, or a wheel switch raised it
    /// over the app in front without the keyboard (RaisedOverForeground). Clicks still go by ViewInFront: there
    /// a click must take the keyboard.
    bool ViewOnTop() => ViewInFront() || RaisedOverForeground();

    bool IsOverlay(IntPtr h) => h == _side.Handle || h == _mail.Handle || _toast != null && h == _toast.Handle;

    /// Where an overlay goes in the z-order while this view is in front: just above the topmost of this
    /// window and its shown app windows, so a window it doesn't hold (Settings, an app's Find dialog,
    /// both owned too) that lies over them stays over the overlay. In the topmost band while that window is
    /// an always-on-top app (else it would cover the overlay). Its place is kept otherwise. The
    /// result is kept for ZCacheMs, so moves, resizes and grip drags don't repeat the look on every step; a
    /// foreground change or a tab shown (RaiseSide) looks again. Not kept with a Hands off window above the
    /// view: ZRules.Overlay then also goes by where the overlay (x) is.
    ZPlan ZPlace(IntPtr x)
    {
        var now = Environment.TickCount64;
        if (_zAt != 0 && now - _zAt < ZCacheMs) return _z;
        _z = ZFind(x, ViewOnTop() ? ZWhen.OnTop : ZWhen.Behind);
        _zAt = _z.Guarded ? 0 : now;
        return _z;
    }

    const int ZCacheMs = 250;
    long _zAt;
    ZPlan _z;

    ZPlan ZDemote(IntPtr x) => ZFind(x, ZWhen.Demote);

    ZPlan ZFind(IntPtr x, ZWhen when)
    {
        var blockers = _edges.Shown.ToHashSet(); // just above the shown app: the overlays go over them too
        // Not a popped-out window (Decision 19): it is a window of its own, which may lie over the overlays.
        var tabs = (_ws?.Tabs ?? []).OfType<WindowTab>().Where(t => !t.PoppedOut).ToList();
        // One list, each window in it checked against the Hands off list before anything is asked of it.
        var order = HandsOff.TopDown(_hwnd, IntPtr.Zero, HeldPids());
        var plan = ZRules.Overlay(order, _hwnd, x, when, h => h == _hwnd || blockers.Contains(h)
            || tabs.Exists(t => t.Hwnd == h) && Native.IsWindowVisible(h) && !Native.IsIconic(h), blockers.Contains, Native.IsTopmost);
        if (plan.Go == ZGo.Unsure) LookAgainOnce();
        return plan;
    }

    /// A sidebar a tab drag opened closes once the cursor has been away from it for CloseDelayMs. Nothing
    /// changes while a menu, drag or press has the mouse, or the tab drag is still under way.
    void SideTick()
    {
        if (!_sideOpen || _sidePinned || _sideByKeys) { _sideSince = 0; _sideTimer.Stop(); return; }
        var now = Environment.TickCount64;
        if (CursorOverSide() || _tabDrag || Mouse.Captured != null) { _sideSince = 0; return; }
        if (_sideSince == 0) _sideSince = now;
        if (now - _sideSince >= CloseDelayMs) CloseSide();
    }

    /// The sidebar itself is under the cursor: not another window over it, nor its see-through part.
    bool CursorOverSide() =>
        _side.IsVisible && Native.GetCursorPos(out var p) && Native.WindowFromPoint(p) == _side.Handle;

    /// A tab dragged over the rail opens it, so it can be dropped between the open rows.
    void DragOverSide()
    {
        if (!_sideOpen && _side.IsVisible && CursorOverSide()) OpenSide(byKeys: false);
    }

    void OpenSide(bool byKeys)
    {
        _sideByKeys = byKeys;
        _sideSince = 0;
        // Only a drag's opening closes as the mouse leaves; with the keys or the button the mouse plays no part.
        if (byKeys || _sidePinned) _sideTimer.Stop();
        else _sideTimer.Start();
        if (_sideOpen) return;
        _sideOpen = true;
        _left.Rail = false;
        if (!_sideWide) _sidePanel.Set(RailWidth / SideWidth); // the rail's part, before the window widens
        _sideWide = true;
        _sidePanel.GripShown = true;
        PlaceSide();
        _sidePanel.Reveal(1, opening: true);
    }

    /// The open width at once, no slide (PlaceSide lays the window out).
    void Widen()
    {
        _sideOpen = _sideWide = true;
        _left.Rail = false;
        _sidePanel.GripShown = true;
        _sidePanel.Set(1);
    }

    /// The expand / collapse button: expanded stays open until collapsed again, and the view remembers it.
    /// Collapsed with the keys (Tab to it, Enter), they go back to this window and its tab.
    void SetSidePinned(bool on)
    {
        if (_ws is { } ws)
        {
            Settings.Current.SidebarExpanded[ws.Id] = on;
            Settings.Current.Save();
        }
        _sidePinned = _sidePanel.Expanded = on;
        if (on) OpenSide(byKeys: _sideByKeys); // it may be open already (F6, a drag): it just stays now
        else CloseSide(giveBack: _sideByKeys);
    }

    /// The shown view's expanded or collapsed state, at once (a view switch, or this window's first view).
    void ApplySidePinned()
    {
        if (_side == null) return; // before InitSidebar
        _sidePinned = _sidePanel.Expanded = _ws != null && Settings.Current.SidebarExpanded.GetValueOrDefault(_ws.Id);
        if (_sideOpen && !_sidePinned && !_sideByKeys) Shut();
        PlaceSide(); // widens an expanded one
    }

    /// The keys leave the sidebar (Esc, F6, focus elsewhere): it closes, unless expanded with its button,
    /// when it only gives them back. give back: this window and its tab get them again.
    void LeaveSide(bool giveBack)
    {
        if (!_sidePinned) { CloseSide(giveBack); return; }
        _sideByKeys = false;
        if (giveBack && _side.IsActive) { Activate(); PositionActiveWindow(activate: true); }
    }

    /// Slide back to the rail. give back: it had the keys (Esc, F6): this window and its tab get them again.
    void CloseSide(bool giveBack = false)
    {
        if (!_sideOpen) return;
        _sideOpen = _sideByKeys = false;
        _sideSince = 0;
        _sideTimer.Stop();
        if (giveBack && _side.IsActive) { Activate(); PositionActiveWindow(activate: true); }
        _sidePanel.GripShown = false;
        _sidePanel.Reveal(RailWidth / SideWidth, opening: false, () =>
        {
            if (_sideOpen) return; // opened again meanwhile
            Shut();
            PlaceSide();
        });
    }

    /// The rail at once, no slide.
    void Shut()
    {
        _sideOpen = _sideByKeys = _sideWide = false;
        _sideSince = 0;
        _sidePanel.GripShown = false;
        _sidePanel.Set(1);
        _left.Rail = true;
    }

    /// F6 from the view's chrome: into the sidebar (opened), or back out of it.
    bool ToggleSideKeys()
    {
        if (!_leftShown || !_side.IsVisible) return false;
        if (_sideOpen && _side.IsActive) { LeaveSide(giveBack: true); return true; }
        OpenSide(byKeys: true);
        _side.Activate();
        _left.FocusList();
        return true;
    }

    /// Keys in the sidebar: Esc closes it unless expanded (and clears a multi-select), F6 goes on to the email
    /// panel or back; the view's own shortcuts (Ctrl+T, Ctrl+W, Ctrl+Tab) work from here too.
    void SideKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_picked.Count > 0) ClearPicks();
            LeaveSide(giveBack: true);
            e.Handled = true;
        }
        else if (e.Key == Key.F6 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!FocusMail() && !FocusToast()) LeaveSide(giveBack: true); // on to the email panel or a toast (this closes as focus leaves), or back
            e.Handled = true;
        }
        else if (e.Key != Key.F2) OnPreviewKeyDown(e);
    }
}
