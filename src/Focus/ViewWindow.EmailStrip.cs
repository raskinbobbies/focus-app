using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FocusApp;

/// Compact icon-only email strip on the right side of TopRow: shows open and closed email tabs
/// separated from ordinary tabs, with 1-click hide/expose toggle for floating popups and TabMenu on right-click.
public partial class ViewWindow
{
    readonly ObservableCollection<TabBase> _emailTabs = [];
    Workspace? _emailWatched;
    TabBase? _emailPressTab;
    bool _syncingEmailSelection;

    void InitEmailStrip()
    {
        EmailTabs.ItemsSource = _emailTabs;
        EmailTabs.SelectionChanged += (_, _) => { if (!_syncingEmailSelection) SyncEmailSelection(); };
        EmailTabs.PreviewMouseDown += EmailTabs_PreviewMouseDown;
        EmailTabs.PreviewMouseUp += EmailTabs_PreviewMouseUp;
        EmailTabs.PreviewMouseRightButtonDown += EmailTabs_PreviewMouseRightButtonDown;
        EmailTabs.MouseRightButtonUp += EmailTabs_MouseRightButtonUp;
        EmailTabs.PreviewKeyDown += EmailTabs_PreviewKeyDown;
        EmailTabs.PreviewMouseWheel += EmailTabs_PreviewMouseWheel;
        Closed += (_, _) => WatchEmailTabs(null);
    }

    void WatchEmailTabs(Workspace? ws)
    {
        if (_emailWatched != null) _emailWatched.Tabs.CollectionChanged -= EmailTabsCollectionChanged;
        _emailWatched = ws;
        _emailPressTab = null;
        EmailTabs.Tag = ws;
        if (ws != null) ws.Tabs.CollectionChanged += EmailTabsCollectionChanged;
        SyncEmailStrip();
    }

    void EmailTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncEmailStrip();

    void SyncEmailStrip()
    {
        var want = _ws?.Tabs.Where(t => t.IsEmail).ToList() ?? [];
        if (!_emailTabs.SequenceEqual(want))
        {
            _emailTabs.Clear();
            foreach (var t in want) _emailTabs.Add(t);
        }
        EmailStrip.Visibility = _emailTabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncEmailSelection();
    }

    void SyncEmailSelection()
    {
        _syncingEmailSelection = true;
        try
        {
            EmailTabs.SelectedItem = _active is { IsEmail: true } a && _emailTabs.Contains(a) ? a : null;
            if (EmailTabs.SelectedItem is { } sel) EmailTabs.ScrollIntoView(sel);
        }
        finally { _syncingEmailSelection = false; }
    }

    void ClickEmailTab(TabBase tab)
    {
        if (_ws is not { } ws || !ws.Tabs.Contains(tab)) return;
        ClearPicks();
        _anchor = tab;
        if (tab is WindowTab { PoppedOut: true } popped)
        {
            TogglePoppedVisible(popped);
            _views.EndShowAll();
            return;
        }
        if (ShownRules.OtherPaneOf(ws, tab) is { } pane) FocusPane(pane);
        Select(tab, cause: "email click");
        if (tab is ClosedTab c) _views.Reopen(ws, c);
        _views.EndShowAll();
    }

    void EmailTabs_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) _emailPressTab = null;
        var item = EmailTabItem(e.OriginalSource);
        if (item?.DataContext is not TabBase tab) return;
        if (e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            if (_ws != null) CloseTab(_ws, tab);
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;
        e.Handled = true;
        item.Focus();
        _emailPressTab = tab;
    }

    void EmailTabs_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var pressed = _emailPressTab;
        _emailPressTab = null;
        if (pressed == null || EmailTabItem(e.OriginalSource)?.DataContext != pressed) return;
        e.Handled = true;
        ClickEmailTab(pressed);
    }

    void EmailTabs_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (EmailTabItem(e.OriginalSource) != null) e.Handled = true;
    }

    void EmailTabs_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (EmailTabItem(e.OriginalSource)?.DataContext is not TabBase tab) return;
        e.Handled = true;
        TabMenu(tab, EmailTabs);
    }

    void EmailTabs_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (EmailTabItem(e.OriginalSource) is not { DataContext: TabBase tab } item) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (e.IsRepeat && key == Key.Delete) { e.Handled = true; return; }
        if (key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (_ws != null) CloseTab(_ws, tab);
        }
        else if (key == Key.Apps || key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            e.Handled = true;
            TabMenu(tab, item);
        }
        else if ((key == Key.Enter || key == Key.Space) && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat) ClickEmailTab(tab);
        }
    }

    void EmailTabs_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (FindEmailScrollViewer(EmailTabs) is not { } sv) return;
        const double itemStep = 32; // EmailTabItemStyle Width (30) + right margin (2)
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 120.0 * itemStep);
        e.Handled = true;
    }

    static ScrollViewer? FindEmailScrollViewer(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindEmailScrollViewer(VisualTreeHelper.GetChild(d, i)) is { } found) return found;
        return null;
    }

    static ListBoxItem? EmailTabItem(object? src)
    {
        for (var d = src as DependencyObject; d != null;
             d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListBoxItem item) return item;
        return null;
    }
}
