using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace FocusApp;

/// Marks the panel that holds one setting's row in SettingsWindow.xaml (its title, line, control and ⓘ) with the
/// setting's SettingsIndex id, so the search can show or hide the whole row.
public static class SettingRow
{
    public static readonly DependencyProperty IdProperty = DependencyProperty.RegisterAttached("Id", typeof(string), typeof(SettingRow));
    public static string? GetId(DependencyObject d) => (string?)d.GetValue(IdProperty);
    public static void SetId(DependencyObject d, string? value) => d.SetValue(IdProperty, value);
}

/// The settings search (settings revamp PR 3, owner 2026-12-03): the box above the page list filters the settings of every
/// page by SettingsIndex. Hits show grouped by page; a More with a hit shows open. A word found only in a row's ⓘ text
/// finds the row. Esc, or the ✕, brings back the page and the open and closed Mores as they were.
public partial class SettingsWindow
{
    // Searching now; the More sections as they were before it (put back by EndSearch).
    bool _searching;
    readonly Dictionary<Expander, bool> _wasOpen = new();
    List<(FrameworkElement Row, string Id)>? _rows;

    /// Each page's More section, by the page's place in Nav.
    (int Page, Expander More)[] Mores => [(0, GeneralMore), (1, ViewsMore), (4, AppsMore)];

    /// Every setting's row panel, in page order (found once: the XAML's tree doesn't change).
    List<(FrameworkElement Row, string Id)> Rows()
    {
        if (_rows != null) return _rows;
        _rows = new();
        void Walk(DependencyObject d)
        {
            if (d is FrameworkElement fe && SettingRow.GetId(fe) is { } id) { _rows.Add((fe, id)); return; }
            foreach (var child in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) Walk(child);
        }
        foreach (var page in Pages) Walk(page);
        return _rows;
    }

    void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchClear.Visibility = SearchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (SettingsIndex.IsBlank(SearchBox.Text)) EndSearch();
        else ShowSearch(SettingsIndex.Search(SearchBox.Text));
    }

    void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        ClearSearch();
        SearchBox.Focus();
    }

    /// Esc: clears a search in progress. False when there was none (Esc then closes the window).
    bool ClearSearch()
    {
        if (SearchBox.Text.Length == 0) return false;
        SearchBox.Clear();
        return true;
    }

    void ShowSearch(IReadOnlyList<SettingHit> hits)
    {
        _searching = true;
        Say(null);
        var found = hits.ToDictionary(h => h.Entry.Id);
        // The pages and the list: only those with a hit.
        var pages = Pages;
        for (var i = 0; i < pages.Length; i++)
        {
            var show = hits.Any(h => h.Entry.Page == i) ? Visibility.Visible : Visibility.Collapsed;
            pages[i].Visibility = show;
            ((ListBoxItem)Nav.Items[i]).Visibility = show;
        }
        // The rows: only the hits (a word found only in a row's ⓘ text finds it too; the row just shows).
        foreach (var (row, id) in Rows())
            row.Visibility = found.ContainsKey(id) ? Visibility.Visible : Visibility.Collapsed;
        // A More with a hit in it shows open; one without shows not at all.
        foreach (var (page, more) in Mores)
        {
            var open = SettingsIndex.MoreOpens(hits, page);
            more.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            Open(more, open);
        }
        // Said only when the words change ("5 settings" stays quiet while typing leaves the count as it was).
        var said = SettingsIndex.Status(hits.Count);
        var announce = SettingsIndex.Announces(SearchStatus.Visibility == Visibility.Visible ? SearchStatus.Text : null, said);
        SearchStatus.Text = said;
        SearchStatus.Visibility = Visibility.Visible;
        if (announce) UIElementAutomationPeer.CreatePeerForElement(SearchStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        Page.ScrollToTop();
    }

    /// Opens or closes a section for the search, remembering how it was.
    void Open(Expander e, bool open)
    {
        _wasOpen.TryAdd(e, e.IsExpanded);
        e.IsExpanded = open;
    }

    /// Back to the page shown before, every row and section as it was.
    void EndSearch()
    {
        if (!_searching) return;
        _searching = false;
        foreach (var (row, _) in Rows()) row.Visibility = Visibility.Visible;
        foreach (var (e, was) in _wasOpen) e.IsExpanded = was;
        _wasOpen.Clear();
        foreach (var (_, more) in Mores) more.Visibility = Visibility.Visible;
        foreach (var item in Nav.Items.OfType<ListBoxItem>()) item.Visibility = Visibility.Visible;
        SearchStatus.Visibility = Visibility.Collapsed;
        ShowPage();
        ShowHelper(); // the admin More opens itself again if it needs to (a search may have closed it)
    }
}
