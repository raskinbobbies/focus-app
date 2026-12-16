using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace FocusApp;

/// The window a tab bar drags tabs across (ViewWindow): it knows the multi-select, the other tab areas and
/// the drop zones for the hidden ones. Points are screen pixels.
public interface ITabDragHost
{
    /// What a drag of tab carries: the selection, in order, when tab is in it; else tab alone.
    IReadOnlyList<TabBase> DragTabs(TabBase tab);
    /// A drag got under way (true) or ended (false): the hidden areas' drop zones show or go, and so does the marker.
    void DragZones(bool show);
    /// The cursor is at p (null: over the source bar, where one tab moves live): mark where the tabs would
    /// land, and say whether letting go there moves them (over a tab area or a drop zone).
    bool DragOver(IReadOnlyList<TabBase> tabs, Native.POINT? p);
    /// Let go at p, where the last DragOver said yes; the drag (and its zones) has just ended: move the tabs there.
    void Drop(IReadOnlyList<TabBase> tabs, Native.POINT p);
}

/// Shared behaviour of the tab lists (tab bar, email panel). Each one is bound to a single
/// view's tabs and only reports what the user did; the window hosting it decides what that
/// means (show, give back, close). Keeps no global state, so several views' windows can each
/// have their own.
public abstract class TabListBase : UserControl
{
    /// The user picked a tab (click, keyboard, or Select from the host).
    public event Action<TabBase>? Activated;
    /// A click on a tab (not a drag, not its buttons) or Enter on a closed one: a closed tab reopens.
    public event Action<TabBase>? Clicked;
    /// Give back, a web tab's ✕, or middle-click: close a web tab, or give a window back to the desktop.
    public event Action<TabBase>? RemoveRequested;
    /// An app tab's ✕: close the app window itself.
    public event Action<WindowTab>? CloseRequested;
    /// A tab was dragged to a new place.
    public event Action? Reordered;
    /// Tabs (the dragged one, or the selection it's in) were dragged out of every Focus window and let go
    /// at this screen point (physical pixels): the host gives each window back there, or opens a web tab's
    /// page in the browser. Never a closed tab.
    public event Action<IReadOnlyList<TabBase>, Native.POINT>? DraggedOut;
    /// Right-click on a tab: the host opens its menu (Move to view ▸) on the list.
    public event Action<TabBase, FrameworkElement>? MenuRequested;
    /// Ctrl+click (toggle) or Shift+click (range) on a tab, in a list that allows it (CanPick): the host
    /// adds it to the multi-select. The tab isn't shown and no drag starts.
    public event Action<TabBase, ModifierKeys>? PickRequested;
    /// A left press on the list's empty space (not a tab, button or scrollbar): the host clears its multi-select.
    public event Action? EmptyClicked;

    /// Ctrl/Shift+click picks tabs (the tab bars); otherwise the clicks act as plain ones (the email panel).
    protected virtual bool CanPick => false;
    /// Popped-out tabs in the email panel handle clicks on release (Clicked) without firing SelectionChanged/Activated
    /// on mouse-down, so a 1-click hide/expose toggle fires once per click even if already selected, and drags don't toggle.
    protected virtual bool DeferClickOnly(TabBase tab) => false;
    /// Set on the tab bars: a drag can then carry the selection and drop it on another area. Without it
    /// (the email panel) a drag only reorders or gives back.
    public ITabDragHost? DragHost { get; set; }

    protected ListCollectionView? View { get; private set; }
    Workspace? _ws;

    // A drag in progress when the list stops showing it (the view switched by Ctrl+Alt+1..9 or Alt+`, or the
    // list unloaded) is cancelled: its tabs, Escape hook and ghost belong to the old view.
    protected TabListBase() => Unloaded += (_, _) => EndDrag(select: false, cancel: true);

    /// The view whose tabs this list shows.
    public Workspace? Workspace
    {
        get => _ws;
        set
        {
            EndDrag(select: false, cancel: true); // while _ws is still the old view, so a moved tab goes back
            _ws = value;
            View = value == null ? null : new ListCollectionView(value.Tabs) { Filter = t => Accepts((TabBase)t) };
            OnWorkspaceChanged();
        }
    }

    protected abstract bool Accepts(TabBase tab);
    protected abstract void OnWorkspaceChanged();
    /// The list currently on screen.
    protected abstract ListBox List { get; }

    /// Select a tab (null clears the selection). Re-selecting the same tab still reports it.
    public void Select(TabBase? tab)
    {
        if (tab != null && List.SelectedItem == tab) Activated?.Invoke(tab);
        else List.SelectedItem = tab;
    }

    /// A left click ended on the tab it began on: how the press went. Plain: no Ctrl or Shift, not on a button,
    /// no drag (TabShowRules.AfterClick).
    public readonly record struct Press(TabBase Tab, bool Plain, bool WasSelected, bool ShownSince, bool Selected, bool ListHasFocus);
    /// A left press on a tab, before the list does anything with it.
    public Action? PressStarted { get; set; }
    /// Asked after each such click that hasn't shown its tab on release: the cause to show the tab with, or null.
    public Func<Press, string?>? PressEnded { get; set; }
    TabBase? _press; // the tab of a plain press still down
    bool _pressWasSelected, _pressShown;

    // Why this list is showing a tab itself after a press was let go (SelectAs).
    string? _ownCause;

    /// Why this list just showed t by itself (TabShowRules.ListCause), for debug.log.
    public string PickCause(TabBase t) => _ownCause ?? TabShowRules.ListCause(_dragTab == t, _dragTab != null && _dragMoved,
        List.IsMouseCaptured && Mouse.LeftButton == MouseButtonState.Pressed,
        InputManager.Current.MostRecentInputDevice is KeyboardDevice);

    void SelectAs(TabBase t, string cause)
    {
        _ownCause = cause;
        try { Select(t); }
        finally { _ownCause = null; }
    }

    protected void Wire(ListBox list)
    {
        list.SelectionChanged += (_, _) => { if (list == List && list.SelectedItem is TabBase t && !DeferClickOnly(t)) { if (t == _press) _pressShown = true; Activated?.Invoke(t); } };
        list.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnButton));
        list.PreviewMouseDown += OnMouseDown;
        list.PreviewMouseMove += OnMouseMove;
        list.PreviewMouseUp += (_, e) =>
        {
            var click = e.ChangedButton == MouseButton.Left && !_dragMoved && _dragTab is { } t
                && Ancestor<ListBoxItem>(e.OriginalSource)?.DataContext == t ? t : null;
            if (e.ChangedButton == MouseButton.Left && _dragMoved && _dragTab != null) { e.Handled = true; Release(); return; }
            var deferred = _deferSelect;
            var plain = click != null && _press == click;
            if (e.ChangedButton == MouseButton.Left) _press = null;
            EndDrag();
            if (click == null) return;
            if (deferred) SelectAs(click, "click"); // the press didn't show it (a picked tab of a selection)
            // Nor did this one, if the list couldn't take the keyboard focus during the press.
            else if (PressEnded?.Invoke(new(click, plain, _pressWasSelected, _pressShown, list.SelectedItem == click,
                         list.IsKeyboardFocusWithin)) is { } cause) SelectAs(click, cause);
            Clicked?.Invoke(click);
        };
        // Right-click opens the tab's menu without showing the tab first (a ListBoxItem selects on any press).
        list.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (Ancestor<ListBoxItem>(e.OriginalSource) != null) e.Handled = true;
        };
        list.MouseRightButtonUp += (_, e) =>
        {
            if (Ancestor<ListBoxItem>(e.OriginalSource)?.DataContext is not TabBase tab) return;
            e.Handled = true;
            MenuRequested?.Invoke(tab, list);
        };
        // Keyboard, on a focused tab: Delete gives it back (or closes a web tab), like its button;
        // Shift+F10 or the menu key opens its menu. Focus then stays in the list.
        list.PreviewKeyDown += (_, e) =>
        {
            if (Ancestor<ListBoxItem>(e.OriginalSource) is not { DataContext: TabBase tab } item) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            // Holding Delete must not give back one tab per repeat until the view is empty.
            if (e.IsRepeat && key == Key.Delete) { e.Handled = true; return; }
            if (key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                RemoveRequested?.Invoke(tab);
                Dispatcher.BeginInvoke(() => FocusSelected(list), System.Windows.Threading.DispatcherPriority.Input);
            }
            else if (key == Key.Apps || key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)
            {
                e.Handled = true;
                MenuRequested?.Invoke(tab, item);
            }
            // Ctrl+Space toggles the focused tab in the multi-select (the ListBox would unselect it).
            else if (key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control && CanPick)
            {
                e.Handled = true;
                PickRequested?.Invoke(tab, ModifierKeys.Control);
            }
            else if (key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && (tab.IsClosed || DeferClickOnly(tab)))
            {
                e.Handled = true;
                if (!e.IsRepeat) Clicked?.Invoke(tab);
            }
        };
        // Capture lost to something else (Alt+Tab, a dialog) ends the drag. The event bubbles,
        // so ignore children losing capture when the list takes it.
        list.LostMouseCapture += (_, e) => { if (e.OriginalSource == list && _dragMoved && _dragList == list) EndDrag(cancel: true); };
    }

    static void FocusSelected(ListBox list)
    {
        if (!list.IsVisible) return;
        if (list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) is ListBoxItem item) item.Focus();
        else list.Focus();
    }

    void OnButton(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: string what, DataContext: TabBase tab }) return;
        e.Handled = true;
        if (what == "Remove") RemoveRequested?.Invoke(tab);
        else if (what == "Kill" && tab is WindowTab w) CloseRequested?.Invoke(w);
    }

    protected static T? Ancestor<T>(object? src) where T : DependencyObject
    {
        for (var d = src as DependencyObject; d != null;
             d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }

    // Drag a tab along its list to reorder it: it moves live under the cursor. A selection, or a tab taken
    // off its own bar, shows a ghost ("3 tabs"); over another area (or a drop zone for a hidden one) the
    // host marks where it lands and letting go moves it there. Dragged out of every Focus window, letting
    // go reports DraggedOut. Esc, or letting go anywhere else over Focus, cancels: the tab goes back.
    TabBase? _dragTab;
    IReadOnlyList<TabBase> _dragTabs = [];
    int _dragStart = -1;
    bool _deferSelect;
    ListBox? _dragList;
    Point _dragFrom;
    bool _dragMoved;
    TabDragGhost? _ghost;
    EscapeHook? _escape;

    /// Closed (greyed) tabs have no window or page to hand out: they snap back.
    static bool CanDragOut(TabBase tab) => tab is WindowTab or WebTab;

    /// The point, and every point 24 px (at 96 dpi) left, right, above and below it, is outside Focus: a
    /// reorder that overshoots the strip's edge a little must not give the window back.
    bool OutsideFocus(Native.POINT p)
    {
        var m = (int)Math.Round(24 * VisualTreeHelper.GetDpi(this).DpiScaleX);
        return OutsideAt(p) && OutsideAt(new() { X = p.X - m, Y = p.Y }) && OutsideAt(new() { X = p.X + m, Y = p.Y })
            && OutsideAt(new() { X = p.X, Y = p.Y - m }) && OutsideAt(new() { X = p.X, Y = p.Y + m });
    }

    /// The point isn't over any Focus window, nor over an app window a Focus window owns (an attached
    /// tab, its dialogs, a held admin window). WindowFromPoint follows the z-order, so a Focus window
    /// covered by another app counts as outside there; it skips the click-through ghost. The owners are
    /// walked with GW_OWNER from the point's top-level window (OwnerChain): GA_ROOTOWNER alone stops at an
    /// owned ordinary window, so a drop on an attached Brave window read as outside.
    static bool OutsideAt(Native.POINT p)
    {
        var h = Native.WindowFromPoint(p);
        if (h == IntPtr.Zero) return true;
        var chain = OwnerChain.Walk(Native.Root(h), Native.Owner).Prepend(h).Append(Native.RootOwner(h));
        return OwnerChain.Outside(chain.Select(Native.GetPid), (uint)Environment.ProcessId);
    }

    /// One tab over its own bar (margin 0), or within 24 px of it, moves live, and letting go there keeps
    /// where it got to. A selection never moves live: the host marks where it will land, on its own bar too.
    bool OwnSpot(Native.POINT p, double margin)
    {
        if (_dragTabs.Count != 1 || !IsVisible) return false;
        var at = PointFromScreen(new Point(p.X, p.Y));
        return at.X >= -margin && at.Y >= -margin && at.X < ActualWidth + margin && at.Y < ActualHeight + margin;
    }

    /// The cursor is at p: true when one tab moves live along its own bar. On the bar itself it always does;
    /// the 24 px around it count only when no other area or drop zone is under the cursor (the host is asked,
    /// and marks that place, otherwise).
    bool OverOwn(Native.POINT p)
    {
        var own = OwnSpot(p, 0) || DragHost?.DragOver(_dragTabs, p) != true && OwnSpot(p, 24);
        if (own) DragHost?.DragOver(_dragTabs, null);
        return own;
    }

    /// The ghost follows the cursor off the tab's own bar: inside Focus the tabs are going to another area;
    /// outside, back to the desktop (closed tabs can't, so no ghost there).
    void UpdateGhost(Native.POINT p, bool own)
    {
        if (_dragTab is not { } tab || own || OutsideFocus(p) && !_dragTabs.Any(CanDragOut)) { HideGhost(); return; }
        (_ghost ??= new TabDragGhost(tab, _dragTabs.Count)).MoveTo(p);
    }

    /// Let go after a drag: outside Focus the tabs go back to the desktop there; over another area or a drop
    /// zone they move there; over its own bar one tab stays where it moved to; anywhere else nothing changes.
    void Release()
    {
        var tabs = _dragTabs;
        if (!Native.GetCursorPos(out var at)) { EndDrag(cancel: true); return; }
        // Let go outside Focus: checked again at the release point, not just the last move.
        if (OutsideFocus(at))
        {
            var leaving = tabs.Where(CanDragOut).ToList();
            EndDrag(select: false, cancel: leaving.Count == 0);
            if (leaving.Count > 0) DraggedOut?.Invoke(leaving, at);
        }
        else if (OverOwn(at)) EndDrag();
        else if (DragHost is { } host && host.DragOver(tabs, at))
        {
            EndDrag(select: false);
            host.Drop(tabs, at);
        }
        else EndDrag(cancel: true);
    }

    void HideGhost()
    {
        _ghost?.Close();
        _ghost = null;
    }

    void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) _press = null;
        var item = Ancestor<ListBoxItem>(e.OriginalSource);
        if (item?.DataContext is not TabBase tab)
        {
            if (item == null && e.ChangedButton == MouseButton.Left && Ancestor<ButtonBase>(e.OriginalSource) == null
                && Ancestor<ScrollBar>(e.OriginalSource) == null) EmptyClicked?.Invoke();
            return;
        }
        if (e.ChangedButton == MouseButton.Middle) { RemoveRequested?.Invoke(tab); e.Handled = true; return; }
        if (e.ChangedButton != MouseButton.Left || Ancestor<Button>(e.OriginalSource) != null) return;
        var mods = Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift);
        if (mods != ModifierKeys.None && CanPick)
        {
            e.Handled = true; // a ListBoxItem would show the tab (or Ctrl+click unselect it)
            item.Focus(); // keyboard focus, not selection: Shift+F10 then opens this tab's menu
            PickRequested?.Invoke(tab, mods);
            return;
        }
        // A press on a picked tab of a selection may start dragging them all: it isn't shown (its app window
        // placed or brought forward) unless it's let go without a drag.
        _deferSelect = CanPick && tab.IsPicked && DragHost?.DragTabs(tab).Count > 1;
        if (_deferSelect) e.Handled = true;
        else if (DeferClickOnly(tab)) { e.Handled = true; item.Focus(); }
        _press = Keyboard.Modifiers == ModifierKeys.None ? tab : null;
        PressStarted?.Invoke();
        (_pressWasSelected, _pressShown) = (((ListBox)sender).SelectedItem == tab, false);
        _dragTab = tab;
        _dragList = (ListBox)sender;
        _dragFrom = e.GetPosition(_dragList);
        _dragMoved = false;
    }

    void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTab == null || _dragList != sender || _ws == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(cancel: true); return; }
        var list = _dragList;
        var p = e.GetPosition(list);
        if (!_dragMoved)
        {
            if (Math.Abs(p.X - _dragFrom.X) + Math.Abs(p.Y - _dragFrom.Y) < 6) return;
            _dragMoved = true;
            _dragTabs = DragHost?.DragTabs(_dragTab) ?? [_dragTab];
            _dragStart = _ws.Tabs.IndexOf(_dragTab);
            // Capture so the release is seen even outside the list (and outside Focus).
            list.CaptureMouse();
            // Keyboard focus may be in the tab's app window by now: Esc is taken before it gets there.
            _escape = new EscapeHook(() => EndDrag(cancel: true));
            DragHost?.DragZones(true);
        }
        if (!Native.GetCursorPos(out var at)) return;
        var own = OverOwn(at);
        UpdateGhost(at, own);
        if (!own) return;
        // In a grouped list a tab only moves within its own group.
        if (Ancestor<ListBoxItem>(list.InputHitTest(p))?.DataContext is not TabBase over || over == _dragTab
            || over.Group != _dragTab.Group && View?.GroupDescriptions.Count > 0) return;
        int from = _ws.Tabs.IndexOf(_dragTab), to = _ws.Tabs.IndexOf(over);
        if (from >= 0 && to >= 0) _ws.Tabs.Move(from, to);
    }

    /// select: false when the tab is leaving (dragged out, or to another area), so it isn't shown first.
    /// cancel: the drag changes nothing; a tab that moved live along its bar goes back to where it was.
    void EndDrag(bool select = true, bool cancel = false)
    {
        var (tab, list, moved, start) = (_dragTab, _dragList, _dragMoved, _dragStart);
        _deferSelect = false;
        _dragTab = null;
        _dragList = null;
        _dragMoved = false;
        _dragTabs = [];
        _dragStart = -1;
        _escape?.Dispose();
        _escape = null;
        HideGhost();
        if (!moved || list == null) return;
        DragHost?.DragZones(false);
        if (list.IsMouseCaptured) list.ReleaseMouseCapture();
        if (cancel)
        {
            if (_ws is { } ws && tab != null && ws.Tabs.IndexOf(tab) is var now and >= 0 && start >= 0
                && start < ws.Tabs.Count && now != start) ws.Tabs.Move(now, start);
            return;
        }
        // Like a browser: the tab you dragged is the one shown after the drop.
        if (select && tab != null && list == List && list.Items.Contains(tab) && !DeferClickOnly(tab)) SelectAs(tab, "drag");
        Reordered?.Invoke();
    }
}
