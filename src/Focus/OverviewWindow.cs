using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusApp;

/// The overview (fractal PR 8a): a Focus-owned window over the host with one tile per view, each drawn with its
/// panes as its window shows them (ShownRules.LayoutOf, OverviewRules maths). A pane whose tab was on screen as it opened gets a live
/// picture (OverviewThumbs, behind the Hands off gate); a hidden one gets LastSeen's picture where the gate allows it,
/// else its tab's icon from Focus's own records, with no call on its window. Opened by ViewManager.ToggleOverview (9a);
/// arrows, Enter, Esc and typing (a filter) work inside, a click on a pane lands on that view with that pane focused,
/// and switching away closes it. It zooms out from the view it came from and into the one picked (9b, OverviewZoom).
sealed class OverviewWindow : Window
{
    const double Gap = 24, LabelH = 22, Edge = 32, Inset = 2;

    /// The open overview, if any. Closing it unregisters every live picture.
    internal static OverviewWindow? Current { get; private set; }

    readonly Window _host;
    readonly ObservableCollection<Workspace> _all;
    /// The views watched now: _all as it was at the last change (a deleted view drops its tile and its watch).
    readonly List<Workspace> _views = [];
    readonly Workspace? _from;
    readonly Func<TabBase, bool> _shown;
    readonly Action<Workspace, Guid?> _pick;
    readonly Action<Workspace>? _close;
    /// The tiles in world units; the camera is its RenderTransform. The stage clips it to the window.
    readonly Canvas _world = new();
    readonly Grid _stage = new() { ClipToBounds = true };
    readonly List<(WindowTab Tab, OvRect Rect)> _live = [];
    /// The tiles drawn, in world units, for OverviewRules.Land; and the views they show (the filter's matches).
    readonly List<OvTile> _tiles = [];
    readonly List<Workspace> _drawn = [];
    /// Each drawn tile's frame, in _drawn's order: an arrow key restyles two of them, nothing is drawn again (sweep2 5).
    readonly List<Border> _frames = [];
    OverviewThumbs? _thumbs;
    /// World to screen: Identity shows the grid; the zoom (OverviewZoom) moves it from one tile to the grid and back.
    OvCamera _camera = OvCamera.Identity;
    /// The zoom running: from, to, its clock (Rendering is hooked only while one runs, never once closed).
    OvCamera _zoomFrom, _zoomTo;
    readonly Stopwatch _zoomClock = new();
    bool _zooming, _landing;
    /// What a landing does once the overview has closed (switch to the picked view and pane); null: just leave.
    Action? _landed;
    string _filter = "";
    int _at, _cols = 1;
    bool _closed, _leaving, _drawQueued, _closingView;
    internal bool Leaving => _leaving || _closed;

    /// Opens the overview over host, closing one already open. views: in grid order, watched. from: selected first.
    /// shown: on screen as it opened (only those can be live). pick: switch to that view, once closed.
    internal static OverviewWindow Open(Window host, ObservableCollection<Workspace> views, Workspace? from,
        Func<TabBase, bool> shown, Action<Workspace, Guid?> pick, Action<Workspace>? close = null)
    {
        if (Current is { _leaving: false } open) open.Close();
        var w = new OverviewWindow(host, views, from, shown, pick, close);
        Current = w;
        w.Show();
        if (!w._closed && !w.IsActive) w.Activate(); // it takes the keys; Deactivated closes it
        return w;
    }

    OverviewWindow(Window host, ObservableCollection<Workspace> views, Workspace? from, Func<TabBase, bool> shown,
        Action<Workspace, Guid?> pick, Action<Workspace>? close = null)
    {
        _host = host;
        _all = views;
        _from = from;
        _shown = shown;
        _pick = pick;
        _close = close;
        Owner = host;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true; // only while open: it's closed, never hidden, on leave
        Title = "Focus overview";
        SetResourceReference(BackgroundProperty, "SubtleDeep");
        _stage.Children.Add(_world);
        Content = _stage;
        Watch();
        _at = Math.Max(0, _views.IndexOf(from!));
        _all.CollectionChanged += OnViews;
        SourceInitialized += (_, _) => CoverHost();
        SizeChanged += (_, _) => Draw();
        // A move to a monitor of another scale: sit on the host again, then draw at the new scale.
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { CoverHost(); Draw(); }, DispatcherPriority.Loaded);
        KeyDown += (_, e) => { if (Press(Map(e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key), null)) e.Handled = true; };
        TextInput += (_, e) => { if (Press(OvKey.None, e.Text)) e.Handled = true; };
        Loaded += (_, _) => ZoomOut();
        MouseLeftButtonUp += (_, e) => { if (!FromCloseButton(e.OriginalSource)) Click(e.GetPosition(_stage)); };
        // Switching away (Alt+Tab, a click on another app) leaves the overview: it never stays on top of that app.
        // A landing cut short by the switch drops its view switch: Focus never takes the front back from that app.
        Deactivated += (_, _) => { if (!_closed && !_leaving && !_closingView) { _landed = null; Close(); } };
        Closing += (_, _) => _leaving = true; // a deactivate from here on mustn't Close again (WPF throws)
    }

    static OvKey Map(Key k) => k switch
    {
        Key.Left => OvKey.Left, Key.Right => OvKey.Right, Key.Up => OvKey.Up, Key.Down => OvKey.Down,
        Key.Enter => OvKey.Enter, Key.Escape => OvKey.Escape, Key.Back => OvKey.Back, _ => OvKey.None,
    };

    /// A key or typed text (OverviewKeys.Press): true if the overview took it.
    bool Press(OvKey key, string? typed)
    {
        if (_closed || _leaving || (key == OvKey.None && string.IsNullOrEmpty(typed))) return false;
        if (_landing) return true; // the zoom in is under way: keys wait for the view
        var (act, at, filter) = OverviewKeys.Press(key, typed, _at, _filter, _drawn.Count, _cols);
        if (act == OvAct.Close) { Land(null, null); return true; }
        if (act == OvAct.Pick) { Land(_drawn[at], null); return true; }
        var changed = filter != _filter;
        var was = _at;
        (_at, _filter) = (at, filter);
        if (changed) Draw();
        else if (at != was) { StyleFrame(was, false); StyleFrame(at, true); }
        return true;
    }

    /// A drawn tile's frame as selected or not; an index with no frame (nothing drawn yet) is left to the next Draw.
    void StyleFrame(int i, bool selected)
    {
        if (i < 0 || i >= _frames.Count) return;
        _frames[i].BorderThickness = new Thickness(selected ? 2 : 1);
        _frames[i].SetResourceReference(Border.BorderBrushProperty, selected ? "Accent" : "Stroke");
    }

    void Click(Point p)
    {
        if (_closed || _leaving || _landing) return;
        var land = OverviewRules.Land(p.X, p.Y, _camera, _tiles);
        var id = OverviewKeys.PickedView(land);
        // A pane clicked: that view with that pane focused (OverviewZoom.LandPane); its name or frame: the view as it was.
        if (id != null && _drawn.FirstOrDefault(v => v.Id.ToString() == id) is { } view)
            Land(view, OverviewZoom.LandPane(land!.Value, ShownRules.LayoutOf(view)));
        else Land(null, null); // empty space: back to the view it was opened from
    }

    /// Zooms into view's tile (null: the view it was opened from, no switch), then closes; once closed, the view is
    /// switched to and pane focused. Closed first, so the view's window can come to the front. With Windows animations
    /// off (OverviewZoom.Animates) it closes at once. Alt+Q during the zoom lands at once; a switch to another app drops it.
    void Land(Workspace? view, Guid? pane)
    {
        if (_closed || _leaving || _landing) return;
        _landing = true;
        if (view != null) _landed = () => _pick(view, pane);
        var tile = TileOf(view ?? _from);
        if (!OverviewZoom.Animates(SystemParameters.ClientAreaAnimation, tile, Screen())) { Close(); return; }
        Zoom(OverviewRules.Fit(tile!.Value, Screen()));
    }

    /// The overview opens zoomed onto the view it came from (its tile over the whole window, as the window was), then
    /// zooms out to the grid. Instant with Windows animations off.
    void ZoomOut()
    {
        var tile = TileOf(_from);
        if (_closed || _landing || !OverviewZoom.Animates(SystemParameters.ClientAreaAnimation, tile, Screen())) return;
        _camera = OverviewRules.Fit(tile!.Value, Screen());
        ApplyCamera();
        PlaceLive();
        Zoom(OvCamera.Identity);
    }

    OvRect Screen() => new(0, 0, ActualWidth, ActualHeight);

    OvRect? TileOf(Workspace? view) =>
        view != null && _tiles.FirstOrDefault(t => t.ViewId == view.Id.ToString()) is { } t ? t.Frame : null;

    void Zoom(OvCamera to)
    {
        (_zoomFrom, _zoomTo) = (_camera, to);
        _zoomClock.Restart();
        if (!_zooming) CompositionTarget.Rendering += OnFrame;
        _zooming = true;
    }

    /// One frame of the zoom: the camera moves, and the live pictures already registered move with it (Place only:
    /// nothing is registered here). At the end of a landing, the overview closes.
    void OnFrame(object? sender, EventArgs e)
    {
        if (_closed) { StopZoom(); return; }
        var (camera, done) = OverviewZoom.Step(_zoomFrom, _zoomTo, Screen(), _zoomClock.Elapsed.TotalMilliseconds);
        _camera = camera;
        ApplyCamera();
        PlaceLive();
        if (!done) return;
        StopZoom();
        if (_landing) Close();
    }

    void StopZoom()
    {
        if (_zooming) CompositionTarget.Rendering -= OnFrame;
        _zooming = false;
        _zoomClock.Stop();
    }

    void ApplyCamera() => _world.RenderTransform = new MatrixTransform(_camera.Scale, 0, 0, _camera.Scale, _camera.Dx, _camera.Dy);

    /// Sits exactly on the host window: Focus's own windows only, in pixels so a per-monitor DPI host fits.
    void CoverHost()
    {
        var host = new WindowInteropHelper(_host).Handle;
        if (host != IntPtr.Zero && Native.GetWindowRect(host, out var r))
            Native.SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, r.Left, r.Top, r.Width, r.Bottom - r.Top,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// One draw after a burst of changes (tabs added or reordered, an active tab changed, a selection moved).
    void DrawSoon()
    {
        if (_closed || _drawQueued) return;
        _drawQueued = true;
        Dispatcher.BeginInvoke(() => { _drawQueued = false; Draw(); }, DispatcherPriority.Background);
    }

    /// Builds every tile again and registers the live pictures afresh (the old ones are unregistered first).
    void Draw()
    {
        if (_closed) return;
        _thumbs?.Dispose();
        _thumbs = new OverviewThumbs(new WindowInteropHelper(this).Handle);
        _world.Children.Clear();
        _live.Clear();
        _tiles.Clear();
        _frames.Clear();
        _drawn.Clear();
        _drawn.AddRange(OverviewKeys.Matching(_views.Select(v => v.Name).ToList(), _filter).Select(i => _views[i]));
        _at = Math.Clamp(_at, 0, Math.Max(0, _drawn.Count - 1));
        double w = ActualWidth, h = ActualHeight;
        var window = new OvRect(0, 0, w, h);
        var area = new OvRect(Edge, Edge, w - 2 * Edge, h - 2 * Edge);
        if (_filter.Length > 0) Put(Text($"Views matching “{_filter}”" + (_drawn.Count == 0 ? ": none" : ""), "Muted"),
            new OvRect(Edge, 4, Math.Max(0, w - 2 * Edge), Edge - 8));
        if (h > 0) _cols = OverviewRules.Grid(_drawn.Count, area.W, area.H, w / h, Gap, LabelH).Cols;
        var tiles = h > 0 ? OverviewRules.Tiles(_drawn.Count, area, w / h, Gap, LabelH) : [];
        for (var i = 0; i < tiles.Count; i++) DrawView(_drawn[i], tiles[i], window, i == _at);
        PlaceLive();
    }

    static TextBlock Text(string text, string brush)
    {
        var t = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    void CloseView(Workspace view)
    {
        if (_closed || _leaving || _landing || _close == null || !OverviewKeys.CanCloseView(_all.Count)) return;
        _closingView = true;
        try { _close(view); }
        finally { _closingView = false; }
        if (!_closed && !_leaving && _host.IsVisible && !IsActive) Activate();
    }

    static bool FromCloseButton(object? source)
    {
        for (var cur = source as DependencyObject; cur != null;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur))
            if (cur is Button) return true;
        return false;
    }

    FrameworkElement Header(Workspace view)
    {
        var name = Text(view.Name, "Fg");
        name.VerticalAlignment = VerticalAlignment.Center;
        if (_close == null || !OverviewKeys.CanCloseView(_all.Count)) return name;
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(name);
        var close = new Button
        {
            Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0), Focusable = false, ToolTip = "Close view",
        };
        close.SetResourceReference(StyleProperty, "TabCloseBtn");
        AutomationProperties.SetName(close, $"Close {view.Name}");
        close.MouseLeftButtonUp += (_, e) => e.Handled = true;
        close.Click += (_, e) => { e.Handled = true; CloseView(view); };
        Grid.SetColumn(close, 1);
        row.Children.Add(close);
        return row;
    }

    void DrawView(Workspace view, OvRect tile, OvRect window, bool selected)
    {
        var labelRect = new OvRect(tile.X, tile.Y - LabelH, tile.W, LabelH);
        Put(Header(view), labelRect);
        var frame = new Border { CornerRadius = new CornerRadius(6) };
        frame.SetResourceReference(Border.BackgroundProperty, "Surface");
        _frames.Add(frame);
        StyleFrame(_frames.Count - 1, selected);
        Put(frame, tile);
        // The view's panes as its window shows them: the tree it is shown with (one pane with Split panes off) and the
        // same maths as the real window, each pane holding the tab it shows there (OverviewZoom.PaneTab).
        var shown = ShownRules.LayoutOf(view);
        var layout = SplitTree.Layout(shown, new DipRect(0, 0, window.W, window.H), 1);
        var panes = new List<(string, OvRect)>();
        foreach (var (pane, px) in layout.Panes)
        {
            var rect = OverviewRules.PaneInTile(new OvRect(px.Left, px.Top, px.Width, px.Height), window, tile);
            panes.Add((pane.ToString(), rect));
            DrawPane(OverviewZoom.PaneTab(shown, view.FocusedPane, view.ActiveTab, view.PaneShown, view.Tabs, t => t.PaneId,
                t => t.PoppedOut, pane), rect);
        }
        _tiles.Add(new OvTile(view.Id.ToString(), labelRect, tile, panes));
    }

    void DrawPane(TabBase? tab, OvRect rect)
    {
        var cell = new Border { CornerRadius = new CornerRadius(3) };
        cell.SetResourceReference(Border.BackgroundProperty, "Subtle");
        Put(cell, new OvRect(rect.X + Inset, rect.Y + Inset, Math.Max(0, rect.W - 2 * Inset), Math.Max(0, rect.H - 2 * Inset)));
        if (tab == null) return;
        var facts = Facts(tab, _shown(tab));
        // The live picture is drawn by DWM over the cell; nothing else is asked of the window here.
        if (tab is WindowTab win && _thumbs!.Register(win, facts)) { _live.Add((win, rect)); return; }
        cell.Child = OverviewRules.Preview(facts, Settings.Current.HandsOffApps) == Preview.LastSeen && LastSeenOf(tab) is { } seen
            ? new Image { Source = seen, Stretch = Stretch.Uniform }
            : IconOf(tab);
    }

    /// LastSeen's picture of a hidden pane's window, only once the gate above said LastSeen (never Hands off): a
    /// lookup in Focus's own store, no call on the window.
    static ImageSource? LastSeenOf(TabBase tab) => tab is WindowTab w ? LastSeen.Of(w) : null;

    /// What the gate reads: Focus's own records only. Focus never hides an admin window (HideRule), so one in
    /// another view is there but covered: it's tried live, and DWM refusing gives its icon.
    static PreviewFacts Facts(TabBase tab, bool shown) => tab switch
    {
        WindowTab w => new(w.ExeFile, PreviewKind.App, w.GivenBack, w.Saved.ViaHelper, w.HelperStopped, shown || w.Saved.ViaHelper),
        WebTab => new(null, PreviewKind.Web),
        _ => new(null, PreviewKind.Closed),
    };

    /// The tab's cached icon (read at attach; never read from its window now), else its fallback glyph, and its title.
    static FrameworkElement IconOf(TabBase tab)
    {
        FrameworkElement icon = tab.Icon is { } src
            ? new Image { Source = src, Width = 32, Height = 32 }
            : new TextBlock { Text = tab.FallbackGlyph, FontSize = 28 };
        if (icon is TextBlock glyph)
        {
            glyph.SetResourceReference(FontFamilyProperty, "Glyphs");
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        }
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var title = new TextBlock { Text = tab.Title, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 4, 6, 0),
            HorizontalAlignment = HorizontalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(icon);
        stack.Children.Add(title);
        return stack;
    }

    /// Puts e at its world rect; the camera (the world's RenderTransform) takes it to the screen.
    void Put(FrameworkElement e, OvRect r)
    {
        Canvas.SetLeft(e, r.X);
        Canvas.SetTop(e, r.Y);
        e.Width = Math.Max(0, r.W);
        e.Height = Math.Max(0, r.H);
        _world.Children.Add(e);
    }

    /// Moves each live picture onto its pane, in this window's physical pixels.
    void PlaceLive()
    {
        if (_thumbs == null) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var (tab, world) in _live)
        {
            var r = _camera.Map(new OvRect(world.X + Inset, world.Y + Inset, world.W - 2 * Inset, world.H - 2 * Inset));
            int Px(double v, double s) => (int)Math.Round(v * s);
            _thumbs.Place(tab, Px(r.X, dpi.DpiScaleX), Px(r.Y, dpi.DpiScaleY), Px(r.Right, dpi.DpiScaleX), Px(r.Bottom, dpi.DpiScaleY));
        }
    }

    /// Watches each view in _all now (and no longer one that's gone): its tabs and its active tab.
    void Watch()
    {
        foreach (var v in _views) { v.Tabs.CollectionChanged -= OnTabs; v.PropertyChanged -= OnView; }
        _views.Clear();
        if (_closed) return;
        _views.AddRange(_all);
        foreach (var v in _views) { v.Tabs.CollectionChanged += OnTabs; v.PropertyChanged += OnView; }
    }

    /// A view was added, deleted or moved: its tile follows. A deleted view's tabs leave with it (OnTabs drops their
    /// pictures as they go; Draw unregisters the rest).
    void OnViews(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed) return;
        Watch();
        Draw();
    }

    void OnView(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Workspace.ActiveTab) or nameof(Workspace.Name) or nameof(Workspace.Layout)) DrawSoon();
    }

    /// A tab left a view: drop its live picture at once, then draw again (its pane shows the next tab, or none). A tab
    /// added or reordered: draw again soon (it may now be a pane's first tab).
    void OnTabs(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed) return;
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Move) { DrawSoon(); return; }
        foreach (var (tab, _) in _live.ToList())
            if (!_views.Any(v => v.Tabs.Contains(tab))) _thumbs?.Unregister(tab);
        Draw();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        StopZoom(); // no frame runs once closed
        _all.CollectionChanged -= OnViews;
        Watch();
        _thumbs?.Dispose();
        _thumbs = null;
        _live.Clear();
        if (Current == this) Current = null;
        base.OnClosed(e);
        // A landing switches view once closed, also when Alt+Q cuts it short (a deactivate cleared _landed: no switch).
        var landed = _landed;
        _landed = null;
        landed?.Invoke();
    }
}
