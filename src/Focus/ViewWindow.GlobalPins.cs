using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FocusApp;

/// Compact icon-only global quick-jump pins strip in TopRow (beside SearchButton):
/// auto-hidden when 0 tabs are pinned; 1-click jump from any view, click again to toggle back, right-click to unpin.
public partial class ViewWindow
{
    readonly List<(Workspace View, TabBase Tab, Button Button, Border Chrome, Border Indicator, FrameworkElement IconHost)> _globalPinButtons = [];
    readonly HashSet<TabBase> _watchedPinTabs = [];
    List<(Workspace View, TabBase Tab)> _globalPinOverflowTabs = [];
    Border? _globalPinOverflowChrome;
    ContextMenu? _globalPinOverflowMenu;
    long _pinOverflowClosedAt;
    bool _globalPinsDirty;
    bool? _pinClickWasForeground;
    int _globalPinTotalCount, _lastVisiblePinCount = -1;
    static readonly ControlTemplate GlobalPinTemplate = MakeGlobalPinTemplate();

    void InitGlobalPins()
    {
        _views.GlobalPinsChanged += ScheduleGlobalPinsRefresh;
        _views.HistoryChanged += SyncGlobalPinVisuals;
        _views.ShowingAllChanged += SyncGlobalPinVisuals;
        FrameworkElement[] watchedChrome = [TaskTimerBadge, TaskActionsPanel, UpdatePillButton, EmailStrip];
        SizeChanged += OnGlobalPinsSizeChanged;
        ViewPillsArea.SizeChanged += OnGlobalPinsSizeChanged;
        EmailStrip.SizeChanged += OnGlobalPinsSizeChanged;
        foreach (var e in watchedChrome) e.IsVisibleChanged += OnGlobalPinsChromeChanged;
        _emailTabs.CollectionChanged += OnGlobalPinsEmailsChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _views.GlobalPinsChanged -= ScheduleGlobalPinsRefresh;
            _views.HistoryChanged -= SyncGlobalPinVisuals;
            _views.ShowingAllChanged -= SyncGlobalPinVisuals;
            SizeChanged -= OnGlobalPinsSizeChanged;
            ViewPillsArea.SizeChanged -= OnGlobalPinsSizeChanged;
            EmailStrip.SizeChanged -= OnGlobalPinsSizeChanged;
            foreach (var e in watchedChrome) e.IsVisibleChanged -= OnGlobalPinsChromeChanged;
            _emailTabs.CollectionChanged -= OnGlobalPinsEmailsChanged;
            foreach (var t in _watchedPinTabs) t.PropertyChanged -= GlobalPinTab_PropertyChanged;
            _watchedPinTabs.Clear();
            _globalPinButtons.Clear();
            _globalPinOverflowTabs.Clear();
            (_globalPinOverflowChrome, _globalPinOverflowMenu) = (null, null);
            GlobalPinsPanel.Children.Clear();
        };
        RefreshGlobalPins();
    }

    void OnGlobalPinsSizeChanged(object? sender, SizeChangedEventArgs e) => RefreshGlobalPinsIfBudgetChanged();
    void OnGlobalPinsChromeChanged(object? sender, DependencyPropertyChangedEventArgs e) => RefreshGlobalPinsIfBudgetChanged();
    void OnGlobalPinsEmailsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RefreshGlobalPinsIfBudgetChanged();

    double EmailNaturalWidth() => _emailTabs.Count > 0 ? Math.Min(180.0, _emailTabs.Count * 32.0) : 180.0;

    void RefreshGlobalPinsIfBudgetChanged()
    {
        if (_closed) return;
        var hasPins = _globalPinTotalCount > 0;
        var avail = AvailableGlobalPinWidth();
        var wantEmailMax = GlobalPinRules.EmailStripMaxWidth(avail, hasPins: hasPins, baseMaxWidth: EmailNaturalWidth());
        if (Math.Abs(EmailTabs.MaxWidth - wantEmailMax) > 0.5
            || (hasPins && GlobalPinRules.VisiblePinCount(avail, _globalPinTotalCount) != _lastVisiblePinCount))
            ScheduleGlobalPinsRefresh();
    }

    double AvailableGlobalPinWidth()
    {
        if (ActualWidth <= 0) return double.NaN;
        static double Outer(FrameworkElement e, double fallback) =>
            e.Visibility == Visibility.Visible ? (e.ActualWidth > 0 ? e.ActualWidth : fallback) + e.Margin.Left + e.Margin.Right : 0;
        var pillsWidth = ViewPillsArea.ActualWidth > 0
            ? ViewPillsArea.ActualWidth
            : Math.Max(ViewPillsArea.MinWidth, _stripPills.Count * 88 + 38);
        var emailOuter = EmailStrip.Visibility == Visibility.Visible
            ? EmailNaturalWidth() + 11 + EmailStrip.Margin.Left + EmailStrip.Margin.Right
            : 0;
        var pinsChrome = _globalPinTotalCount > 0 ? 11 : 0;
        var reserved = ViewStripRules.BaseChromeWidth + ViewStripRules.MinTopSlotWidth
            + pillsWidth + pinsChrome
            + Outer(TaskTimerBadge, 88) + Outer(TaskActionsPanel, 74) + Outer(UpdatePillButton, 84) + emailOuter;
        return ActualWidth - reserved;
    }

    void CapturePinClickForeground()
    {
        _pinClickWasForeground = _mouseActivatePending ? _wasForegroundBeforeClick : OwnsForeground() == true;
        _mouseActivatePending = false;
    }

    void GlobalPinTab_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (e.PropertyName is nameof(TabBase.Icon) or nameof(TabBase.GlobalPin) or nameof(TabBase.Area)) ScheduleGlobalPinsRefresh();
        else if (e.PropertyName is nameof(TabBase.Title) or nameof(TabBase.IsClosed) or nameof(TabBase.HelperStopped) or nameof(TabBase.PopHidden) or nameof(TabBase.PoppedOut)) SyncGlobalPinVisuals();
    }

    void ScheduleGlobalPinsRefresh()
    {
        if (_closed || _globalPinsDirty) return;
        _globalPinsDirty = true;
        Dispatcher.BeginInvoke(() => { _globalPinsDirty = false; if (!_closed) RefreshGlobalPins(); }, DispatcherPriority.Loaded);
    }

    void RefreshGlobalPins()
    {
        if (_closed) return;
        var pinned = _views.GlobalPinnedTabs();
        _globalPinTotalCount = pinned.Count;
        var nextWatched = pinned.Select(p => p.Tab).ToHashSet();
        foreach (var t in _watchedPinTabs.Where(t => !nextWatched.Contains(t)).ToList()) { t.PropertyChanged -= GlobalPinTab_PropertyChanged; _watchedPinTabs.Remove(t); }
        foreach (var t in nextWatched) if (_watchedPinTabs.Add(t)) t.PropertyChanged += GlobalPinTab_PropertyChanged;

        GlobalPinsPanel.Children.Clear();
        _globalPinButtons.Clear();
        _globalPinOverflowTabs.Clear();
        _globalPinOverflowChrome = null;
        var avail = AvailableGlobalPinWidth();
        EmailTabs.MaxWidth = GlobalPinRules.EmailStripMaxWidth(avail, hasPins: pinned.Count > 0, baseMaxWidth: EmailNaturalWidth());
        if (pinned.Count == 0) { _lastVisiblePinCount = 0; GlobalPinsStrip.Visibility = Visibility.Collapsed; return; }
        GlobalPinsStrip.Visibility = Visibility.Visible;
        var ownsFg = OwnsForeground() == true;
        var visible = GlobalPinRules.VisiblePinCount(avail, pinned.Count);
        _lastVisiblePinCount = visible;
        for (var i = 0; i < visible; i++)
        {
            var (ws, tab) = pinned[i];
            var entry = BuildGlobalPinButton(ws, tab, ownsFg);
            _globalPinButtons.Add(entry);
            GlobalPinsPanel.Children.Add(entry.Button);
        }
        if (pinned.Count > visible)
        {
            _globalPinOverflowTabs = pinned.Skip(visible).ToList();
            GlobalPinsPanel.Children.Add(BuildGlobalPinOverflowButton(_globalPinOverflowTabs));
        }
    }

    static FrameworkElement CachedPinIcon(TabBase tab, double glyphSize)
    {
        // Read ONLY cached tab.Icon / tab.FallbackGlyph — never call Win32.
        if (tab.Icon is { } src)
        {
            var img = new Image { Source = src, Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }
        var glyph = new TextBlock { Text = tab.FallbackGlyph, FontSize = glyphSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        glyph.SetResourceReference(TextBlock.FontFamilyProperty, "Glyphs");
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return glyph;
    }

    (Workspace View, TabBase Tab, Button Button, Border Chrome, Border Indicator, FrameworkElement IconHost) BuildGlobalPinButton(Workspace ws, TabBase tab, bool ownsFg)
    {
        var iconHost = CachedPinIcon(tab, 14);

        var dot = new Ellipse { Width = 5, Height = 5, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 2, 2), IsHitTestVisible = false };
        if (TryBrush(ws.Colour) is { } brush) dot.Fill = brush; else dot.SetResourceReference(Shape.FillProperty, "Accent");
        var indicator = new Border { Height = 2, Margin = new Thickness(6, 0, 6, 1), VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(1), IsHitTestVisible = false, SnapsToDevicePixels = true };
        indicator.SetResourceReference(Border.BackgroundProperty, "Accent");

        var content = new Grid { Width = 26, Height = 26 };
        content.Children.Add(iconHost);
        content.Children.Add(dot);
        content.Children.Add(indicator);

        var chrome = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), SnapsToDevicePixels = true, Child = content };
        var btn = new Button { Width = 28, Height = 28, Margin = new Thickness(0, 0, 2, 0), Padding = new Thickness(0), Cursor = Cursors.Hand, Focusable = false, IsTabStop = false, Template = GlobalPinTemplate, Content = chrome };
        ApplyGlobalPinVisual(ws, tab, btn, chrome, indicator, iconHost, ownsFg);
        btn.PreviewMouseLeftButtonDown += (_, _) => CapturePinClickForeground();
        btn.ToolTipOpening += (_, _) => { if (!_closed) btn.ToolTip = GlobalPinTooltip(ws, tab, OwnsForeground() == true); };
        btn.Click += (_, _) =>
        {
            if (_closed) return;
            var wasFg = _pinClickWasForeground ?? (OwnsForeground() == true);
            _pinClickWasForeground = null;
            _views.ClickGlobalPin(ws, tab, allowToggleBack: ws == _ws && wasFg);
        };
        btn.MouseRightButtonUp += (_, e) => { e.Handled = true; if (!_closed) ShowGlobalPinMenu(ws, tab, btn); };
        return (ws, tab, btn, chrome, indicator, iconHost);
    }

    Button BuildGlobalPinOverflowButton(List<(Workspace View, TabBase Tab)> overflow)
    {
        var label = new TextBlock { Text = $"+{overflow.Count}", FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var chrome = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), SnapsToDevicePixels = true, Child = label };
        _globalPinOverflowChrome = chrome;
        SyncGlobalPinOverflowVisual();
        var tip = $"{overflow.Count} more pinned {(overflow.Count == 1 ? "tab" : "tabs")}";
        var btn = new Button { Width = 28, Height = 28, Margin = new Thickness(0, 0, 2, 0), Padding = new Thickness(0), Cursor = Cursors.Hand, Focusable = false, IsTabStop = false, Template = GlobalPinTemplate, Content = chrome, ToolTip = tip };
        AutomationProperties.SetName(btn, tip);
        btn.PreviewMouseLeftButtonDown += (_, _) => CapturePinClickForeground();
        btn.Click += (_, _) =>
        {
            if (_closed) return;
            if (_globalPinOverflowMenu is { IsOpen: true } open) { open.IsOpen = false; return; }
            if (Environment.TickCount64 - _pinOverflowClosedAt < 300) return;
            ShowGlobalPinOverflowMenu(overflow, btn);
        };
        return btn;
    }

    void SyncGlobalPinOverflowVisual()
    {
        if (_globalPinOverflowChrome is not { } chrome) return;
        var active = _globalPinOverflowTabs.Any(p => p.View == _ws && _views.IsGlobalPinActive(p.View, p.Tab));
        if (active) { chrome.SetResourceReference(Border.BackgroundProperty, "Content"); chrome.SetResourceReference(Border.BorderBrushProperty, "Accent"); }
        else { chrome.Background = Brushes.Transparent; chrome.BorderBrush = Brushes.Transparent; }
    }

    void ShowGlobalPinOverflowMenu(List<(Workspace View, TabBase Tab)> overflow, Button anchor)
    {
        var wasFg = _pinClickWasForeground ?? (OwnsForeground() == true);
        _pinClickWasForeground = null;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var (ws, tab) in overflow)
        {
            var title = string.IsNullOrWhiteSpace(tab.Title) ? "(untitled)" : tab.Title;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = title, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(10, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            if (TryBrush(ws.Colour) is { } brush) dot.Fill = brush; else dot.SetResourceReference(Shape.FillProperty, "Accent");
            row.Children.Add(dot);
            var viewLabel = new TextBlock { Text = ws.Name, MaxWidth = 100, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            viewLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            row.Children.Add(viewLabel);
            var item = new MenuItem { Header = row, Icon = CachedPinIcon(tab, 13), ToolTip = $"{GlobalPinTooltip(ws, tab, wasFg)} · Right-click to unpin" };
            AutomationProperties.SetName(item, GlobalPinRules.Tooltip(tab.Title, ws.Name, false));
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => { if (!_closed) _views.ClickGlobalPin(ws, tab, allowToggleBack: ws == _ws && wasFg); });
            item.PreviewMouseRightButtonUp += (_, re) => { re.Handled = true; menu.IsOpen = false; Dispatcher.BeginInvoke(() => { if (!_closed) _views.SetGlobalPin(ws, tab, false); }); };
            menu.Items.Add(item);
        }
        _globalPinOverflowMenu = menu;
        menu.Closed += (_, _) => { _pinOverflowClosedAt = Environment.TickCount64; if (ReferenceEquals(_globalPinOverflowMenu, menu)) _globalPinOverflowMenu = null; };
        menu.IsOpen = true;
    }

    void SyncGlobalPinVisuals()
    {
        if (_closed) return;
        var ownsFg = OwnsForeground() == true;
        foreach (var (ws, tab, btn, chrome, indicator, iconHost) in _globalPinButtons)
            ApplyGlobalPinVisual(ws, tab, btn, chrome, indicator, iconHost, ownsFg);
        SyncGlobalPinOverflowVisual();
    }

    void ApplyGlobalPinVisual(Workspace ws, TabBase tab, Button btn, Border chrome, Border indicator, FrameworkElement iconHost, bool ownsFg)
    {
        var active = ws == _ws && _views.IsGlobalPinActive(ws, tab);
        if (active) { chrome.SetResourceReference(Border.BackgroundProperty, "Content"); chrome.SetResourceReference(Border.BorderBrushProperty, "Accent"); indicator.Visibility = Visibility.Visible; }
        else { chrome.Background = Brushes.Transparent; chrome.BorderBrush = Brushes.Transparent; indicator.Visibility = Visibility.Collapsed; }
        iconHost.Opacity = (tab.IsClosed || tab.HelperStopped) && !SystemParameters.HighContrast ? 0.6 : 1.0;
        btn.ToolTip = GlobalPinTooltip(ws, tab, ownsFg);
        AutomationProperties.SetName(btn, GlobalPinRules.Tooltip(tab.Title, ws.Name, false));
    }

    string GlobalPinTooltip(Workspace ws, TabBase tab, bool ownsFg) =>
        GlobalPinRules.Tooltip(tab.Title, ws.Name,
            GlobalPinRules.ChooseClickAction(ws == _ws && _views.IsGlobalPinActive(ws, tab), _views.CanGoBack, allowToggleBack: ownsFg) == GlobalPinAction.GoBack);

    void ShowGlobalPinMenu(Workspace ws, TabBase tab, Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        var unpin = new MenuItem { Header = GlobalPinRules.PinMenuText(isPinned: true) };
        unpin.Click += (_, _) => Dispatcher.BeginInvoke(() => { if (!_closed) _views.SetGlobalPin(ws, tab, false); });
        menu.Items.Add(unpin);
        menu.IsOpen = true;
    }

    static ControlTemplate MakeGlobalPinTemplate()
    {
        var tpl = new ControlTemplate(typeof(Button));
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
        var hover = new FrameworkElementFactory(typeof(Border)) { Name = "Hover" };
        hover.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        hover.SetResourceReference(Border.BackgroundProperty, "Subtle");
        hover.SetValue(UIElement.OpacityProperty, 0.0);
        hover.SetValue(UIElement.IsHitTestVisibleProperty, false);
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        grid.AppendChild(hover);
        grid.AppendChild(cp);
        tpl.VisualTree = grid;
        var over = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        over.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, "Hover"));
        tpl.Triggers.Add(over);
        tpl.Seal();
        return tpl;
    }
}
