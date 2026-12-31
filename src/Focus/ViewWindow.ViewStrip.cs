using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FocusApp;

/// Compact always-visible view strip above TopRow (Row 0): one-click switch, cached icon preview,
/// hover-intent tab peek popup, middle-click close, right-click options, and tab-drag drop targets.
public partial class ViewWindow
{
    readonly List<(Workspace View, Button Pill, Border Chrome)> _stripPills = [];
    readonly HashSet<Workspace> _stripViews = [];
    readonly HashSet<TabBase> _stripTabs = [];
    readonly DispatcherTimer _peekOpen = new() { Interval = TimeSpan.FromMilliseconds(ViewStripRules.HoverOpenMs) };
    readonly DispatcherTimer _peekClose = new() { Interval = TimeSpan.FromMilliseconds(ViewStripRules.HoverCloseMs) };
    Popup? _peekPopup;
    Border? _peekCard;
    Workspace? _peekView, _peekPendingView, _stripDropTarget;
    Button? _peekAnchor, _peekPendingPill;
    ContextMenu? _openStripMenu;
    bool _stripDirty, _rebuildingStrip;

    static readonly ControlTemplate StripPillTemplate = MakeHoverTemplate(12, "SubtleDeep", overlay: true);
    static readonly ControlTemplate PeekRowTemplate = MakeHoverTemplate(6, "MenuHover", overlay: false);

    void InitViewStrip()
    {
        _peekOpen.Tick += PeekOpen_Tick;
        _peekClose.Tick += PeekClose_Tick;
        _workspaces.CollectionChanged += Strip_CollectionChanged;
        void OnSetting() => Dispatcher.BeginInvoke(ScheduleViewStripRefresh);
        void HidePeek(object? _, EventArgs __) => HideViewStripPeek();
        void OnForegroundChanged(IntPtr fg)
        {
            if ((_peekPopup?.IsOpen == true || _peekPendingView != null)
                && (IsOverviewOpen || _views.SwitcherOpen || (fg != _hwnd && OwnsForeground() != true)))
                HideViewStripPeek();
        }
        Settings.ViewStripChanged += OnSetting;
        Settings.ReadLateMerged += OnSetting;
        _views.ForegroundChanged += OnForegroundChanged;
        Deactivated += HidePeek;
        LocationChanged += HidePeek;
        SizeChanged += HidePeek;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) HideViewStripPeek(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) HideViewStripPeek(); };
        PreviewMouseDown += (_, e) => { if (_peekPopup?.IsOpen == true && _peekCard != null && !IsDescendantOf(e.OriginalSource as DependencyObject, _peekCard)) HideViewStripPeek(); };
        Closed += (_, _) =>
        {
            _closed = true;
            _workspaces.CollectionChanged -= Strip_CollectionChanged;
            Settings.ViewStripChanged -= OnSetting;
            Settings.ReadLateMerged -= OnSetting;
            _views.ForegroundChanged -= OnForegroundChanged;
            HideViewStripPeek();
            foreach (var v in _stripViews) { v.PropertyChanged -= Strip_PropertyChanged; v.Tabs.CollectionChanged -= Strip_CollectionChanged; }
            foreach (var t in _stripTabs) t.PropertyChanged -= Strip_PropertyChanged;
            _stripViews.Clear();
            _stripTabs.Clear();
        };
        SyncStripWatchers();
        RefreshViewStrip();
    }

    void Strip_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) { SyncStripWatchers(); ScheduleViewStripRefresh(); }

    void Strip_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Workspace.Name) or nameof(Workspace.Colour) or nameof(Workspace.Parked) or nameof(TabBase.Icon))
            ScheduleViewStripRefresh();
        else if (e.PropertyName is nameof(Workspace.ActiveTab) or nameof(TabBase.Title) or nameof(TabBase.IsClosed) or nameof(TabBase.HelperStopped)
            && !_closed && _peekPopup?.IsOpen == true && _peekView is { } pv && (ReferenceEquals(sender, pv) || (sender is TabBase tb && pv.Tabs.Contains(tb))))
            PopulatePeekCard(pv);
    }

    void SyncStripWatchers()
    {
        if (_closed) return;
        var views = _workspaces.ToHashSet();
        foreach (var v in _stripViews.Where(v => !views.Contains(v)).ToList()) { v.PropertyChanged -= Strip_PropertyChanged; v.Tabs.CollectionChanged -= Strip_CollectionChanged; _stripViews.Remove(v); }
        foreach (var v in _workspaces) if (_stripViews.Add(v)) { v.PropertyChanged += Strip_PropertyChanged; v.Tabs.CollectionChanged += Strip_CollectionChanged; }
        var tabs = _workspaces.SelectMany(v => v.Tabs).ToHashSet();
        foreach (var t in _stripTabs.Where(t => !tabs.Contains(t)).ToList()) { t.PropertyChanged -= Strip_PropertyChanged; _stripTabs.Remove(t); }
        foreach (var t in tabs) if (_stripTabs.Add(t)) t.PropertyChanged += Strip_PropertyChanged;
    }

    void ScheduleViewStripRefresh()
    {
        if (_closed || _stripDirty) return;
        _stripDirty = true;
        Dispatcher.BeginInvoke(() => { _stripDirty = false; RefreshViewStrip(); }, DispatcherPriority.Loaded);
    }

    void RefreshViewStrip()
    {
        if (_closed) return;
        if (!_tabDrag) _stripDropTarget = null;
        if (!ViewStripRules.ShouldShow(Settings.Current.ShowViewStrip, _workspaces.Count))
        {
            HideViewStripPeek();
            ClearViewStripDropTarget();
            ViewStripRow.Visibility = Visibility.Collapsed;
            ViewStripPanel.Children.Clear();
            _stripPills.Clear();
            return;
        }
        if (_peekView != null && !_workspaces.Contains(_peekView)) HideViewStripPeek();
        if (_peekPendingView != null && !_workspaces.Contains(_peekPendingView)) { _peekOpen.Stop(); (_peekPendingView, _peekPendingPill) = (null, null); }
        ViewStripRow.Visibility = Visibility.Visible;
        _rebuildingStrip = true;
        try
        {
            ViewStripPanel.Children.Clear();
            _stripPills.Clear();
            foreach (var v in _workspaces)
            {
                var (pill, chrome) = BuildViewStripPill(v);
                _stripPills.Add((v, pill, chrome));
                ViewStripPanel.Children.Add(pill);
                if (_peekPendingView == v) _peekPendingPill = pill;
                if (_peekPopup?.IsOpen == true && _peekView == v) { _peekAnchor = pill; _peekPopup.PlacementTarget = pill; PopulatePeekCard(v); }
            }
        }
        finally { _rebuildingStrip = false; }
    }

    (Button Pill, Border Chrome) BuildViewStripPill(Workspace v)
    {
        var active = v == _ws;
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        if (TryBrush(v.Colour) is { } brush) dot.Fill = brush; else dot.SetResourceReference(Shape.FillProperty, "Accent");
        row.Children.Add(dot);
        row.Children.Add(StripText(v.Name, 12, "Fg", active ? FontWeights.SemiBold : FontWeights.Normal, maxWidth: 140));

        // Read ONLY cached tab.Icon / tab.FallbackGlyph — never call Win32.
        var tabs = _views.OrderedViewTabs(v);
        if (tabs.Count > 0)
        {
            var preview = ViewStripRules.SliceIcons(tabs);
            var icons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            foreach (var tab in preview.Items) icons.Children.Add(MakeCachedTabIcon(tab, 13));
            if (preview.Overflow > 0) icons.Children.Add(StripText(ViewStripRules.OverflowText(preview.Overflow), 10.5, "Muted", margin: new Thickness(1, 0, 0, 0)));
            row.Children.Add(icons);
        }

        var chrome = new Border { Height = 24, CornerRadius = new CornerRadius(12), Padding = new Thickness(8, 0, 8, 0), SnapsToDevicePixels = true, Child = row };
        ApplyPillVisual(chrome, active, _tabDrag && v == _stripDropTarget);
        var pill = new Button { Tag = v, Content = chrome, Margin = new Thickness(0, 0, 5, 0), Cursor = Cursors.Hand, Focusable = false, IsTabStop = false, Opacity = v.Parked ? 0.55 : 1.0, Template = StripPillTemplate };
        AutomationProperties.SetName(pill, v.Name);
        AutomationProperties.SetHelpText(pill, ViewStripRules.AccessibleHelp(v.Name, tabs.Count, v.Parked));
        pill.Click += (_, _) => { HideViewStripPeek(); _views.Open(v, "view strip"); };
        pill.PreviewMouseDown += (_, e) => { if (e.ChangedButton != MouseButton.Middle) return; e.Handled = true; HideViewStripPeek(); if (ViewStripRules.CanMiddleClickClose(_workspaces.Count)) Dispatcher.BeginInvoke(() => _views.CloseViewNow(v)); };
        pill.MouseRightButtonUp += (_, e) => { e.Handled = true; HideViewStripPeek(); ShowViewStripPillMenu(v, pill); };
        pill.MouseEnter += (_, _) => OnStripPillEnter(v, pill);
        pill.MouseLeave += (_, _) => OnStripPillLeave(v);
        return (pill, chrome);
    }

    static void ApplyPillVisual(Border chrome, bool active, bool dropLit)
    {
        chrome.SetResourceReference(Border.BackgroundProperty, dropLit ? "SubtleDeep" : active ? "Content" : "Subtle");
        chrome.SetResourceReference(Border.BorderBrushProperty, dropLit || active ? "Accent" : "Stroke");
        chrome.BorderThickness = new Thickness(dropLit ? 2 : active ? 1.5 : 1);
    }

    static TextBlock StripText(string text, double size, string? fgKey, FontWeight? weight = null, double maxWidth = double.PositiveInfinity, Thickness margin = default, double opacity = 1)
    {
        var tb = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, MaxWidth = maxWidth, Margin = margin, Opacity = opacity, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (fgKey != null) tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        return tb;
    }

    static UIElement MakeCachedTabIcon(TabBase tab, double size)
    {
        if (tab.Icon is { } src) { var img = new Image { Source = src, Width = size, Height = size, Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center }; RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality); return img; }
        var g = StripText(tab.FallbackGlyph, size - 2, "Muted", margin: new Thickness(0, 0, 2, 0));
        (g.Width, g.TextAlignment) = (size, TextAlignment.Center);
        g.SetResourceReference(TextBlock.FontFamilyProperty, "Glyphs");
        return g;
    }

    void ViewStrip_PreviewMouseWheel(object sender, MouseWheelEventArgs e) { if (ViewStripScroller.ScrollableWidth <= 0) return; HideViewStripPeek(); ViewStripScroller.ScrollToHorizontalOffset(ViewStripScroller.HorizontalOffset - e.Delta * 0.5); e.Handled = true; }
    void ViewStrip_MouseRightButtonUp(object sender, MouseButtonEventArgs e) { e.Handled = true; ShowViewStripBackgroundMenu(); }
    void ShowViewStripBackgroundMenu() { HideViewStripPeek(); var m = new ContextMenu { Placement = PlacementMode.MousePoint }; AddHideViewStripItem(m); OpenStripMenu(m); }

    void ShowViewStripPillMenu(Workspace v, Button pill)
    {
        var menu = new ContextMenu { PlacementTarget = pill, Placement = PlacementMode.Bottom };
        if (v == _ws) AddViewOptions(menu, v, withPark: true);
        else
        {
            static MenuItem Item(string h, Action run, bool on = true) { var m = new MenuItem { Header = h, IsEnabled = on }; m.Click += (_, _) => run(); return m; }
            menu.Items.Add(Item(v.Parked ? "Resume view" : "Switch to view", () => _views.Open(v, "view strip")));
            var colour = new MenuItem { Header = "Colour" };
            foreach (var (name, hex) in ViewColours.Palette) { var c = new MenuItem { Header = Dot(hex, name), IsChecked = ViewColours.Normalize(v.Colour) == hex }; AutomationProperties.SetName(c, name); c.Click += (_, _) => { v.Colour = hex; _views.Save(); }; colour.Items.Add(c); }
            menu.Items.Add(colour);
            if (!v.Parked) menu.Items.Add(Item("Park view", () => Dispatcher.BeginInvoke(() => _views.Park(v)), _views.CanPark(v)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Close view", () => Dispatcher.BeginInvoke(() => _views.CloseViewNow(v)), _workspaces.Count >= 1));
            if (!v.Parked && CloseViewWindowsRule.ShowMenuItem(v.Tabs.Any(t => t is WindowTab { CanCloseWindow: true, Released: false }), v.Parked))
                menu.Items.Add(Item(CloseNames.CloseViewAndWindows, () => Dispatcher.BeginInvoke(() => _ = _views.CloseViewAndWindowsAsync(v)), _workspaces.Count >= 1));
        }
        menu.Items.Add(new Separator());
        AddHideViewStripItem(menu);
        OpenStripMenu(menu);
    }

    static void AddHideViewStripItem(ContextMenu menu) { var h = new MenuItem { Header = "Hide view strip" }; h.Click += (_, _) => { Settings.Current.ShowViewStrip = false; Settings.Current.Save(); }; menu.Items.Add(h); }
    void OpenStripMenu(ContextMenu menu) { _openStripMenu = menu; menu.Closed += (_, _) => { if (ReferenceEquals(_openStripMenu, menu)) _openStripMenu = null; }; menu.IsOpen = true; }
    bool CanOpenViewStripPeek() => ViewStripRules.ShouldOpenPeek(ViewStripRow.Visibility == Visibility.Visible, _tabDrag, _openStripMenu != null, OwnsForeground() == true, IsOverviewOpen, _views.SwitcherOpen);

    void OnStripPillEnter(Workspace v, Button pill) { if (!CanOpenViewStripPeek()) return; _peekClose.Stop(); if (_peekPopup?.IsOpen == true && _peekView == v) return; (_peekPendingView, _peekPendingPill) = (v, pill); _peekOpen.Stop(); _peekOpen.Start(); }
    void OnStripPillLeave(Workspace v) { if (_rebuildingStrip) return; if (_peekPendingView == v) { _peekOpen.Stop(); (_peekPendingView, _peekPendingPill) = (null, null); } if (_peekPopup?.IsOpen == true) { _peekClose.Stop(); _peekClose.Start(); } }

    void PeekOpen_Tick(object? sender, EventArgs e)
    {
        _peekOpen.Stop();
        var (v, pill) = (_peekPendingView, _peekPendingPill);
        (_peekPendingView, _peekPendingPill) = (null, null);
        if (v == null || pill == null || !(pill.IsMouseOver || (Native.GetCursorPos(out var cur) && Contains(pill, cur.X, cur.Y))) || !_workspaces.Contains(v) || !CanOpenViewStripPeek()) return;
        if (_peekPopup == null)
        {
            _peekCard = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(6), MinWidth = 220, MaxWidth = 340, Margin = new Thickness(10, 4, 10, 12), SnapsToDevicePixels = true, Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Direction = 270, Color = Colors.Black, Opacity = 0.22 } };
            _peekCard.SetResourceReference(Border.BackgroundProperty, "Content");
            _peekCard.SetResourceReference(Border.BorderBrushProperty, "Stroke");
            _peekCard.MouseEnter += (_, _) => _peekClose.Stop();
            _peekCard.MouseLeave += (_, _) => { _peekClose.Stop(); _peekClose.Start(); };
            _peekPopup = new Popup { AllowsTransparency = true, StaysOpen = true, Placement = PlacementMode.Bottom, VerticalOffset = 2, Focusable = false, Child = _peekCard };
        }
        (_peekView, _peekAnchor) = (v, pill);
        PopulatePeekCard(v);
        _peekPopup.PlacementTarget = pill;
        _peekPopup.IsOpen = true;
    }

    void PeekClose_Tick(object? sender, EventArgs e)
    {
        _peekClose.Stop();
        if (_peekCard?.IsMouseOver == true || _peekAnchor?.IsMouseOver == true) return;
        if (Native.GetCursorPos(out var p) && ((_peekCard != null && Contains(_peekCard, p.X, p.Y)) || (_peekAnchor != null && Contains(_peekAnchor, p.X, p.Y)))) return;
        HideViewStripPeek();
    }

    void HideViewStripPeek()
    {
        _peekOpen.Stop();
        _peekClose.Stop();
        (_peekPendingView, _peekPendingPill, _peekView, _peekAnchor) = (null, null, null, null);
        if (_peekPopup != null) { _peekPopup.IsOpen = false; _peekPopup.PlacementTarget = null; }
        if (_peekCard != null) _peekCard.Child = null;
    }

    void PopulatePeekCard(Workspace v)
    {
        if (_peekCard == null) return;
        var root = new StackPanel();
        var tabs = _views.OrderedViewTabs(v);
        var activeTab = v == _ws ? _active : v.ActiveTab;
        var header = new DockPanel { Margin = new Thickness(6, 2, 6, 6) };
        var count = StripText(v.Parked ? "Parked" : tabs.Count == 1 ? "1 tab" : $"{tabs.Count} tabs", 11.5, "Muted");
        DockPanel.SetDock(count, Dock.Right);
        header.Children.Add(count);
        var title = Dot(v.Colour, v.Name);
        if (title.Children.OfType<TextBlock>().FirstOrDefault() is { } tb) (tb.FontWeight, tb.FontSize, tb.MaxWidth, tb.TextTrimming) = (FontWeights.SemiBold, 12.5, 200, TextTrimming.CharacterEllipsis);
        header.Children.Add(title);
        root.Children.Add(header);
        var sep = new Border { Height = 1, Margin = new Thickness(2, 0, 2, 4) };
        sep.SetResourceReference(Border.BackgroundProperty, "Stroke");
        root.Children.Add(sep);
        if (tabs.Count == 0) root.Children.Add(StripText("No tabs in this view", 12, "Muted", margin: new Thickness(8, 6, 8, 6)));
        else
        {
            var list = new StackPanel();
            foreach (var tab in tabs) list.Children.Add(BuildPeekRow(v, tab, tab == activeTab));
            root.Children.Add(new ScrollViewer { MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Content = list });
        }
        _peekCard.Child = root;
    }

    Button BuildPeekRow(Workspace v, TabBase tab, bool isCurrent)
    {
        var row = new Grid { Height = 28 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (isCurrent) { var bar = new Border { Width = 3, Height = 14, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center }; bar.SetResourceReference(Border.BackgroundProperty, "Accent"); row.Children.Add(bar); }
        var icon = MakeCachedTabIcon(tab, 14);
        Grid.SetColumn(icon, 1);
        row.Children.Add(icon);
        var label = StripText(string.IsNullOrWhiteSpace(tab.Title) ? "(untitled)" : tab.Title, 12.5, null, isCurrent ? FontWeights.SemiBold : FontWeights.Normal, margin: new Thickness(4, 0, 4, 0), opacity: tab.IsClosed || tab.HelperStopped ? 0.55 : 1.0);
        Grid.SetColumn(label, 2);
        row.Children.Add(label);
        var btn = new Button { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 0, 6, 0), Cursor = Cursors.Hand, Focusable = false, Template = PeekRowTemplate };
        btn.SetResourceReference(Control.ForegroundProperty, "Fg");
        btn.Click += (_, _) => { HideViewStripPeek(); _views.PickTab(v, tab, "view strip"); };
        return btn;
    }

    bool ViewStripDropAt(IReadOnlyList<TabBase> tabs, Native.POINT p)
    {
        if (!ViewStripRow.IsVisible || _ws is not { } ws || !Contains(ViewStripRow, p.X, p.Y)) return false;
        var target = ViewStripRules.ResolveDropTarget(ws, _stripPills.FirstOrDefault(x => Contains(x.Pill, p.X, p.Y)).View);
        if (target == null || !tabs.Any(ws.Tabs.Contains)) return false;
        SetViewStripDropTarget(target);
        return true;
    }

    bool DropOnViewStrip(IReadOnlyList<TabBase> tabs)
    {
        var to = _stripDropTarget;
        ClearViewStripDropTarget();
        if (to == null || _ws is not { } ws) return false;
        var moving = tabs.Where(ws.Tabs.Contains).ToList();
        if (!ViewStripRules.CanDropTabs(ws, to, moving.Count)) return true;
        MoveToView(ws, moving, to);
        return true;
    }

    void SetViewStripDropTarget(Workspace? target) { if (_stripDropTarget == target) return; _stripDropTarget = target; foreach (var (v, _, c) in _stripPills) ApplyPillVisual(c, v == _ws, v == _stripDropTarget); }
    void ClearViewStripDropTarget() => SetViewStripDropTarget(null);
    /// Clears drop highlight without clearing _stripDropTarget (EndDrag calls DragZones(false) right before Drop).
    void HideViewStripDropHighlight() { foreach (var (v, _, c) in _stripPills) ApplyPillVisual(c, v == _ws, dropLit: false); }
    static Brush? TryBrush(string? hex)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(hex) || new BrushConverter().ConvertFromString(hex) is not SolidColorBrush b) return null;
            b.Freeze();
            return b;
        }
        catch (FormatException) { return null; }
    }
    static bool IsDescendantOf(DependencyObject? src, DependencyObject root) { for (var d = src; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d)) if (ReferenceEquals(d, root)) return true; return false; }

    static ControlTemplate MakeHoverTemplate(double radius, string hoverKey, bool overlay)
    {
        var tpl = new ControlTemplate(typeof(Button));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        var bd = new FrameworkElementFactory(typeof(Border)) { Name = "Bd" };
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        var t = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        if (overlay) { var grid = new FrameworkElementFactory(typeof(Grid)); bd.SetResourceReference(Border.BackgroundProperty, hoverKey); bd.SetValue(UIElement.OpacityProperty, 0.0); bd.SetValue(UIElement.IsHitTestVisibleProperty, false); grid.AppendChild(cp); grid.AppendChild(bd); tpl.VisualTree = grid; t.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "Bd")); }
        else { bd.SetValue(Border.BackgroundProperty, Brushes.Transparent); bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty)); bd.AppendChild(cp); tpl.VisualTree = bd; t.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(hoverKey), "Bd")); t.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("MenuHoverFg"))); }
        tpl.Triggers.Add(t);
        tpl.Seal();
        return tpl;
    }
}
