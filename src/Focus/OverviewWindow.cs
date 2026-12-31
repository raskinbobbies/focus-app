using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FocusApp;

/// The overview (fractal PR 8a): a Focus-owned window over the host with one tile per view, each drawn with its
/// panes as its window shows them (ShownRules.LayoutOf, OverviewRules maths). A pane whose tab was on screen as it opened gets a live
/// picture (OverviewThumbs, behind the Hands off gate); a hidden one gets LastSeen's picture where the gate allows it,
/// else its tab's icon from Focus's own records, with no call on its window. Opened by ViewManager.ToggleOverview (9a);
/// arrows, Enter, Esc and typing (a filter) work inside, a click on a pane lands on that view with that pane focused,
/// and switching away closes it. Tiles are shown immediately at OvCamera.Identity without frame-by-frame DWM zoom.
sealed class OverviewWindow : Window
{
    const double Gap = 24, LabelH = 22, Edge = 32, Inset = 2;

    /// The open overview, if any. Closing it unregisters every live picture.
    internal static OverviewWindow? Current { get; private set; }

    readonly Window _host;
    readonly ObservableCollection<Workspace> _all;
    /// The views watched now: _all as it was at the last change (a deleted view drops its tile and its watch).
    readonly List<Workspace> _views = [];
    readonly HashSet<TabBase> _watchedTabs = [];
    readonly Func<TabBase, bool> _shown;
    readonly Action<Workspace, Guid?> _pick;
    readonly Action<Workspace, TabBase>? _pickTab;
    readonly Action<Workspace>? _close;
    /// The tiles in world units; the stage clips it to the window and hosts the top-right close button.
    readonly Canvas _world = new();
    readonly Grid _stage = new() { ClipToBounds = true };
    readonly List<(WindowTab Tab, OvRect Rect)> _live = [];
    /// The tiles drawn, in world units, for OverviewRules.Land; and the views they show (the filter's matches).
    readonly List<OvTile> _tiles = [];
    readonly List<Workspace> _drawn = [];
    /// Each drawn tile's frame, in _drawn's order: an arrow key restyles two of them, nothing is drawn again (sweep2 5).
    readonly List<Border> _frames = [];
    readonly ControlTemplate _chipTemplate = ChipTemplate();
    OverviewThumbs? _thumbs;
    ContextMenu? _overflowMenu;
    /// What a landing does once the overview has closed (switch to the picked view and pane); null: just leave.
    Action? _landed;
    OverviewKeys.OvDrawKey? _lastDraw;
    string _filter = "";
    int _at, _cols = 1, _stateVersion;
    bool _closed, _leaving, _drawQueued, _closingView, _mouseDown, _deferredDraw;
    internal bool Leaving => _leaving || _closed;

    /// Opens the overview over host, closing one already open. views: in grid order, watched. from: selected first.
    /// shown: on screen as it opened (only those can be live). pick: switch to that view, once closed.
    internal static OverviewWindow Open(Window host, ObservableCollection<Workspace> views, Workspace? from,
        Func<TabBase, bool> shown, Action<Workspace, Guid?> pick, Action<Workspace, TabBase>? pickTab = null,
        Action<Workspace>? close = null)
    {
        if (Current is { _leaving: false } open) open.Close();
        var w = new OverviewWindow(host, views, from, shown, pick, pickTab, close);
        Current = w;
        w.Show();
        if (!w._closed && !w.IsActive) w.BringToForeground(); // it takes the keys; Deactivated closes it
        return w;
    }

    OverviewWindow(Window host, ObservableCollection<Workspace> views, Workspace? from, Func<TabBase, bool> shown,
        Action<Workspace, Guid?> pick, Action<Workspace, TabBase>? pickTab = null, Action<Workspace>? close = null)
    {
        _host = host;
        _all = views;
        _shown = shown;
        _pick = pick;
        _pickTab = pickTab;
        _close = close;
        Owner = host;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true; // only while open: it's closed, never hidden, on leave
        Title = "Focus overview";
        SetResourceReference(BackgroundProperty, "SubtleDeep");
        _stage.Children.Add(_world);
        var closeBtn = new Button
        {
            Width = 28, Height = 28,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 4, 0),
            Focusable = false,
            ToolTip = "Close overview (Esc)",
        };
        closeBtn.SetResourceReference(StyleProperty, "TabCloseBtn");
        AutomationProperties.SetName(closeBtn, "Close overview");
        closeBtn.MouseLeftButtonUp += (_, e) => e.Handled = true;
        closeBtn.Click += (_, e) => { e.Handled = true; Close(); };
        _stage.Children.Add(closeBtn);
        Content = _stage;
        Watch();
        _at = Math.Max(0, _views.IndexOf(from!));
        _all.CollectionChanged += OnViews;
        SourceInitialized += (_, _) => { CoverHost(); BringToForeground(); };
        SizeChanged += (_, _) => Draw();
        // A move to a monitor of another scale: sit on the host again, then draw at the new scale.
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { CoverHost(); Draw(); }, DispatcherPriority.Loaded);
        PreviewKeyDown += (_, e) => { if (Press(Map(e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key), null)) e.Handled = true; };
        TextInput += (_, e) => { if (Press(OvKey.None, e.Text)) e.Handled = true; };
        Loaded += (_, _) => { BringToForeground(); Draw(); };
        MouseLeftButtonDown += (_, e) => { if (!FromCloseButton(e.OriginalSource)) _mouseDown = true; };
        MouseLeftButtonUp += (_, e) => { if (!FromCloseButton(e.OriginalSource)) Click(e.GetPosition(_stage)); };
        AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => { _mouseDown = false; FlushDeferredDraw(); }), handledEventsToo: true);
        // Switching away (Alt+Tab, a click on another app) leaves the overview: it never stays on top of that app.
        // A landing cut short by the switch drops its view switch: Focus never takes the front back from that app.
        Deactivated += (_, _) => { if (!_closed && !_leaving && !_closingView) { _landed = null; Close(); } };
        Closing += (_, _) => _leaving = true; // a deactivate from here on mustn't Close again (WPF throws)
    }

    void BringToForeground()
    {
        if (_closed || _leaving) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) Native.SetForegroundWindow(hwnd);
        Activate();
        Focus();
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
        var (act, at, filter) = OverviewKeys.Press(key, typed, _at, _filter, _drawn.Count, _cols);
        if (act == OvAct.Close) { Close(); return true; }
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
        if (_closed || _leaving) return;
        if (!_mouseDown) return;
        _mouseDown = false;
        if (_overflowMenu is { IsOpen: true }) { CloseOverflowMenu(); return; }
        var land = OverviewRules.Land(p.X, p.Y, OvCamera.Identity, _tiles);
        var id = OverviewKeys.PickedView(land);
        // A pane clicked: that view with that pane focused (OverviewZoom.LandPane); its name or frame: the view as it was.
        if (id != null && _drawn.FirstOrDefault(v => v.Id.ToString() == id) is { } view)
            Land(view, OverviewZoom.LandPane(land!.Value, ShownRules.LayoutOf(view)));
        else Close(); // empty space: back to the view it was opened from
    }

    /// Closes the overview, then switches to view and focuses pane (null: just close).
    /// Closed first, so the view's window can come to the front.
    void Land(Workspace? view, Guid? pane)
    {
        if (_closed || _leaving) return;
        if (view != null) _landed = () => _pick(view, pane);
        Close();
    }

    /// Closes the overview, then jumps directly to a specific tab inside view.
    void LandTab(Workspace view, TabBase tab)
    {
        if (_closed || _leaving) return;
        if (_pickTab != null)
        {
            Action pick = () => _pickTab(view, tab);
            _landed = pick;
            Close();
        }
        else Land(view, null);
    }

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
        Dispatcher.BeginInvoke(() =>
        {
            _drawQueued = false;
            if (ShouldDeferTabRedraw()) { _deferredDraw = true; return; }
            Draw();
        }, DispatcherPriority.Background);
    }

    /// Builds every tile again and registers the live pictures afresh (the old ones are unregistered first).
    /// Skipped until the window has positive size and whenever size, DPI, filter, and view/tab state are unchanged.
    void Draw()
    {
        if (_closed) return;
        double w = ActualWidth, h = ActualHeight;
        if (!(w > 0 && h > 0)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (!OverviewKeys.ShouldDraw(_lastDraw, w, h, dpi.DpiScaleX, dpi.DpiScaleY, _filter, _stateVersion, out var key)) return;
        _deferredDraw = false;
        _lastDraw = key;
        CloseOverflowMenu();
        _thumbs?.Dispose();
        _thumbs = new OverviewThumbs(new WindowInteropHelper(this).Handle);
        _world.Children.Clear();
        _live.Clear();
        _tiles.Clear();
        _frames.Clear();
        _drawn.Clear();
        _drawn.AddRange(_views.Where(v => OverviewRules.MatchesView(v.Name, v.Tabs.Select(t => t.Title), _filter)));
        _at = Math.Clamp(_at, 0, Math.Max(0, _drawn.Count - 1));
        var window = new OvRect(0, 0, w, h);
        var area = new OvRect(Edge, Edge, w - 2 * Edge, h - 2 * Edge);
        if (_filter.Length > 0) Put(Text($"Views & tabs matching “{_filter}”" + (_drawn.Count == 0 ? ": none" : ""), "Muted"),
            new OvRect(Edge, 4, Math.Max(0, w - 2 * Edge), Edge - 8));
        _cols = OverviewRules.Grid(_drawn.Count, area.W, area.H, w / h, Gap, LabelH).Cols;
        var tiles = OverviewRules.Tiles(_drawn.Count, area, w / h, Gap, LabelH);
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
        if (_closed || _leaving || _close == null || _all.Count < 1) return;
        _closingView = true;
        try { _close(view); }
        finally { _closingView = false; }
        if (!_closed && !_leaving && _all.Count == 0) { Close(); return; }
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
        var name = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        name.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        name.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        name.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        if (ViewBrush(view.Colour) is { } brush) dot.Fill = brush;
        else dot.SetResourceReference(Shape.FillProperty, "Accent");
        name.Children.Add(dot);
        var title = Text(view.Name, "Fg");
        title.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 1);
        name.Children.Add(title);
        if (view.Tabs.Count > 0)
        {
            var count = new TextBlock
            {
                Text = $"· {view.Tabs.Count}", FontSize = 11, Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            count.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            Grid.SetColumn(count, 2);
            name.Children.Add(count);
        }
        if (_close == null || _all.Count < 1) return name;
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
        var (previewRect, chipRect) = OverviewRules.SplitTile(tile, view.Tabs.Count > 0);
        // The view's panes as its window shows them: the tree it is shown with (one pane with Split panes off) and the
        // same maths as the real window, each pane holding the tab it shows there (OverviewZoom.PaneTab).
        var shown = ShownRules.LayoutOf(view);
        var layout = SplitTree.Layout(shown, new DipRect(0, 0, window.W, window.H), 1);
        var panes = new List<(string, OvRect)>();
        foreach (var (pane, px) in layout.Panes)
        {
            var rect = OverviewRules.PaneInTile(new OvRect(px.Left, px.Top, px.Width, px.Height), window, previewRect);
            panes.Add((pane.ToString(), rect));
            DrawPane(OverviewZoom.PaneTab(shown, view.FocusedPane, view.ActiveTab, view.PaneShown, view.Tabs, t => t.PaneId,
                t => t.PoppedOut, pane), rect);
        }
        if (chipRect.H > 0) DrawChipStrip(view, chipRect);
        _tiles.Add(new OvTile(view.Id.ToString(), labelRect, tile, panes));
    }

    void DrawChipStrip(Workspace view, OvRect chipRect)
    {
        var innerW = Math.Max(0, chipRect.W - 2 * Inset);
        var innerH = Math.Max(0, chipRect.H - Inset);
        if (innerW <= 0 || innerH <= 0) return;
        var titles = view.Tabs.Select(t => t.Title).ToList();
        var activeIdx = view.ActiveTab != null ? view.Tabs.IndexOf(view.ActiveTab) : -1;
        var plan = OverviewRules.PlanChips(titles, innerW, _filter, activeIdx);
        if (plan.Visible.Count == 0 && plan.Overflow.Count == 0) return;

        var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < plan.Visible.Count; i++)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 170 });
        if (plan.Overflow.Count > 0)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var accentBrush = ViewBrush(view.Colour);
        for (var i = 0; i < plan.Visible.Count; i++)
        {
            var tabIdx = plan.Visible[i];
            var tab = view.Tabs[tabIdx];
            var chip = TabChip(view, tab, tab == view.ActiveTab, plan.Matching.Contains(tabIdx), accentBrush);
            var hasNext = i < plan.Visible.Count - 1 || plan.Overflow.Count > 0;
            chip.Margin = new Thickness(0, 0, hasNext ? OverviewRules.ChipGap : 0, 0);
            Grid.SetColumn(chip, i);
            row.Children.Add(chip);
        }

        if (plan.Overflow.Count > 0)
        {
            var overflowTabs = plan.Overflow.Select(i => view.Tabs[i]).ToList();
            var anyMatch = plan.Overflow.Any(plan.Matching.Contains);
            var more = OverflowChip(view, overflowTabs, anyMatch);
            Grid.SetColumn(more, plan.Visible.Count);
            row.Children.Add(more);
        }

        var strip = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(OverviewRules.StripPadX, 1, OverviewRules.StripPadX, 1),
            Child = row,
        };
        strip.SetResourceReference(Border.BorderBrushProperty, "Stroke");
        Put(strip, new OvRect(chipRect.X + Inset, chipRect.Y, innerW, innerH));
    }

    Button TabChip(Workspace view, TabBase tab, bool active, bool matched, Brush? viewAccent)
    {
        var label = TitleOf(tab);
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = ChipIcon(tab, matched);
        content.Children.Add(icon);
        var text = new TextBlock
        {
            Text = label, FontSize = 11, Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = matched || active ? FontWeights.SemiBold : FontWeights.Normal,
        };
        Grid.SetColumn(text, 1);
        content.Children.Add(text);
        if (!matched && !SystemParameters.HighContrast && (tab is ClosedTab || tab.HelperStopped)) content.Opacity = 0.65;

        var btn = new Button
        {
            Height = 20, Padding = new Thickness(5, 0, 6, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Focusable = false, Cursor = Cursors.Hand, ToolTip = label,
            Template = _chipTemplate, Content = content,
        };
        if (matched)
        {
            btn.SetResourceReference(BackgroundProperty, "Accent");
            btn.SetResourceReference(ForegroundProperty, "AccentFg");
            btn.SetResourceReference(BorderBrushProperty, "Accent");
        }
        else if (active)
        {
            btn.SetResourceReference(BackgroundProperty, "Content");
            btn.SetResourceReference(ForegroundProperty, "Fg");
            if (viewAccent != null) btn.BorderBrush = viewAccent;
            else btn.SetResourceReference(BorderBrushProperty, "Accent");
        }
        else
        {
            btn.SetResourceReference(BackgroundProperty, "Subtle");
            btn.SetResourceReference(ForegroundProperty, "Fg");
            btn.SetResourceReference(BorderBrushProperty, "Stroke");
        }
        AutomationProperties.SetName(btn, label);
        btn.MouseLeftButtonUp += (_, e) => e.Handled = true;
        btn.Click += (_, e) => { e.Handled = true; LandTab(view, tab); };
        return btn;
    }

    Button OverflowChip(Workspace view, List<TabBase> overflowTabs, bool anyMatch)
    {
        var tipLines = overflowTabs.Take(12).Select(TitleOf).ToList();
        if (overflowTabs.Count > 12) tipLines.Add($"… and {overflowTabs.Count - 12} more");
        var btn = new Button
        {
            Height = 20, MinWidth = 28, Padding = new Thickness(5, 0, 5, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Focusable = false, Cursor = Cursors.Hand,
            ToolTip = string.Join("\n", tipLines),
            Template = _chipTemplate,
            Content = new TextBlock
            {
                Text = $"+{overflowTabs.Count}", FontSize = 11, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        if (anyMatch)
        {
            btn.SetResourceReference(BackgroundProperty, "Accent");
            btn.SetResourceReference(ForegroundProperty, "AccentFg");
            btn.SetResourceReference(BorderBrushProperty, "Accent");
        }
        else
        {
            btn.SetResourceReference(BackgroundProperty, "Subtle");
            btn.SetResourceReference(ForegroundProperty, "Muted");
            btn.SetResourceReference(BorderBrushProperty, "Stroke");
        }
        AutomationProperties.SetName(btn, $"{overflowTabs.Count} more tabs in {view.Name}");
        btn.MouseLeftButtonUp += (_, e) => e.Handled = true;
        btn.Click += (_, e) => { e.Handled = true; OpenOverflowMenu(btn, view, overflowTabs); };
        return btn;
    }

    void CloseOverflowMenu()
    {
        _mouseDown = false;
        var menu = _overflowMenu;
        _overflowMenu = null;
        if (menu is { IsOpen: true }) menu.IsOpen = false;
    }

    void OpenOverflowMenu(Button anchor, Workspace view, List<TabBase> overflowTabs)
    {
        if (_closed || _leaving) return;
        CloseOverflowMenu();
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_overflowMenu, menu)) _overflowMenu = null;
            _mouseDown = false;
            FlushDeferredDraw();
        };
        foreach (var tab in overflowTabs)
        {
            var matched = OverviewRules.MatchesTab(tab.Title, _filter);
            var dimmed = !SystemParameters.HighContrast && (tab is ClosedTab || tab.HelperStopped);
            var icon = ChipIcon(tab, onAccent: false, inheritForeground: true);
            var header = new TextBlock
            {
                Text = TitleOf(tab), MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = matched || tab == view.ActiveTab ? FontWeights.SemiBold : FontWeights.Normal,
            };
            if (dimmed)
            {
                icon.Opacity = 0.65;
                header.Opacity = 0.65;
            }
            var item = new MenuItem { Icon = icon, Header = header };
            item.Click += (_, e) => { e.Handled = true; LandTab(view, tab); };
            menu.Items.Add(item);
        }
        _overflowMenu = menu;
        menu.IsOpen = true;
    }

    static FrameworkElement ChipIcon(TabBase tab, bool onAccent, bool inheritForeground = false)
    {
        if (tab.Icon is { } src)
        {
            var img = new Image { Source = src, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }
        var glyph = new TextBlock
        {
            Text = tab.FallbackGlyph, FontSize = 11, Width = 14,
            TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        glyph.SetResourceReference(FontFamilyProperty, "Glyphs");
        if (!inheritForeground) glyph.SetResourceReference(TextBlock.ForegroundProperty, onAccent ? "AccentFg" : "Muted");
        return glyph;
    }

    static ControlTemplate ChipTemplate()
    {
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bd";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bd.SetValue(SnapsToDevicePixelsProperty, true);
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Background))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent),
        });
        bd.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(BorderBrush))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent),
        });
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetBinding(MarginProperty, new System.Windows.Data.Binding(nameof(Padding))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent),
        });
        cp.SetBinding(HorizontalAlignmentProperty, new System.Windows.Data.Binding(nameof(HorizontalContentAlignment))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent),
        });
        cp.SetBinding(VerticalAlignmentProperty, new System.Windows.Data.Binding(nameof(VerticalContentAlignment))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent),
        });
        bd.AppendChild(cp);
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(OpacityProperty, 0.85, "Bd"));
        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = bd };
        tpl.Triggers.Add(hover);
        return tpl;
    }

    static Brush? ViewBrush(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
        catch { return null; }
    }

    static string TitleOf(TabBase tab) => string.IsNullOrWhiteSpace(tab.Title) ? "(untitled)" : tab.Title;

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

    /// Moves each live picture onto its pane, in this window's physical pixels (at OvCamera.Identity).
    void PlaceLive()
    {
        if (_thumbs == null) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var (tab, world) in _live)
        {
            var r = OvCamera.Identity.Map(new OvRect(world.X + Inset, world.Y + Inset,
                Math.Max(0, world.W - 2 * Inset), Math.Max(0, world.H - 2 * Inset)));
            int Px(double v, double s) => (int)Math.Round(v * s);
            _thumbs.Place(tab, Px(r.X, dpi.DpiScaleX), Px(r.Y, dpi.DpiScaleY), Px(r.Right, dpi.DpiScaleX), Px(r.Bottom, dpi.DpiScaleY));
        }
    }

    /// Watches each view in _all now (and no longer one that's gone): its tabs, tab titles/icons, and its active tab.
    void Watch()
    {
        foreach (var v in _views) { v.Tabs.CollectionChanged -= OnTabs; v.PropertyChanged -= OnView; }
        foreach (var t in _watchedTabs) t.PropertyChanged -= OnTab;
        _views.Clear();
        _watchedTabs.Clear();
        if (_closed) return;
        _views.AddRange(_all);
        foreach (var v in _views) { v.Tabs.CollectionChanged += OnTabs; v.PropertyChanged += OnView; }
        SyncWatchedTabs();
    }

    void SyncWatchedTabs()
    {
        if (_closed) return;
        var current = _views.SelectMany(v => v.Tabs).ToHashSet();
        foreach (var t in _watchedTabs.Where(t => !current.Contains(t)).ToList()) { t.PropertyChanged -= OnTab; _watchedTabs.Remove(t); }
        foreach (var t in current) if (_watchedTabs.Add(t)) t.PropertyChanged += OnTab;
    }

    bool ShouldDeferTabRedraw() => _overflowMenu is { IsOpen: true } || _mouseDown || Mouse.LeftButton == MouseButtonState.Pressed;

    void FlushDeferredDraw()
    {
        if (!_deferredDraw || _closed || _leaving || ShouldDeferTabRedraw()) return;
        _deferredDraw = false;
        DrawSoon();
    }

    void OnTab(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (e.PropertyName is nameof(TabBase.Title) or nameof(TabBase.Icon))
        {
            _stateVersion++;
            if (ShouldDeferTabRedraw()) { _deferredDraw = true; return; }
            DrawSoon();
        }
    }

    /// A view was added, deleted or moved: its tile follows. A deleted view's tabs leave with it (OnTabs drops their
    /// pictures as they go; Draw unregisters the rest).
    void OnViews(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed) return;
        if (_all.Count == 0 && !_leaving) { Close(); return; }
        _stateVersion++;
        Watch();
        Draw();
    }

    void OnView(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Workspace.ActiveTab) or nameof(Workspace.Name) or nameof(Workspace.Layout) or nameof(Workspace.Colour))
        {
            _stateVersion++;
            DrawSoon();
        }
    }

    /// A tab left a view: drop its live picture at once, then draw again (its pane shows the next tab, or none). A tab
    /// added or reordered: draw again soon (it may now be a pane's first tab).
    void OnTabs(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed) return;
        SyncWatchedTabs();
        _stateVersion++;
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Move) { DrawSoon(); return; }
        foreach (var (tab, _) in _live.ToList())
            if (!_views.Any(v => v.Tabs.Contains(tab))) _thumbs?.Unregister(tab);
        Draw();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        CloseOverflowMenu();
        _all.CollectionChanged -= OnViews;
        Watch();
        _thumbs?.Dispose();
        _thumbs = null;
        _live.Clear();
        if (Current == this) Current = null;
        base.OnClosed(e);
        // A landing switches view once closed (a deactivate cleared _landed: no switch).
        var landed = _landed;
        _landed = null;
        landed?.Invoke();
    }
}
