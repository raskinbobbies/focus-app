using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusApp;

/// A row of the Don't add automatically list (Settings.IgnoredApps; "Ignored apps" before the lists were renamed).
public sealed record IgnoredApp(string Name)
{
    public string RemoveLabel => $"Remove {Name} from the Don't add automatically list";
}

/// A row of the Hands off list (Decision 18).
public sealed record HandsOffApp(string Name)
{
    public string RemoveLabel => $"Remove {Name} from the Hands off list";
}

/// The settings page (build plan item 6, PR 6a), opened from the tray menu and the view menu. One
/// window: opening it again brings it forward. Each change is saved to settings.json as it's made.
public partial class SettingsWindow : Window
{
    static SettingsWindow? _open;
    // The page last shown, by its place in Nav: opening Settings again in this run starts there. Not saved.
    static int _lastPage;
    readonly ObservableCollection<IgnoredApp> _ignored = new();
    readonly ObservableCollection<HandsOffApp> _handsOff = new();
    bool _loading;
    readonly ViewManager _views;

    /// Shows the settings window, or brings the open one forward. owner: the view window in front, if any,
    /// so a new settings window can't open behind it. page: a SettingsIndex page to show (a "Settings" link on an
    /// "it's off" note), null for the one shown last. search: typed into the search box (a setting picked in the quick
    /// switcher); Esc then shows that page.
    public static void Open(Window? owner, ViewManager views, int? page = null, string? search = null)
    {
        if (_open == null)
        {
            _open = new SettingsWindow(views);
            if (owner is { IsVisible: true }) { _open.Owner = owner; _open.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            _open.Show();
        }
        if (page is { } p) { _open.ClearSearch(); _open.Nav.SelectedIndex = p; }
        if (search != null) _open.SearchBox.Text = search;
        if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
        _open.Activate();
    }

    SettingsWindow(ViewManager views)
    {
        _views = views;
        InitializeComponent();
        Theme.Track(this);
        Closed += (_, _) => _open = null;
        // The helper started (here, or from a drop's offer), stopped, or was installed or removed while this is
        // open: the line and buttons follow.
        void Started(bool _) => ShowHelper();
        AdminHelper.Started += Started;
        AdminHelper.Stopped += ShowHelper;
        AdminHelper.InstallChanged += ShowHelper; // installed, updated or removed from a drop's offer too
        Closed += (_, _) => { AdminHelper.Started -= Started; AdminHelper.Stopped -= ShowHelper; AdminHelper.InstallChanged -= ShowHelper; };
        // The tray (or Task Manager) may have changed it while this was open.
        Activated += (_, _) => Startup.IsChecked = StartWithWindows.IsOn();
        // A rule made from a tab or an email menu, or a view renamed or deleted, while this was open.
        Activated += (_, _) => ShowRules(onlyIfChanged: true);
        _views.Views.CollectionChanged += ViewsChanged;
        Closed += (_, _) => _views.Views.CollectionChanged -= ViewsChanged;
        void TaskPipeChanged() => Dispatcher.BeginInvoke(ShowTaskPipeStatus);
        _views.TaskPipeStateChanged += TaskPipeChanged;
        Closed += (_, _) => _views.TaskPipeStateChanged -= TaskPipeChanged;
        void AllowTaskOpenViewsChanged() => Dispatcher.BeginInvoke(() =>
        {
            TaskOpenViews.IsChecked = Settings.Current.AllowTaskOpenViews;
            ShowTaskPipeStatus();
        });
        _views.AllowTaskOpenViewsChanged += AllowTaskOpenViewsChanged;
        Closed += (_, _) => _views.AllowTaskOpenViewsChanged -= AllowTaskOpenViewsChanged;
        void UpdatesChanged() => Dispatcher.BeginInvoke(ShowUpdates);
        _views.Updates.Changed += UpdatesChanged;
        Closed += (_, _) => _views.Updates.Changed -= UpdatesChanged;
        // Esc empties a half-typed name box first, then clears a search (and brings back the page shown before);
        // with neither, it closes the window.
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (e.OriginalSource is TextBox { Text.Length: > 0 } box && box != SearchBox) { box.Clear(); Say(null); e.Handled = true; }
            else if (ClearSearch()) e.Handled = true;
            else Close();
        };

        // Decision 15: no supported default browser (none, Internet Explorer, an unknown one) leaves Built-in only.
        var browser = DefaultBrowser.Find();
        WebInBrowser.Content = browser != null ? $"Default browser ({browser.Name})" : "Default browser (none supported)";
        WebInBrowser.IsEnabled = browser != null;
        ShowHelper();
        Ignored.ItemsSource = _ignored;
        _ignored.CollectionChanged += (_, _) => ShowEmpty();
        HandsOffRows.ItemsSource = _handsOff;
        _handsOff.CollectionChanged += (_, _) => ShowEmpty();
        // The tab menu's Hands off (and its Undo) change the list while this is open.
        void HandsOffChanged() => Dispatcher.BeginInvoke(SyncHandsOff);
        Settings.Current.HandsOffApps.Changed += HandsOffChanged;
        Closed += (_, _) => Settings.Current.HandsOffApps.Changed -= HandsOffChanged;
        ShowSettings();
        Nav.SelectedIndex = _lastPage; // the page shown last, for this run (Nav_SelectionChanged shows it)
        // A late read of settings.json merged its values in (on the saving thread): show them, or the next click
        // here would save over them with what was shown before.
        void Merged() => Dispatcher.BeginInvoke(ShowSettings);
        Settings.ReadLateMerged += Merged;
        Closed += (_, _) => Settings.ReadLateMerged -= Merged;
        void StripChanged() => Dispatcher.BeginInvoke(() => ViewStrip.IsChecked = Settings.Current.ShowViewStrip);
        Settings.ViewStripChanged += StripChanged;
        Closed += (_, _) => Settings.ViewStripChanged -= StripChanged;

        // Never taller than its monitor's work area, and all of it on screen (the page scrolls).
        SourceInitialized += (_, _) =>
        {
            FitHeight(Owner);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(MoveHook);
        };
        Loaded += (_, _) => { FitHeight(null); KeepOnScreen(); };
        // Onto another monitor (Win+Shift+arrow, or a drag): capped to its work area at once, moved onto it once
        // the move ends, so it never jumps out from under the pointer mid-drag.
        LocationChanged += (_, _) => { if (FitHeight(null) && !_inMove) PostKeepOnScreen(); };
    }

    /// The Hands off rows follow the list, unless they already show it (this window's own Add or Remove).
    void SyncHandsOff()
    {
        var now = Settings.Current.HandsOffApps.Entries;
        if (_handsOff.Select(a => a.Name).SequenceEqual(now)) return;
        _handsOff.Clear();
        foreach (var a in now) _handsOff.Add(new(a));
    }

    /// Every control set from Settings.Current: at the start, and again after a late read merged settings.json.
    void ShowSettings()
    {
        var s = Settings.Current;
        _loading = true;
        foreach (var r in Looks.Children.OfType<RadioButton>()) r.IsChecked = (Appearance)r.Tag == s.Appearance;
        foreach (var r in SwitcherKey.Children.OfType<RadioButton>()) r.IsChecked = (SwitcherShortcut)r.Tag == s.SwitcherShortcut;
        foreach (var r in Positions.Children.OfType<RadioButton>()) r.IsChecked = (StripEdge)r.Tag == s.StripPosition;
        foreach (var r in Areas.Children.OfType<RadioButton>()) r.IsChecked = (TabArea)r.Tag == s.NewTabArea;
        (WebInBrowser.IsEnabled && !s.BuiltInWebTabs ? WebInBrowser : WebBuiltIn).IsChecked = true;
        _loading = false;
        _ignored.Clear();
        foreach (var a in s.IgnoredApps) _ignored.Add(new(a));
        _handsOff.Clear();
        foreach (var a in s.HandsOffApps) _handsOff.Add(new(a));
        ShowEmpty();
        ShowRules();
        NewWindowsJoin.IsChecked = s.NewWindowsJoin;
        ViewStrip.IsChecked = s.ShowViewStrip;
        Overlay.IsChecked = s.ShowViewOverlay;
        OverlayFullScreen.IsEnabled = s.ShowViewOverlay;
        TaskOpenViews.IsChecked = s.AllowTaskOpenViews;
        ShowTaskPipeStatus();
        OverlayFullScreen.IsChecked = s.HideOverlayInFullScreen;
        OverviewKey.IsChecked = s.OverviewShortcut;
        SavePower.IsChecked = s.SaveBackgroundPower;
        SplitPanes.IsChecked = s.SplitPanes;
        OutlookCategories.IsChecked = s.ChangeOutlookCategories;
        Startup.IsChecked = StartWithWindows.IsOn();
        CheckUpdates.IsChecked = s.CheckForUpdates;
        ShowUpdates();
        // Only the global keys Focus holds now (ShortcutList); read again on a late read of settings.json.
        ShowKeys();
    }

    void ShowKeys()
    {
        var s = Settings.Current;
        Keys.ItemsSource = ShortcutList.Build(_views.HotkeyRegistered, s.OverviewShortcut, s.SwitcherShortcut, _views.SwitcherConflict);
    }

    /// The pages, in Nav's order: Nav's selected item shows its page and hides the rest.
    StackPanel[] Pages => [GeneralPage, ViewsPage, RulesPage, AppsPage, EmailPage, ShortcutsPage, UpdatesPage, HandsOffPage];

    /// A page picked in the left list (click, arrows, Home/End): shown at once, from its top. Nothing is ever left
    /// unselected, so one page always shows. The problem line belongs to the page it was said on: cleared.
    void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedIndex < 0) { Nav.SelectedIndex = _lastPage; return; }
        _lastPage = Nav.SelectedIndex;
        Say(null);
        // A page picked while searching ends the search (without bringing back the page shown before it).
        if (_searching) SearchBox.Clear();
        ShowPage();
    }

    /// A click on the page already picked ends a search, like a click on any other page (picking it again raises no
    /// SelectionChanged). Any other click selects first, and Nav_SelectionChanged ends the search.
    void Nav_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_searching && e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(Nav, d) is ListBoxItem { IsSelected: true })
            SearchBox.Clear();
    }

    /// Shows the page _lastPage names and hides the rest, from its top.
    void ShowPage()
    {
        var pages = Pages;
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == _lastPage ? Visibility.Visible : Visibility.Collapsed;
        Page.ScrollToTop();
    }

    // The XAML's MinHeight, kept while the work area has room for it.
    const double MinHeightWanted = 440;
    IntPtr _fitMonitor, _moveMonitor;
    uint _fitDpi;
    bool _inMove;

    /// Caps the height at the work area of the monitor this window is on, or, before it is placed, its owner's
    /// (where CenterOwner puts it; without an owner WPF centres it on the monitor it was made on, this one's).
    /// True when the monitor or scale changed since the last time.
    bool FitHeight(Window? on)
    {
        var hwnd = new WindowInteropHelper(on ?? this).Handle;
        if (hwnd == IntPtr.Zero) return false;
        var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var dpi = Native.GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        if (mon == _fitMonitor && dpi == _fitDpi) return false;
        (_fitMonitor, _fitDpi) = (mon, dpi);
        MaxHeight = Native.MonitorInfo(mon).rcWork.Height * 96.0 / dpi;
        // WPF puts MinHeight above MaxHeight: on a work area shorter than the XAML's 440, the cap wins.
        MinHeight = Math.Min(MinHeightWanted, MaxHeight);
        return true;
    }

    /// Dragged across monitors, LocationChanged comes before WM_DPICHANGED and may have capped the height at the
    /// new monitor with the old scale: worked out again with the new one.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _fitDpi = 0;
        FitHeight(null);
        if (!_inMove) PostKeepOnScreen(); // a scale change in Windows' settings, or a move by the keyboard
    }

    /// A drag that ended on another monitor (one perhaps shorter than the window was): moved fully onto it.
    IntPtr MoveHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
        if (msg == WM_ENTERSIZEMOVE)
        {
            _inMove = true;
            _moveMonitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            _inMove = false;
            FitHeight(null);
            if (Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST) != _moveMonitor) PostKeepOnScreen();
        }
        return IntPtr.Zero;
    }

    /// After the layout that the new MaxHeight starts, so the window's rectangle is its new size.
    void PostKeepOnScreen() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepOnScreen));

    /// Moves it fully into its monitor's work area, for when it was centred before its height was capped.
    void KeepOnScreen()
    {
        UpdateLayout();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!Native.GetWindowRect(hwnd, out var r)) return;
        var work = Native.MonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST)).rcWork;
        var x = Math.Clamp(r.Left, work.Left, Math.Max(work.Left, work.Right - r.Width));
        var y = Math.Clamp(r.Top, work.Top, Math.Max(work.Top, work.Bottom - r.Height));
        if (x == r.Left && y == r.Top) return;
        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// The ignored and Hands off lists scroll inside the page: the wheel moves a list while it can go that way,
    /// then the page (a ScrollViewer otherwise keeps every turn of the wheel over it, even with nothing to scroll).
    void List_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer list) return;
        var canMove = e.Delta > 0 ? list.VerticalOffset > 0.5 : list.VerticalOffset < list.ScrollableHeight - 0.5;
        if (canMove) return;
        e.Handled = true;
        Page.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = list });
    }

    void ShowEmpty()
    {
        NoIgnored.Visibility = _ignored.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoHandsOff.Visibility = _handsOff.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void HandsOffName_TextChanged(object sender, TextChangedEventArgs e)
    {
        Say(null);
    }

    void HandsOffName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        HandsOffAdd_Click(sender, e);
    }

    /// The typed name, as a path, "MapleStory" or "MapleStory.exe", is kept as "MapleStory.exe". Its windows
    /// Focus holds go back to the desktop (ViewManager.GiveBackHandsOff, on HandsOffList.Changed).
    void HandsOffAdd_Click(object sender, RoutedEventArgs e)
    {
        var entry = HandsOffList.Entry(HandsOffName.Text);
        if (entry.Length == 0) { HandsOffName.Focus(); return; }
        if (entry.Replace("*", "").IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Say("That isn't a program name. Type one like MapleStory.exe.");
            return;
        }
        if (!Settings.Current.HandsOffApps.Add(entry)) Say($"{entry} is already on the Hands off list.");
        else
        {
            _handsOff.Add(new(entry));
            HandsOffName.Clear();
            Say(null);
            Persist();
        }
        HandsOffName.Focus();
    }

    void HandsOffRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HandsOffApp app }) return;
        Settings.Current.HandsOffApps.Remove(app.Name);
        _handsOff.Remove(app);
        Say(null);
        Persist();
        HandsOffName.Focus();
    }

    /// Applies at once to every Focus window and web page (Theme.Apply), then is saved.
    void Look_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: Appearance look }) return;
        Settings.Current.Appearance = look;
        Theme.Apply();
        Persist();
        _views.NotifyThemeChanged(look);
    }

    void SwitcherKey_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: SwitcherShortcut shortcut }) return;
        if (!_views.SetSwitcherShortcut(shortcut)) Say("Couldn't save settings. This change lasts until Focus quits.");
        ShowKeys();
    }

    void Edge_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: StripEdge edge }) return;
        Settings.Current.StripPosition = edge;
        Persist();
    }

    void Area_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: TabArea area }) return;
        Settings.Current.NewTabArea = area;
        Persist();
    }

    void Web_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Settings.Current.BuiltInWebTabs = sender == WebBuiltIn;
        Persist();
    }

    void AppName_TextChanged(object sender, TextChangedEventArgs e)
    {
        Say(null);
    }

    void AppName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddTyped();
    }

    void Add_Click(object sender, RoutedEventArgs e) => AddTyped();

    /// The typed name, as a path, "notepad" or "notepad.exe", is kept as "notepad.exe".
    void AddTyped()
    {
        var key = Settings.AppKey(AppName.Text);
        if (key.Length == 0) { AppName.Focus(); return; }
        if (key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Say("That isn't a program name. Type one like notepad.exe.");
            return;
        }
        if (AddApp(key + ".exe")) AppName.Clear();
        AppName.Focus();
    }

    bool AddApp(string name)
    {
        if (!Settings.Current.Ignore(name))
        {
            Say($"{name} is already in the Don't add automatically list.");
            return false;
        }
        _ignored.Add(new(Settings.Current.IgnoredApps[^1]));
        Say(null);
        Persist();
        Efficiency.Recheck(); // a newly ignored app comes out of efficiency mode
        return true;
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: IgnoredApp app }) return;
        Settings.Current.Unignore(app.Name);
        Say(null);
        Persist();
        Efficiency.Recheck(); // no longer ignored: it may be throttled again
        var i = _ignored.IndexOf(app);
        _ignored.Remove(app);
        // The ✕ that had the keyboard is gone: the next row's ✕, else the name box.
        Dispatcher.BeginInvoke(() =>
        {
            var next = _ignored.Count == 0 ? null
                : Ignored.ItemContainerGenerator.ContainerFromIndex(Math.Min(i, _ignored.Count - 1)) as DependencyObject;
            if (next != null && FindButton(next) is { } b) b.Focus();
            else AppName.Focus();
        });
    }

    static Button? FindButton(DependencyObject o)
    {
        if (o is Button b) return b;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
            if (FindButton(VisualTreeHelper.GetChild(o, i)) is { } found) return found;
        return null;
    }

    /// The apps with a window open (one row each, with its icon), in the shared menu style.
    void Pick_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = PickButton, Placement = PlacementMode.Bottom };
        // Fetching an icon can take up to 50 ms (TabNative.WindowIcon): rows past the budget go without.
        var budget = System.Diagnostics.Stopwatch.StartNew();
        var apps = Native.ListAppWindows(IntPtr.Zero).Where(w => w.Process != "?")
            .GroupBy(w => w.Process, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            var name = app.Key + ".exe";
            var first = app.First();
            var item = new MenuItem
            {
                Header = new TextBlock { Text = name }, // a TextBlock, so underscores show
                InputGestureText = app.Count() > 1 ? $"{app.Count()} windows"
                    : first.Title.Length > 40 ? first.Title[..40] + "…" : first.Title,
            };
            AutomationProperties.SetName(item, name);
            AutomationProperties.SetHelpText(item, item.InputGestureText);
            if (budget.ElapsedMilliseconds < 200 && TabNative.WindowIcon(first.Hwnd) is { } icon)
            {
                var img = new Image { Source = icon, Width = 16, Height = 16 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                item.Icon = img;
            }
            if (Settings.Current.IsIgnored(app.Key))
            {
                item.IsEnabled = false;
                item.ToolTip = "Already in the list";
                ToolTipService.SetShowOnDisabled(item, true);
            }
            item.Click += (_, _) => AddApp(name);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No other apps have a window open", IsEnabled = false });
        menu.IsOpen = true;
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        var on = Startup.IsChecked == true; // already toggled by the click
        if (StartWithWindows.Set(on)) { Say(null); return; }
        Startup.IsChecked = !on;
        Say("Couldn't change Start with Windows.");
    }

    void Overlay_Click(object sender, RoutedEventArgs e)
    {
        var shown = Overlay.IsChecked == true;
        OverlayFullScreen.IsEnabled = shown;
        if (!ViewOverlay.SetShown(shown)) Say("Couldn't save settings. This change lasts until Focus quits.");
    }

    void TaskOpenViews_Click(object sender, RoutedEventArgs e)
    {
        if (!_views.SetAllowTaskOpenViews(TaskOpenViews.IsChecked == true, fromExternal: false)) Say("Couldn't save settings. This change lasts until Focus quits.");
        ShowTaskPipeStatus();
    }

    void ShowTaskPipeStatus()
    {
        var next = Settings.Current.AllowTaskOpenViews && _views.TaskPipeBindFailed
            ? Visibility.Visible : Visibility.Collapsed;
        var was = TaskOpenViewsStatus.Visibility;
        TaskOpenViewsStatus.Visibility = next;
        if (next == Visibility.Visible && was != Visibility.Visible)
            UIElementAutomationPeer.CreatePeerForElement(TaskOpenViewsStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void OverlayFullScreen_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewOverlay.SetHideInFullScreen(OverlayFullScreen.IsChecked == true)) Say("Couldn't save settings. This change lasts until Focus quits.");
    }

    void OverviewKey_Click(object sender, RoutedEventArgs e)
    {
        if (!_views.SetOverviewShortcut(OverviewKey.IsChecked == true)) Say("Couldn't save settings. This change lasts until Focus quits.");
        ShowKeys();
    }

    void NewWindowsJoin_Click(object sender, RoutedEventArgs e)
    {
        Settings.Current.NewWindowsJoin = NewWindowsJoin.IsChecked == true;
        Persist();
    }

    void ViewStrip_Click(object sender, RoutedEventArgs e)
    {
        Settings.Current.ShowViewStrip = ViewStrip.IsChecked == true;
        Persist();
    }

    void SplitPanes_Click(object sender, RoutedEventArgs e)
    {
        Settings.Current.SplitPanes = SplitPanes.IsChecked == true;
        ViewWindow.SplitPanesChanged(); // other panes' windows show, or hide
        Persist();
    }

    /// Not saved (Settings.ChangeOutlookCategories): it lasts until Focus quits.
    /// The mail rules' "Paused" notes follow it at once.
    void OutlookCategories_Click(object sender, RoutedEventArgs e)
    {
        _views.SetCategoryWrites(OutlookCategories.IsChecked == true);
        ShowRules();
    }

    void SavePower_Click(object sender, RoutedEventArgs e)
    {
        Settings.Current.SaveBackgroundPower = SavePower.IsChecked == true;
        Persist();
        Efficiency.Recheck(); // off: every app comes out of efficiency mode now
    }

    void ShowUpdates()
    {
        var u = _views.Updates;
        UpdateVersion.Text = $"Current version: {u.CurrentVersionText}";
        var hasStatus = !string.IsNullOrEmpty(u.StatusText);
        var changed = UpdateStatus.Text != u.StatusText;
        UpdateStatus.Text = u.StatusText;
        UpdateStatus.Visibility = hasStatus ? Visibility.Visible : Visibility.Collapsed;
        if (hasStatus && changed)
            UIElementAutomationPeer.CreatePeerForElement(UpdateStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        UpdateCheckButton.IsEnabled = !u.IsBusy;
        UpdateInstallButton.IsEnabled = !u.IsBusy;
        UpdateInstallButton.Visibility = u.HasUpdate ? Visibility.Visible : Visibility.Collapsed;
        if (SettingsIndex.UpdatesPage < Nav.Items.Count && Nav.Items[SettingsIndex.UpdatesPage] is ListBoxItem updatesTab)
            updatesTab.Tag = u.HasUpdate ? "Update" : null;
    }

    void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        Settings.Current.CheckForUpdates = CheckUpdates.IsChecked == true;
        Persist();
    }

    async void UpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        Say(null);
        try { await _views.Updates.CheckAsync(quiet: false); }
        catch (Exception ex) { Store.Log($"[updates] check from Settings: {ex}"); }
    }

    async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        Say(null);
        try { await _views.Updates.InstallAsync(); }
        catch (Exception ex) { Store.Log($"[updates] install from Settings: {ex}"); }
    }

    void ReportGlitch_Click(object sender, RoutedEventArgs e)
    {
        ReportGlitchStatus.Text = GlitchRules.SavedMessage(Glitch.WriteReport(), Glitch.LastCount);
        ReportGlitchStatus.Visibility = Visibility.Visible;
        UIElementAutomationPeer.CreatePeerForElement(ReportGlitchStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// The admin helper's line and buttons (docs/ELEVATED_APPS.md): Install or Update, and Remove.
    void ShowHelper()
    {
        var s = AdminHelper.Check();
        var running = AdminHelper.Client != null;
        HelperState.Text = s == HelperInstall.State.Installed && running
            ? "The admin helper is running. Drag an admin window onto the drop strip to add it."
            : AdminHelper.Describe(s);
        HelperStartButton.Visibility = s == HelperInstall.State.Installed && !running && !Native.SelfElevated ? Visibility.Visible : Visibility.Collapsed;
        HelperInstallButton.Content = s == HelperInstall.State.Mismatch ? "Update admin helper" : "Install admin helper";
        HelperInstallButton.Visibility = s is HelperInstall.State.NotInstalled or HelperInstall.State.Mismatch ? Visibility.Visible : Visibility.Collapsed;
        // Not for Unsafe: an elevated rmdir of a folder this user can change could be steered elsewhere.
        HelperRemoveButton.Visibility = s is HelperInstall.State.Installed or HelperInstall.State.Mismatch ? Visibility.Visible : Visibility.Collapsed;
        // Admin windows an earlier session left hidden (WindowGuard.RestoreOrphans): the helper shows them.
        var n = s == HelperInstall.State.Installed && !Native.SelfElevated ? WindowGuard.PruneHiddenAdmin() : 0;
        HiddenAdminState.Text = n == 0 ? "" : $"{(n == 1 ? "An admin window from an earlier session" : $"{n} admin windows from an earlier session")} may still be hidden. "
            + $"Showing {(n == 1 ? "it" : "them")} starts the admin helper (again, if it's running). {AdminHelper.CheckPrompt}";
        HiddenAdminState.Visibility = HiddenAdminButton.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void HiddenAdmin_Click(object sender, RoutedEventArgs e)
    {
        AdminHelper.AskShowOrphans();
        ShowHelper();
    }

    /// The same start as a drop's Start offer (its prompt, CheckPrompt's line above). Only from this click.
    async void HelperStart_Click(object sender, RoutedEventArgs e)
    {
        Say(null);
        await HelperRun("start", hwnd => AdminHelper.StartFromSettings(hwnd, (text, _, _) => Say(text)));
    }

    async void HelperInstall_Click(object sender, RoutedEventArgs e) => await HelperRun("install", async hwnd => Say(await AdminHelper.Install(hwnd)));
    async void HelperRemove_Click(object sender, RoutedEventArgs e) => await HelperRun("remove", async hwnd => Say(await AdminHelper.Remove(hwnd)));

    /// The helper buttons' work, off while it runs. Never throws: these are async void click handlers, and
    /// an exception reaching the dispatcher would end Focus.
    async Task HelperRun(string what, Func<IntPtr, Task> run)
    {
        HelperStartButton.IsEnabled = HelperInstallButton.IsEnabled = HelperRemoveButton.IsEnabled = false;
        try
        {
            await run(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        }
        catch (Exception ex)
        {
            Store.Log($"[helper] {what} from Settings: {ex}");
            Say($"Couldn't {what} the admin helper.");
        }
        finally
        {
            HelperStartButton.IsEnabled = HelperInstallButton.IsEnabled = HelperRemoveButton.IsEnabled = true;
        }
        try { ShowHelper(); } catch (Exception ex) { Store.Log($"[helper] settings refresh: {ex}"); }
    }

    /// Saves settings.json; if that fails (Settings.Save logs why), the change still holds until Focus quits.
    void Persist()
    {
        if (!Settings.Current.Save()) Say("Couldn't save settings. This change lasts until Focus quits.");
    }

    /// The line above the page: why something didn't happen, read out by screen readers. Null hides it.
    void Say(string? text)
    {
        if (text == null) { Problem.Visibility = Visibility.Collapsed; return; }
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
        UIElementAutomationPeer.CreatePeerForElement(Problem)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
