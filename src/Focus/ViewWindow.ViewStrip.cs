using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using FocusApp.Tasks;

namespace FocusApp;

/// Inline compact [● Name] view pills in TopRow: one-click switch, double-click active pill to rename,
/// hover-intent tab peek popup, middle-click close, right-click options, and tab-drag drop targets.
public partial class ViewWindow
{
    readonly List<(Workspace View, Button Pill, Border Chrome)> _stripPills = [];
    readonly HashSet<Workspace> _stripViews = [];
    readonly HashSet<TabBase> _stripTabs = [];
    readonly DispatcherTimer _peekOpen = new() { Interval = TimeSpan.FromMilliseconds(ViewStripRules.HoverOpenMs) };
    readonly DispatcherTimer _peekClose = new() { Interval = TimeSpan.FromMilliseconds(ViewStripRules.HoverCloseMs) };
    readonly DispatcherTimer _peekWatch = new() { Interval = TimeSpan.FromMilliseconds(ViewStripRules.HoverWatchMs) };
    Popup? _peekPopup;
    Border? _peekCard;
    Workspace? _peekView, _peekPendingView, _stripDropTarget, _activePillPress;
    Button? _peekAnchor, _peekPendingPill;
    ContextMenu? _openStripMenu;
    int _lastPillSlotBudget = -1;
    bool _stripDirty, _rebuildingStrip;

    static readonly ControlTemplate StripPillTemplate = MakeHoverTemplate(14, "Subtle", overlay: true);
    static readonly ControlTemplate PeekRowTemplate = MakeHoverTemplate(6, "MenuHover", overlay: false);
    static readonly Style PeekRowStyle = MakePeekRowStyle();

    void InitViewStrip()
    {
        _peekOpen.Tick += PeekOpen_Tick;
        _peekClose.Tick += PeekClose_Tick;
        _peekWatch.Tick += PeekWatch_Tick;
        _workspaces.CollectionChanged += Strip_CollectionChanged;
        void HidePeek(object? _, EventArgs __) => HideViewStripPeek();
        void RefreshBudgetIfChanged()
        {
            if (!_closed && ViewStripRules.MaxInlinePills(ActualWidth, ExtraViewStripChromeWidth(), _views.ShowingAll) != _lastPillSlotBudget)
                ScheduleViewStripRefresh();
        }
        void OnSizeChanged(object? _, SizeChangedEventArgs __) { HideViewStripPeek(); RefreshBudgetIfChanged(); }
        void OnChromeVisibilityChanged(object? _, DependencyPropertyChangedEventArgs __) => RefreshBudgetIfChanged();
        void OnForegroundChanged(IntPtr fg)
        {
            if (_peekPopup?.IsOpen == true || _peekPendingView != null)
                HideViewStripPeek();
        }
        _views.ForegroundChanged += OnForegroundChanged;
        _views.ActiveTaskChanged += RefreshBudgetIfChanged;
        Theme.Changed += ScheduleViewStripRefresh;
        Deactivated += HidePeek;
        LocationChanged += HidePeek;
        SizeChanged += OnSizeChanged;
        UpdatePillButton.IsVisibleChanged += OnChromeVisibilityChanged;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) HideViewStripPeek(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) HideViewStripPeek(); };
        PreviewMouseDown += (_, e) => { if (_peekPopup?.IsOpen == true && _peekCard != null && !IsDescendantOf(e.OriginalSource as DependencyObject, _peekCard)) HideViewStripPeek(); };
        Closed += (_, _) =>
        {
            _closed = true;
            _workspaces.CollectionChanged -= Strip_CollectionChanged;
            _views.ForegroundChanged -= OnForegroundChanged;
            _views.ActiveTaskChanged -= RefreshBudgetIfChanged;
            Theme.Changed -= ScheduleViewStripRefresh;
            SizeChanged -= OnSizeChanged;
            UpdatePillButton.IsVisibleChanged -= OnChromeVisibilityChanged;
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
        if (e.PropertyName is nameof(Workspace.Name) or nameof(Workspace.Colour) or nameof(Workspace.Parked))
            ScheduleViewStripRefresh();
        else if (e.PropertyName is nameof(Workspace.ActiveTab) or nameof(TabBase.Title) or nameof(TabBase.Icon) or nameof(TabBase.IsClosed) or nameof(TabBase.HelperStopped)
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

    /// Static estimates of window-level optional TopRow chrome (never reads ActualWidth or per-view
    /// task/email visibility, so inline pill count stays stable across view switches and never oscillates
    /// with global pins or email strip clamping).
    double ExtraViewStripChromeWidth() =>
        (ActiveTaskDisplay.FindLinkedView(_views.ActiveTask, _workspaces) != null ? 172 : 0)
        + (UpdatePillButton.Visibility == Visibility.Visible ? 86 : 0);

    void RefreshViewStrip()
    {
        if (_closed) return;
        if (!_tabDrag) _stripDropTarget = null;
        if (_views.ShowingAll || _activePillPress != _ws) _activePillPress = null;
        var extra = ExtraViewStripChromeWidth();
        _lastPillSlotBudget = ViewStripRules.MaxInlinePills(ActualWidth, extra, _views.ShowingAll);
        var (visible, overflow) = ViewStripRules.SelectVisibleViews(ActualWidth, _workspaces, _ws, _views.ShowingAll, extra);
        if (_peekView != null && !visible.Contains(_peekView)) HideViewStripPeek();
        if (_peekPendingView != null && !visible.Contains(_peekPendingView)) { _peekOpen.Stop(); (_peekPendingView, _peekPendingPill) = (null, null); }
        ViewStripPanel.Visibility = visible.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _rebuildingStrip = true;
        try
        {
            ViewStripPanel.Children.Clear();
            _stripPills.Clear();
            foreach (var v in visible)
            {
                var (pill, chrome) = BuildViewStripPill(v);
                _stripPills.Add((v, pill, chrome));
                ViewStripPanel.Children.Add(pill);
                if (_peekPendingView == v) _peekPendingPill = pill;
                if (_peekPopup?.IsOpen == true && _peekView == v) { _peekAnchor = pill; _peekPopup.PlacementTarget = pill; PopulatePeekCard(v); }
            }
        }
        finally { _rebuildingStrip = false; }
        SyncPillMenuButton(overflow);
        RefreshGlobalPinsIfBudgetChanged();
    }

    void SyncPillMenuButton(int overflowCount)
    {
        var label = ViewStripRules.OverflowLabel(_views.ShowingAll, _workspaces.Count, overflowCount);
        PillLabel.Text = label;
        PillLabel.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Pill.Tag = label.Length > 0 ? "Badged" : null;
        AutomationProperties.SetName(Pill,
            _views.ShowingAll ? "Not focused: all windows are showing. Pick a view"
            : _workspaces.Count == 0 ? "No views"
            : overflowCount > 0 ? $"{overflowCount} more {(overflowCount == 1 ? "view" : "views")}. All views menu"
            : _ws != null ? $"View: {_ws.Name}. All views menu" : "All views");
    }

    (Button Pill, Border Chrome) BuildViewStripPill(Workspace v)
    {
        var active = v == _ws && !_views.ShowingAll;
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        if (TryBrush(v.Colour) is { } brush) dot.Fill = brush; else dot.SetResourceReference(Shape.FillProperty, "Accent");
        row.Children.Add(dot);
        row.Children.Add(StripText(v.Name, 12.5, "Fg", active ? FontWeights.SemiBold : FontWeights.Normal, maxWidth: 76));

        var tabCount = _views.OrderedViewTabs(v).Count;
        var chrome = new Border { Height = 28, CornerRadius = new CornerRadius(14), Padding = new Thickness(9, 0, 9, 0), SnapsToDevicePixels = true, Child = row };
        ApplyPillVisual(chrome, active, _tabDrag && v == _stripDropTarget);
        var pill = new Button { Tag = v, Content = chrome, Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, Focusable = false, IsTabStop = false, Opacity = !SystemParameters.HighContrast && v.Parked ? 0.55 : 1.0, Template = StripPillTemplate };
        AutomationProperties.SetName(pill, v.Name);
        AutomationProperties.SetHelpText(pill, ViewStripRules.AccessibleHelp(v.Name, tabCount, v.Parked));
        pill.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 1) { _activePillPress = v == _ws && !_views.ShowingAll ? v : null; return; }
            if (ViewStripRules.ShouldBeginActivePillRename(e.ClickCount, _ws, v, _activePillPress, _views.ShowingAll))
            {
                _activePillPress = null;
                e.Handled = true;
                HideViewStripPeek();
                BeginRename();
            }
            else _activePillPress = null;
        };
        pill.Click += (_, _) =>
        {
            HideViewStripPeek();
            if (v != _ws || _views.ShowingAll) _views.Open(v, "view strip");
        };
        pill.PreviewMouseDown += (_, e) => { if (e.ChangedButton != MouseButton.Middle) return; e.Handled = true; HideViewStripPeek(); if (ViewStripRules.CanMiddleClickClose(_workspaces.Count)) Dispatcher.BeginInvoke(() => _views.CloseViewNow(v)); };
        pill.MouseRightButtonUp += (_, e) => { e.Handled = true; HideViewStripPeek(); ShowViewStripPillMenu(v, pill); };
        pill.MouseEnter += (_, _) => OnStripPillEnter(v, pill);
        pill.MouseLeave += (_, _) => OnStripPillLeave(v);
        return (pill, chrome);
    }

    static void ApplyPillVisual(Border chrome, bool active, bool dropLit)
    {
        if (dropLit)
        {
            chrome.SetResourceReference(Border.BackgroundProperty, "SubtleDeep");
            chrome.SetResourceReference(Border.BorderBrushProperty, "Accent");
            chrome.BorderThickness = new Thickness(2);
        }
        else if (active)
        {
            chrome.SetResourceReference(Border.BackgroundProperty, "Content");
            chrome.SetResourceReference(Border.BorderBrushProperty, SystemParameters.HighContrast ? "Accent" : "Stroke");
            chrome.BorderThickness = new Thickness(SystemParameters.HighContrast ? 2 : 1);
        }
        else
        {
            chrome.Background = Brushes.Transparent;
            chrome.BorderBrush = Brushes.Transparent;
            chrome.BorderThickness = new Thickness(1);
        }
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
        var g = StripText(tab.FallbackGlyph, size - 2, null, margin: new Thickness(0, 0, 2, 0));
        (g.Width, g.TextAlignment) = (size, TextAlignment.Center);
        g.SetResourceReference(TextBlock.FontFamilyProperty, "Glyphs");
        return g;
    }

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
        OpenStripMenu(menu);
    }

    void OpenStripMenu(ContextMenu menu) { _openStripMenu = menu; menu.Closed += (_, _) => { if (ReferenceEquals(_openStripMenu, menu)) _openStripMenu = null; }; menu.IsOpen = true; }

    IntPtr PeekHwnd() => _peekCard != null && PresentationSource.FromVisual(_peekCard) is HwndSource hs ? hs.Handle : IntPtr.Zero;

    static bool IsPointOnWindow(Native.POINT p, IntPtr targetHwnd) =>
        targetHwnd != IntPtr.Zero
        && Native.WindowFromPoint(p) is var hit && hit != IntPtr.Zero
        && (hit == targetHwnd || (Native.GetPid(hit) == (uint)Environment.ProcessId && Native.Root(hit) == targetHwnd));

    static bool IsCursorOverExposed(FrameworkElement? el, Native.POINT p, IntPtr expectedRoot) =>
        el != null && el.IsVisible && Contains(el, p.X, p.Y) && IsPointOnWindow(p, expectedRoot);

    bool IsCursorOnExposedPill(Button? pill) =>
        pill != null && Native.GetCursorPos(out var p) && IsCursorOverExposed(pill, p, _hwnd);

    bool IsCursorOnExposedPeekOrAnchor(Native.POINT p) =>
        IsCursorOverExposed(_peekAnchor, p, _hwnd)
        || (PeekHwnd() is var ph && ph != IntPtr.Zero && IsCursorOverExposed(_peekCard, p, ph));

    bool IsCursorOnExposedPeekOrAnchor() =>
        Native.GetCursorPos(out var p) && IsCursorOnExposedPeekOrAnchor(p);

    bool CanOpenViewStripPeek(Button pill) => ViewStripRules.ShouldOpenPeek(
        ViewStripPanel.IsVisible && !_renaming && IsVisible && WindowState != WindowState.Minimized,
        _tabDrag,
        _openStripMenu != null || Pill.ContextMenu?.IsOpen == true,
        IsCursorOnExposedPill(pill),
        IsOverviewOpen,
        _views.SwitcherOpen);

    void OnStripPillEnter(Workspace v, Button pill) { if (!CanOpenViewStripPeek(pill)) return; _peekClose.Stop(); if (_peekPopup?.IsOpen == true && _peekView == v) return; (_peekPendingView, _peekPendingPill) = (v, pill); _peekOpen.Stop(); _peekOpen.Start(); }
    void OnStripPillLeave(Workspace v) { if (_rebuildingStrip) return; if (_peekPendingView == v) { _peekOpen.Stop(); (_peekPendingView, _peekPendingPill) = (null, null); } if (_peekPopup?.IsOpen == true) { _peekClose.Stop(); _peekClose.Start(); } }

    void PeekOpen_Tick(object? sender, EventArgs e)
    {
        _peekOpen.Stop();
        var (v, pill) = (_peekPendingView, _peekPendingPill);
        (_peekPendingView, _peekPendingPill) = (null, null);
        if (v == null || pill == null || !_workspaces.Contains(v) || !CanOpenViewStripPeek(pill)) return;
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
        _peekWatch.Start();
    }

    void PeekWatch_Tick(object? sender, EventArgs e)
    {
        if (_closed || _peekPopup?.IsOpen != true) { _peekWatch.Stop(); return; }
        var canStayOpen = ViewStripRules.ShouldKeepPeekOpen(
            ViewStripPanel.IsVisible && !_renaming && IsVisible && WindowState != WindowState.Minimized,
            _tabDrag,
            _openStripMenu != null || Pill.ContextMenu?.IsOpen == true,
            IsOverviewOpen,
            _views.SwitcherOpen);
        if (!canStayOpen || !Native.GetCursorPos(out var p)) { HideViewStripPeek(); return; }
        var cursorInBounds = (_peekAnchor != null && Contains(_peekAnchor, p.X, p.Y))
            || (_peekCard != null && Contains(_peekCard, p.X, p.Y))
            || (_peekPendingPill != null && Contains(_peekPendingPill, p.X, p.Y));
        var cursorExposed = cursorInBounds
            && (IsCursorOnExposedPeekOrAnchor(p) || IsCursorOverExposed(_peekPendingPill, p, _hwnd));
        switch (ViewStripRules.DecidePeekWatch(canStayOpen, cursorExposed, cursorInBounds))
        {
            case PeekWatchAction.Keep: _peekClose.Stop(); break;
            case PeekWatchAction.StartClose: if (!_peekClose.IsEnabled) _peekClose.Start(); break;
            case PeekWatchAction.HideNow: HideViewStripPeek(); break;
        }
    }

    void PeekClose_Tick(object? sender, EventArgs e)
    {
        _peekClose.Stop();
        if (IsCursorOnExposedPeekOrAnchor() || IsCursorOnExposedPill(_peekPendingPill)) return;
        HideViewStripPeek();
    }

    void HideViewStripPeek()
    {
        _peekOpen.Stop();
        _peekClose.Stop();
        _peekWatch.Stop();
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
        var icon = MakeCachedTabIcon(tab, 16);
        Grid.SetColumn(icon, 1);
        row.Children.Add(icon);
        var label = StripText(string.IsNullOrWhiteSpace(tab.Title) ? "(untitled)" : tab.Title, 12.5, null, isCurrent ? FontWeights.SemiBold : FontWeights.Normal, margin: new Thickness(4, 0, 4, 0), opacity: !SystemParameters.HighContrast && (tab.IsClosed || tab.HelperStopped) ? 0.55 : 1.0);
        Grid.SetColumn(label, 2);
        row.Children.Add(label);
        var btn = new Button { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 0, 6, 0), Cursor = Cursors.Hand, Focusable = false, Style = PeekRowStyle };
        btn.Click += (_, _) => { HideViewStripPeek(); _views.PickTab(v, tab, "view strip"); };
        return btn;
    }

    bool ViewStripDropAt(IReadOnlyList<TabBase> tabs, Native.POINT p)
    {
        if (!ViewStripPanel.IsVisible || _renaming || _ws is not { } ws || !Contains(ViewStripPanel, p.X, p.Y)) return false;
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

    void SetViewStripDropTarget(Workspace? target) { if (_stripDropTarget == target) return; _stripDropTarget = target; foreach (var (v, _, c) in _stripPills) ApplyPillVisual(c, v == _ws && !_views.ShowingAll, v == _stripDropTarget); }
    void ClearViewStripDropTarget() => SetViewStripDropTarget(null);
    /// Clears drop highlight without clearing _stripDropTarget (EndDrag calls DragZones(false) right before Drop).
    void HideViewStripDropHighlight() { foreach (var (v, _, c) in _stripPills) ApplyPillVisual(c, v == _ws && !_views.ShowingAll, dropLit: false); }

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
        if (overlay) { var grid = new FrameworkElementFactory(typeof(Grid)); grid.SetValue(Panel.BackgroundProperty, Brushes.Transparent); bd.SetResourceReference(Border.BackgroundProperty, hoverKey); bd.SetValue(UIElement.OpacityProperty, 0.0); bd.SetValue(UIElement.IsHitTestVisibleProperty, false); grid.AppendChild(bd); grid.AppendChild(cp); tpl.VisualTree = grid; t.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, "Bd")); }
        else { bd.SetValue(Border.BackgroundProperty, Brushes.Transparent); bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty)); bd.AppendChild(cp); tpl.VisualTree = bd; t.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(hoverKey), "Bd")); t.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("MenuHoverFg"))); }
        tpl.Triggers.Add(t);
        tpl.Seal();
        return tpl;
    }

    static Style MakePeekRowStyle()
    {
        var s = new Style(typeof(Button));
        s.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("Fg")));
        s.Setters.Add(new Setter(Control.TemplateProperty, PeekRowTemplate));
        s.Seal();
        return s;
    }
}
