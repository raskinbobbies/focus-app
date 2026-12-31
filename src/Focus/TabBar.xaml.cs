using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;

namespace FocusApp;

/// The app and web tabs in one of a view's tab areas: a horizontal strip (top, bottom), or a vertical
/// list grouped Files · Web · Apps (left). Email tabs live in ViewWindow's compact right-side EmailStrip.
public partial class TabBar : TabListBase
{
    readonly bool _vertical;

    /// The area whose tabs this bar shows.
    public TabArea Area { get; }
    /// The bar's tabs came or went (or its view changed): an empty area is hidden.
    public event Action? ItemsChanged;
    public bool IsEmpty => List.Items.Count == 0;
    /// Its tabs in the order they're shown (the sidebar's by group).
    public IEnumerable<TabBase> Shown => List.Items.OfType<TabBase>();
    /// A sidebar group was folded: its tabs are out of sight, so the host unpicks them.
    public event Action<TabGroup>? GroupFolded;
    /// Ctrl+wheel over the bar (either way): open the overview (fractal 9a).
    public event Action? OverviewAsked;
    /// Mouse side buttons (XButton1 / XButton2) over Focus's tab bar chrome: step cross-view tab history.
    public event Action? BackAsked;
    public event Action? ForwardAsked;

    public static readonly DependencyProperty RailProperty = DependencyProperty.Register(nameof(Rail), typeof(bool),
        typeof(TabBar), new PropertyMetadata(false, (d, _) => ((TabBar)d).ApplyRail()));

    /// The sidebar at rest (ViewWindow.Sidebar.cs): icons only, a hairline between groups, no scrollbar
    /// (the wheel still scrolls). Off while it is open.
    public bool Rail
    {
        get => (bool)GetValue(RailProperty);
        set => SetValue(RailProperty, value);
    }

    void ApplyRail()
    {
        if (!_vertical) return;
        Side.ItemTemplate = (DataTemplate)FindResource(Rail ? "RailTab" : "TabTemplate");
        Side.ItemContainerStyle = (Style)FindResource(Rail ? "RailItem" : "RowItem");
        ScrollViewer.SetVerticalScrollBarVisibility(Side, Rail ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto);
    }

    /// Keyboard focus to the shown tab (or the first), after the list is laid out.
    public void FocusList() => Dispatcher.BeginInvoke(() =>
    {
        var item = List.SelectedItem ?? Shown.FirstOrDefault();
        if (item != null && List.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem c && c.Focus()) return;
        List.Focus();
    }, System.Windows.Threading.DispatcherPriority.Loaded);

    /// A pane's strip (fractal PR 4a): a top strip of the tabs inPane says are in its pane, whatever their area.
    readonly Func<TabBase, bool>? _inPane;

    public TabBar(TabArea area, Func<TabBase, bool>? inPane = null)
    {
        InitializeComponent();
        Area = area;
        _inPane = inPane;
        _vertical = area == TabArea.Left;
        Strip.Visibility = _vertical ? Visibility.Collapsed : Visibility.Visible;
        Side.Visibility = _vertical ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(List, area switch { TabArea.Left => "Side tabs", TabArea.Bottom => "Bottom tabs", _ => "Top tabs" });
        Wire(List);
        ((INotifyCollectionChanged)List.Items).CollectionChanged += (_, e) =>
        {
            ItemsChanged?.Invoke();
            if (_vertical) return;
            UpdateTabWidth();
            if (e.NewItems is [var added, ..]) Strip.ScrollIntoView(added);
        };
        Strip.SizeChanged += (_, _) => UpdateTabWidth();
        Strip.SelectionChanged += (_, _) => { if (Strip.SelectedItem is { } t) Strip.ScrollIntoView(t); };
        Side.SelectionChanged += (_, _) => { if (Side.SelectedItem is { } t) Side.ScrollIntoView(t); };
        // Ctrl+wheel opens the overview; first, as this tunnels before the strip's scrolling below.
        PreviewMouseWheel += (_, e) =>
        {
            if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0) return;
            e.Handled = true;
            OverviewAsked?.Invoke();
        };
        // Mouse side buttons on TabBar chrome only: back / forward in cross-view tab history.
        PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.XButton1) { e.Handled = true; BackAsked?.Invoke(); }
            else if (e.ChangedButton == System.Windows.Input.MouseButton.XButton2) { e.Handled = true; ForwardAsked?.Invoke(); }
        };
        // The scrollbar is hidden; the mouse wheel scrolls the strip sideways, about a tab per notch.
        Strip.PreviewMouseWheel += (_, e) =>
        {
            if (Ancestor<ScrollViewer>(e.OriginalSource) is not { } sv) return;
            ScrollBy(sv, -e.Delta);
            e.Handled = true;
        };
        // WPF doesn't route horizontal wheel (touchpad two-finger swipe), so take it from the window.
        Loaded += (_, _) =>
        {
            _source = PresentationSource.FromVisual(this) as HwndSource;
            _source?.AddHook(WndProc);
        };
        Unloaded += (_, _) => { _source?.RemoveHook(WndProc); _source = null; };
    }

    const int WM_MOUSEHWHEEL = 0x020E;
    HwndSource? _source;

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_MOUSEHWHEEL || !Strip.IsMouseOver || FindScrollViewer(Strip) is not { } sv) return IntPtr.Zero;
        ScrollBy(sv, (short)(wParam.ToInt64() >> 16)); // positive = right
        handled = true;
        return IntPtr.Zero;
    }

    /// Scroll sideways by one tab width per wheel notch (120 units); positive delta moves right.
    void ScrollBy(ScrollViewer sv, int delta)
    {
        var tab = (Resources["TabWidth"] is double w ? w : 208) + 4;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset + delta / 120.0 * tab);
    }

    static ScrollViewer? FindScrollViewer(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(d, i)) is { } found) return found;
        return null;
    }

    protected override ListBox List => _vertical ? Side : Strip;
    protected override bool CanPick => true;
    protected override bool Accepts(TabBase tab) => !tab.IsEmail && (_inPane?.Invoke(tab) ?? tab.Area == Area);
    protected override bool DeferClickOnly(TabBase tab) => tab is WindowTab { PoppedOut: true, IsEmail: true };

    /// Its tabs again, after tabs moved between panes (a pane strip: a pane id is no property that tells).
    public void Refilter() => View?.Refresh();

    /// Its tabs again only when its list is out of step with its filter (StripRules.Stale): a pane strip's filter
    /// reads the tree, so a tree change no tab property tells about can leave a tab out (owner, fractal-j).
    /// Returns the counts listed and expected when it listed again (for debug.log), else null.
    public (int Listed, int Expected)? RefilterIfStale(IEnumerable<TabBase> tabs)
    {
        if (View == null) return null;
        var (listed, all) = (Shown.ToList(), tabs.ToList());
        if (!StripRules.Stale(listed, all, Accepts)) return null;
        Refilter();
        return (listed.Count, all.Count(Accepts));
    }

    /// Its listed tabs' containers as WPF laid them out, and the strip's width (StripRules.Realised).
    public (List<StripRules.Container> Listed, double Width) Containers() =>
        (Shown.Select(t => List.ItemContainerGenerator.ContainerFromItem(t) is FrameworkElement c
            ? new StripRules.Container(true, c.Visibility == Visibility.Visible, c.ActualWidth)
            : new StripRules.Container(false, false, 0)).ToList(), List.ActualWidth);

    /// The strip laid out now, and its shown tab selected again (a check found a tab not drawn).
    public void Relayout()
    {
        var picked = List.SelectedItem;
        UpdateLayout();
        List.SelectedItem = null;
        List.SelectedItem = picked;
    }

    protected override void OnWorkspaceChanged()
    {
        Watch(Workspace);
        ApplyGrouping();
        List.ItemsSource = View;
    }

    // A tab moved to another area leaves this bar's list and joins that one's at once. Not WPF's live
    // filtering: a tab's Area changed and then Tabs.Move'd (MoveTab) before live filtering caught up made the
    // new area's list hold the tab twice, and a multi-select move could leave it in the old area too (owner
    // bug, 2026-11-27). Instead each bar watches its view's tabs and rebuilds its list, at once, when an Area
    // change puts a tab in or out of it; the rebuild also clears any list that got out of step.
    Workspace? _watched;
    readonly HashSet<TabBase> _hooked = [];

    void Watch(Workspace? ws)
    {
        if (_watched != null) _watched.Tabs.CollectionChanged -= WatchedTabsChanged;
        foreach (var t in _hooked) t.PropertyChanged -= TabPropertyChanged;
        _hooked.Clear();
        _watched = ws;
        if (ws == null) return;
        ws.Tabs.CollectionChanged += WatchedTabsChanged;
        Hook(ws);
    }

    void WatchedTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Move && _watched is { } ws) Hook(ws);
    }

    /// Follow exactly the tabs ws holds now: new ones are hooked, gone ones unhooked.
    void Hook(Workspace ws)
    {
        var now = ws.Tabs.ToHashSet();
        foreach (var t in _hooked.Where(t => !now.Contains(t)).ToList())
        {
            t.PropertyChanged -= TabPropertyChanged;
            _hooked.Remove(t);
        }
        foreach (var t in now)
            if (_hooked.Add(t)) t.PropertyChanged += TabPropertyChanged;
    }

    void TabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // A pane strip follows its tabs' pane (review-256 Low 5); an area, their area.
        if (e.PropertyName != (_inPane != null ? nameof(TabBase.PaneId) : nameof(TabBase.Area)) || sender is not TabBase t || View == null) return;
        if (Accepts(t) == View.Contains(t)) return;
        View.Refresh();
        // A refresh is a reset (no NewItems), so the strip doesn't scroll to an arrival on its own.
        if (!_vertical && View.Contains(t)) Strip.ScrollIntoView(t);
    }

    void ApplyGrouping()
    {
        if (View == null || !_vertical) return;
        // Named groups keep the Files · Web · Apps order; empty ones are hidden by the group style.
        var g = new PropertyGroupDescription(nameof(TabBase.Group));
        foreach (var name in Enum.GetValues<TabGroup>()) g.GroupNames.Add(name);
        View.GroupDescriptions.Add(g);
    }

    // Each view remembers which groups it collapsed, across view switches and layout toggles.
    void Group_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Expander { DataContext: CollectionViewGroup { Name: TabGroup g } } x && Workspace != null)
            x.IsExpanded = !Workspace.CollapsedGroups.Contains(g);
    }

    void Group_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: CollectionViewGroup { Name: TabGroup g } } x || Workspace == null) return;
        if (x.IsExpanded) Workspace.CollapsedGroups.Remove(g);
        else
        {
            Workspace.CollapsedGroups.Add(g);
            GroupFolded?.Invoke(g);
        }
    }

    /// Unfold a sidebar group (tabs were just dropped into it), so they don't vanish as they land.
    public void Unfold(TabGroup g)
    {
        if (!_vertical || Workspace?.CollapsedGroups.Remove(g) != true) return;
        foreach (var x in Descendants<Expander>(Side))
            if (x.DataContext is CollectionViewGroup { Name: TabGroup n } && n == g) x.IsExpanded = true;
    }

    static IEnumerable<T> Descendants<T>(DependencyObject d) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is T t) yield return t;
            foreach (var x in Descendants<T>(c)) yield return x;
        }
    }

    // ───────────── Drop marker (a tab dragged here from another area) ─────────────

    InsertMarker? _marker;

    /// p (screen pixels) is over this bar: mark where tabs let go there would land, and give the tab they'd
    /// land in front of (null: after the last). False, with no mark, when p isn't over it. The tabs being
    /// moved don't count as places to land. In the grouped sidebar a tab lands in its own group, so only that
    /// group's tabs count; tabs of several groups (or a group with nothing showing) go to the end of their
    /// groups, with no line.
    public bool MarkAt(Native.POINT p, IReadOnlyList<TabBase> moving, out TabBase? before)
    {
        before = null;
        if (!IsVisible || IsEmpty) { HideMark(); return false; }
        var local = PointFromScreen(new Point(p.X, p.Y));
        if (local.X < 0 || local.Y < 0 || local.X >= ActualWidth || local.Y >= ActualHeight) { HideMark(); return false; }
        var at = TranslatePoint(local, List);
        var pos = _vertical ? at.Y : at.X;
        double? edge = null, lastEnd = null;
        var groups = moving.Select(t => t.Group).Distinct().ToList();
        if (_vertical && groups.Count != 1) { HideMark(); return true; }
        foreach (var t in Shown)
        {
            if (_vertical && t.Group != groups[0]) continue;
            // Tabs in a folded group have no container on screen.
            if (moving.Contains(t) || List.ItemContainerGenerator.ContainerFromItem(t) is not ListBoxItem { IsVisible: true } c) continue;
            var r = c.TransformToAncestor(List).TransformBounds(new Rect(c.RenderSize));
            var (start, end) = _vertical ? (r.Top, r.Bottom) : (r.Left, r.Right);
            if (pos < (start + end) / 2) { before = t; edge = start - 2; break; }
            lastEnd = end + 2;
        }
        if (edge == null && lastEnd == null) { HideMark(); return true; }
        if (_marker == null && AdornerLayer.GetAdornerLayer(List) is { } layer)
            layer.Add(_marker = new InsertMarker(List, _vertical));
        _marker?.Show((edge ?? lastEnd)!.Value);
        return true;
    }

    public void HideMark()
    {
        if (_marker == null) return;
        AdornerLayer.GetAdornerLayer(List)?.Remove(_marker);
        _marker = null;
    }

    /// A 2 px accent line across the list where dropped tabs will land.
    sealed class InsertMarker(ListBox list, bool vertical) : Adorner(list)
    {
        double _at;

        public void Show(double at)
        {
            IsHitTestVisible = false;
            if (_at == at) return;
            _at = at;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var brush = list.TryFindResource("Accent") as Brush ?? SystemColors.HighlightBrush;
            var s = list.RenderSize;
            dc.DrawRectangle(brush, null, vertical ? new Rect(6, _at - 1, Math.Max(0, s.Width - 12), 2)
                : new Rect(_at - 1, 4, 2, Math.Max(0, s.Height - 8)));
        }
    }

    /// Tabs are 208 px wide and shrink to 120 px as tabs are added; past that the strip scrolls.
    void UpdateTabWidth()
    {
        var n = Strip.Items.Count;
        if (n == 0 || Strip.ActualWidth <= 0) return;
        Resources["TabWidth"] = Math.Clamp(Math.Floor((Strip.ActualWidth - 8) / n - 4), 120.0, 208.0);
    }
}
