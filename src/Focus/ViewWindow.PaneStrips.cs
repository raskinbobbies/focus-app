using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;

namespace FocusApp;

/// Pane strips (fractal PR 4a). With Split panes on and two or more panes, each pane gets its own top tab strip with
/// a ⋯ menu (Split right, Split down, Close pane), and the view's Top, Left and Bottom areas are hidden (they stay bound,
/// so every existing pick, close and neighbour path still runs through them). Clicking a pane's tab, strip or body
/// focuses it; the focused pane's strip has an accent edge. With the setting off, or one pane, nothing here shows.
partial class ViewWindow
{
    sealed record PaneStrip(Border Frame, TabBar Bar, Border Body, TextBlock Hint, Button More);

    readonly Dictionary<Guid, PaneStrip> _strips = new();
    // Set while the strips' selection follows the panes: their own selection change is not a click.
    bool _syncingStrips;
    // A stale strip listed again: a few lines a minute at most.
    readonly LogLimit _staleLog = new(3, 60_000);
    // The focused pane's body inside the content area: web pages and a closed tab's pane go there (none with one pane).
    Thickness _contentMargin;

    void InitPaneStrips()
    {
        Host.SizeChanged += (_, _) => LayoutPaneStrips();
        DpiChanged += (_, _) => LayoutPaneStrips();
        // A click into an unfocused pane's app window focuses that pane. Only Focus's own model is read.
        void Front(IntPtr fg) => Dispatcher.BeginInvoke(() => ForegroundToPane(fg));
        _views.ForegroundChanged += Front;
        // Split panes turned on or off during Show all windows: the strips follow when it ends.
        void AllChanged() { if (!_views.ShowingAll) BuildPanes(); }
        _views.ShowingAllChanged += AllChanged;
        Closed += (_, _) => { _views.ForegroundChanged -= Front; _views.ShowingAllChanged -= AllChanged; };
    }

    /// The strips follow the shown tree: one per pane while the view is split, none otherwise.
    /// place false: SwitchTo immediately calls FlushChromeLayout and Select, so skip premature placement here.
    void BuildPanes(bool place = true)
    {
        HashSet<Guid> panes = _ws != null && ShownLayout() is Split s ? SplitTree.Panes(s).Select(p => p.Id).ToHashSet() : [];
        if (panes.Count == 0 && _strips.Count == 0) return; // one pane, before and after: today's view, untouched
        foreach (var id in _strips.Keys.Where(id => !panes.Contains(id)).ToList())
        {
            _strips[id].Bar.Workspace = null;
            PaneLayer.Children.Remove(_strips[id].Frame);
            _strips.Remove(id);
        }
        foreach (var id in panes)
        {
            if (!_strips.TryGetValue(id, out var strip)) _strips[id] = strip = NewStrip(id);
            _syncingStrips = true;
            try { if (strip.Bar.Workspace != _ws) strip.Bar.Workspace = _ws; else strip.Bar.Refilter(); }
            finally { _syncingStrips = false; }
        }
        PaneLayer.Visibility = panes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAreas();
        if (panes.Count == 0) SetContentMargin(default); // back to one pane: pages and the closed pane fill the content area
        // An unfocused pane with tabs and no shown tab (after a restart: PaneShown isn't saved) shows its first one.
        if (_ws is { } ws && ShownLayout() is Split layout)
            ShownRules.FillUnshown(layout, ws.FocusedPane, ws.PaneShown, ws.Tabs, t => t.PaneId,
                t => !IsPopped(t) && t is not WindowTab { Released: true });
        SyncPaneStrips();
        if (place) PositionActiveWindow();
    }

    PaneStrip NewStrip(Guid id)
    {
        var bar = new TabBar(TabArea.Top, t => ShownRules.PaneOf(ShownLayout(), t.PaneId) == id);
        WireList(bar); // as every tab list: a tab of another pane focuses its pane first (Activate)
        bar.DragHost = this; // drag tabs (or the selection) onto another pane: ViewWindow.PaneDrag.cs
        bar.BackAsked += () => _views.GoBack();
        bar.ForwardAsked += () => _views.GoForward();
        bar.EmptyClicked += () => FocusPane(id);
        var more = new Button
        {
            Style = (Style)FindResource("IconBtn"), Content = "", Width = 28, Height = 28,
            Margin = new Thickness(2, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Add, split, or close this pane",
        };
        more.Click += (_, _) => PaneMenu(id, more);
        var top = new DockPanel { Height = PaneRules.StripDip - 2 };
        top.SetResourceReference(Panel.BackgroundProperty, "Surface");
        DockPanel.SetDock(more, Dock.Right);
        top.Children.Add(more);
        top.Children.Add(bar);
        var hint = new TextBlock
        {
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var body = new Border { Background = Brushes.Transparent, Child = hint };
        body.MouseLeftButtonDown += (_, _) => FocusPane(id);
        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        dock.Children.Add(body);
        // The 2 DIP top edge is part of the strip's StripDip: accent on the focused pane.
        var frame = new Border { Child = dock, BorderThickness = new Thickness(0, 2, 0, 0) };
        PaneLayer.Children.Add(frame);
        return new PaneStrip(frame, bar, body, hint, more);
    }

    /// The overview landed on pane (fractal PR 9b): it is focused, if this view is still shown with it.
    internal void LandOnPane(Guid pane) { if (SplitTree.Contains(ShownLayout(), pane)) FocusPane(pane); }

    /// Pane becomes the focused pane (PaneRules.Focus) and shows show, or the tab it was showing. The pane left keeps
    /// its tab on screen; a window no pane shows any more is hidden.
    void FocusPane(Guid pane, TabBase? show = null)
    {
        if (_ws is not { } ws || ShownLayout() is not Split layout) return;
        var before = ShownRules.ShownTabs(ws).ToList();
        var (focused, next) = PaneRules.Focus(layout, ws.FocusedPane, _active, ws.PaneShown, pane);
        ws.FocusedPane = focused;
        var target = show ?? next;
        if (target != null && target != _active) Select(target, cause: "pane focused");
        else if (target == null) ShowNothing();
        foreach (var w in before.OfType<WindowTab>().Where(w => !w.PoppedOut && !ShownHere(w))) HideWindow(w);
        SyncPaneStrips();
        PositionActiveWindow();
    }

    /// The focused pane shows nothing (its pane was focused empty, or Undo gave it back empty).
    void ShowNothing()
    {
        if (_ws is not { } ws || _active == null) return;
        if (_active is WebTab { View: { } page }) page.Visibility = Visibility.Collapsed;
        _active = null;
        ws.ActiveTab = null;
        foreach (var bar in Bars) bar.Select(null);
        SyncEmailSelection();
        SyncGlobalPinVisuals();
        AddressBar.Visibility = Visibility.Collapsed;
        UpdateEmpty();
    }

    /// The window in front is shown in an unfocused pane here, or is an admin window sitting in an unfocused empty
    /// pane (StripRules.FrontPane): that pane is focused and shows it. Only Focus's own tabs are read: no call on the window.
    void ForegroundToPane(IntPtr fg)
    {
        if (_ws is not { } ws || _strips.Count == 0 || fg == IntPtr.Zero) return;
        var tab = ws.Tabs.OfType<WindowTab>().FirstOrDefault(t => t.Hwnd == fg && !t.Released && !t.PoppedOut);
        if (StripRules.FrontPane<TabBase>(ShownLayout(), ws.FocusedPane, ws.PaneShown, tab, tab?.PaneId ?? Guid.Empty,
            tab?.Saved.ViaHelper == true, _views.InFront(fg)) is { } pane) FocusPane(pane, tab);
    }

    /// Each strip selects its pane's shown tab; the focused one gets the accent edge; a pane body says what it holds when
    /// no window covers it.
    void SyncPaneStrips()
    {
        if (_ws is not { } ws || _strips.Count == 0) return;
        var focus = ShownRules.PaneOf(ShownLayout(), ws.FocusedPane);
        var order = SplitTree.Panes(ShownLayout()).Select(p => p.Id).ToList();
        _syncingStrips = true;
        try
        {
            foreach (var (id, s) in _strips)
            {
                // Before its shown tab is looked up in it (StripRules.Stale); logged so a device run tells whether it happens.
                if (s.Bar.RefilterIfStale(ws.Tabs) is var (listed, expected) && _staleLog.Allow(Environment.TickCount64, out var dropped))
                    Store.Log(StripRules.StaleNote(id, listed, expected, dropped));
                // Narrator tells the panes apart (review-256 Low 6).
                AutomationProperties.SetName(s.Bar, StripRules.Name(order.IndexOf(id), "tabs", id == focus));
                AutomationProperties.SetName(s.More, StripRules.Name(order.IndexOf(id), "menu", id == focus));
                var shown = id == focus ? _active : ws.PaneShown.GetValueOrDefault(id);
                s.Bar.Select(shown != null && s.Bar.Shown.Contains(shown) ? shown : null);
                s.Frame.SetResourceReference(Border.BorderBrushProperty, id == focus ? "Accent" : "Stroke");
                s.Body.IsHitTestVisible = id != focus;
                s.Hint.Text = shown switch
                {
                    null => id == focus ? "This pane is empty. Add a window or a web tab." : "This pane is empty. Click here, then add a window or a web tab.",
                    WindowTab { PoppedOut: false } => "",
                    _ when id == focus => "",
                    _ => $"{shown.Title}\nClick to show it here.",
                };
            }
        }
        finally { _syncingStrips = false; }
        LayoutPaneStrips();
        QueueDrawnCheck();
    }

    // A strip that lists tabs and draws none: a few lines a minute at most.
    readonly LogLimit _drawnLog = new(3, 60_000);
    bool _drawnCheckQueued;

    /// After the next layout, each strip is checked for drawing the tabs it lists (CheckDrawn).
    void QueueDrawnCheck()
    {
        if (_drawnCheckQueued || _strips.Count == 0) return;
        _drawnCheckQueued = true;
        // Guarded: an exception here, outside any layout's own guard, would end Focus (review-300 S2).
        Dispatcher.BeginInvoke(() => { Guarded("pane strip check", CheckDrawn); }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// A strip that lists tabs with fewer drawn (StripRules.Realised: no container, not visible or no width) is logged
    /// (pane id and counts, no title), laid out and its tab selected again: a device run tells whether WPF left the
    /// tab undrawn (owner, fractal-k: an empty band over Stremio's pane). Focus's own controls only: no window call.
    void CheckDrawn()
    {
        _drawnCheckQueued = false;
        if (_ws == null || _strips.Count == 0 || !IsVisible || WindowState == WindowState.Minimized
            || PaneLayer.Visibility != Visibility.Visible || Host.ActualWidth < 1) return;
        foreach (var (id, s) in _strips)
        {
            var (listed, width) = s.Bar.Containers();
            if (StripRules.Realised(listed, width) is not (var realised, { } reason)) continue;
            // Laid out again only as often as it is logged (review-300 N3), and not during a click (N1: the
            // reselect would count as the press showing its tab).
            if (System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed
                || !_drawnLog.Allow(Environment.TickCount64, out var dropped)) continue;
            _syncingStrips = true; // selecting its tab again is no pick
            try { s.Bar.Relayout(); }
            finally { _syncingStrips = false; }
            var (again, w) = s.Bar.Containers();
            Store.Log(StripRules.UnrealisedNote(id, listed.Count, realised, reason, StripRules.Realised(again, w).Realised, dropped));
        }
    }

    /// The strip's height in pixels: a pane's window goes below it.
    int StripPx() => (int)Math.Ceiling(PaneRules.StripDip * VisualTreeHelper.GetDpi(this).DpiScaleY);

    /// Each strip over its pane, from the same pixel rects the windows are laid out in, and web pages and the closed
    /// tab's pane into the focused pane's body.
    void LayoutPaneStrips()
    {
        if (_strips.Count == 0 || _ws is not { } ws || Host.ActualWidth < 1 || Host.ActualHeight < 1
            || PresentationSource.FromVisual(Host) == null)
        {
            if (_strips.Count == 0) { SetContentMargin(default); LayoutDividers([], default, 1); }
            return;
        }
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var tl = Host.PointToScreen(new Point(0, 0));
        var br = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
        var floors = PaneFloors(); // the same floors the windows are laid out with (ViewWindow.PaneFloors)
        if (PanePlacement.Bodies(ShownLayout(), tl.X, tl.Y, br.X, br.Y, dpi, 0, floors) is not { } panes) return;
        Rect Dip(PxRect r) => new((r.Left - tl.X) / dpi, (r.Top - tl.Y) / dpi, r.Width / dpi, r.Height / dpi);
        foreach (var (id, s) in _strips)
        {
            if (!panes.TryGetValue(id, out var r)) continue;
            var d = Dip(r);
            Canvas.SetLeft(s.Frame, d.X);
            Canvas.SetTop(s.Frame, d.Y);
            s.Frame.Width = d.Width;
            s.Frame.Height = d.Height;
        }
        LayoutDividers(DividerRules.Dividers(ShownLayout(), tl.X, tl.Y, br.X, br.Y, dpi, floors), tl, dpi);
        var f = Dip(PanePlacement.UnderStrip(panes[ShownRules.PaneOf(ShownLayout(), ws.FocusedPane)], StripPx()));
        SetContentMargin(new Thickness(f.Left, f.Top, Math.Max(0, Host.ActualWidth - f.Right), Math.Max(0, Host.ActualHeight - f.Bottom)));
    }

    void SetContentMargin(Thickness m)
    {
        _contentMargin = m;
        ClosedPane.Margin = m;
        foreach (var v in Host.Children.OfType<WebView2>()) v.Margin = m;
    }

    /// The ⋯ menu: New web tab, Add open window…, Focus this pane, Split right, Split down (greyed where PaneRules.Menu says no), Close pane.
    void PaneMenu(Guid id, FrameworkElement at)
    {
        if (ShownLayout() is not Split layout || !_strips.TryGetValue(id, out var s)) return;
        var (right, down, close) = PaneRules.Menu(layout, id, s.Frame.ActualWidth, s.Frame.ActualHeight);
        var menu = new ContextMenu { PlacementTarget = at, Placement = PlacementMode.Bottom };
        menu.Items.Add(MenuRow("New web tab", true, () => { FocusPane(id); NewWebTab(); }));
        menu.Items.Add(MenuRow("Add open window…", true, () =>
        {
            FocusPane(id);
            Dispatcher.BeginInvoke(() => ShowWindowPicker(at), System.Windows.Threading.DispatcherPriority.Input);
        }));
        menu.Items.Add(new Separator());
        // From the keyboard too, an empty pane can be focused (review-256 Low 6).
        menu.Items.Add(MenuRow("Focus this pane", id != ShownRules.PaneOf(layout, _ws?.FocusedPane ?? Guid.Empty), () => FocusPane(id)));
        menu.Items.Add(MenuRow("Split right", right, () => SplitPane(id, SplitDir.Horizontal)));
        menu.Items.Add(MenuRow("Split down", down, () => SplitPane(id, SplitDir.Vertical)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuRow("Close pane", close, () => ClosePane(id)));
        menu.IsOpen = true;
    }

    /// Split right / Split down for a one-pane view, in the view options (right-click menu and the left-click menu's
    /// "This view" submenu). Nothing with Split panes off or a split view (each pane has its ⋯). True: rows were added.
    bool AddViewSplitRows(ItemsControl menu, Workspace ws)
    {
        if (!Settings.Current.SplitPanes || ws.Layout is not Pane one) return false;
        var (right, down, _) = PaneRules.Menu(one, one.Id, Host.ActualWidth, Host.ActualHeight);
        menu.Items.Add(MenuRow("Split right", right, () => SplitPane(one.Id, SplitDir.Horizontal)));
        menu.Items.Add(MenuRow("Split down", down, () => SplitPane(one.Id, SplitDir.Vertical)));
        return true;
    }

    /// The tab menu's Split right / Split down (under Split ▸): the tab (or the selection) splits its pane and moves
    /// into the new one. Greyed where PaneRules.SplitWith says no, with the reason as its tooltip.
    void AddSplitWithItems(ItemsControl menu, Workspace ws, TabBase tab, IReadOnlyList<TabBase> tabs)
    {
        var moving = tabs.Where(ws.Tabs.Contains).ToList();
        if (!Settings.Current.SplitPanes || moving.Count == 0) return;
        var layout = ShownLayout();
        var pane = ShownRules.PaneOf(layout, tab.PaneId);
        var (w, h) = _strips.TryGetValue(pane, out var s) ? (s.Frame.ActualWidth, s.Frame.ActualHeight) : (Host.ActualWidth, Host.ActualHeight);
        var staying = ws.Tabs.Count(t => !moving.Contains(t) && ShownRules.PaneOf(layout, t.PaneId) == pane);
        var (right, down) = PaneRules.SplitWith(layout, pane, w, h, staying);
        foreach (var (name, dir, ok) in new[] { ("Split right", SplitDir.Horizontal, right), ("Split down", SplitDir.Vertical, down) })
        {
            var item = MenuRow(name, ok, () => Dispatcher.BeginInvoke(() => SplitWithTabs(ws, moving, pane, dir)));
            if (!ok)
            {
                item.ToolTip = staying == 0 ? "Another tab has to stay in this pane" : "There isn't room to split this pane";
                ToolTipService.SetShowOnDisabled(item, true);
            }
            menu.Items.Add(item);
        }
    }

    /// Splits pane and moves the tabs into the new pane (the same move as dropping them on the pane's edge).
    void SplitWithTabs(Workspace ws, IReadOnlyList<TabBase> tabs, Guid pane, SplitDir dir)
    {
        if (_ws != ws || !Settings.Current.SplitPanes) return;
        var moving = tabs.Where(ws.Tabs.Contains).ToList();
        if (moving.Count == 0) return;
        var (tree, fresh) = SplitTree.SplitPane(ws.Layout, ShownRules.PaneOf(ws.Layout, pane), dir);
        if (fresh == Guid.Empty) return;
        ws.FocusedPane = ShownRules.PaneOf(ws.Layout, ws.FocusedPane);
        ws.Layout = tree;
        MoveToPane(ws, moving, fresh);
    }

    static MenuItem MenuRow(string header, bool enabled, Action run)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => run();
        return item;
    }

    /// Splits pane (in a one-pane view, the view menu's Split right or down): the new pane is empty.
    void SplitPane(Guid pane, SplitDir dir)
    {
        if (_ws is not { } ws || !Settings.Current.SplitPanes) return;
        var (tree, fresh) = SplitTree.SplitPane(ws.Layout, ShownRules.PaneOf(ws.Layout, pane), dir);
        if (fresh == Guid.Empty) return;
        ws.FocusedPane = ShownRules.PaneOf(ws.Layout, ws.FocusedPane);
        ws.Layout = tree;
        _views.Save();
        BuildPanes();
    }

    /// Closes pane: its tabs move to the pane next to it (PaneRules.Close), and the last split leaves one pane, today's view.
    void ClosePane(Guid pane)
    {
        if (_ws is not { } ws || ShownLayout() is not Split layout) return;
        var tabs = ws.Tabs.Where(t => ShownRules.PaneOf(layout, t.PaneId) == pane);
        var undo = PaneUndo.Record(layout, ws.FocusedPane, _active, ws.PaneShown, pane, tabs);
        if (PaneRules.Close(layout, ws.FocusedPane, _active, ws.PaneShown, pane, tabs, (t, p) => t.PaneId = p) is not { } done) return;
        ws.Layout = done.Layout;
        ws.FocusedPane = done.Focused;
        _views.Save();
        BuildPanes();
        if (done.Active != null && done.Active != _active) Select(done.Active, remember: false, "pane closed");
        Resume(); // hides what no pane shows now, and lays out the rest
        OfferPaneUndo(ws, undo);
    }
}
