using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace FocusApp;

/// Empty-View Launchpad ("Mini Desktop"): pinned apps grid + automatic default-browser bookmarks bar +
/// existing empty-view actions (New web tab, Add open window).
public partial class LaunchpadView : UserControl
{
    static readonly Color[] BadgePalette =
    [
        Color.FromRgb(0x25, 0x63, 0xEB), // blue
        Color.FromRgb(0x0D, 0x94, 0x88), // teal
        Color.FromRgb(0x7C, 0x3A, 0xED), // violet
        Color.FromRgb(0xD9, 0x77, 0x06), // amber
        Color.FromRgb(0xDC, 0x26, 0x26), // red
        Color.FromRgb(0x05, 0x96, 0x69), // emerald
        Color.FromRgb(0xDB, 0x27, 0x77), // pink
        Color.FromRgb(0x4F, 0x46, 0xE5), // indigo
    ];

    static readonly SolidColorBrush[] BadgeBrushes = CreateBadgeBrushes();

    static SolidColorBrush[] CreateBadgeBrushes()
    {
        var brushes = new SolidColorBrush[BadgePalette.Length];
        for (var i = 0; i < BadgePalette.Length; i++)
        {
            var brush = new SolidColorBrush(BadgePalette[i]);
            brush.Freeze();
            brushes[i] = brush;
        }
        return brushes;
    }

    ViewManager? _views;
    Workspace? _ws;
    Workspace? _renderedWs;
    List<LaunchpadApp> _apps = [];
    List<LaunchpadApp>? _renderedApps;
    string? _renderedPendingAppId;
    BrowserBookmarksResult? _bookmarks;
    string? _pendingAppId;
    string? _renamingAppId;
    int _bookmarksVersion;
    int _renderVersion;
    bool _disposed;

    public event Action? NewWebTabRequested;
    public event Action? AddWindowRequested;
    public event Action<string>? OpenBookmarkInFocusRequested;
    public event Action<string>? OpenBookmarkInBrowserRequested;
    public event Action<string>? ToastRequested;
    public event Action? ContentChanged;
    public event Action? BackRequested;

    public LaunchpadView()
    {
        InitializeComponent();
        Settings.ReadLateMerged += OnSettingsReadLateMerged;
        Settings.LaunchpadChanged += OnSettingsLaunchpadChanged;
    }

    internal void Init(ViewManager views)
    {
        if (_views != null) _views.LaunchpadPendingChanged -= OnPendingChanged;
        _views = views;
        _pendingAppId = views.PendingLaunchpadAppId;
        _views.LaunchpadPendingChanged += OnPendingChanged;
    }

    /// Binds this Launchpad to ws and refreshes header, apps, and bookmarks.
    internal void Bind(Workspace ws, bool showBack = false)
    {
        if (_disposed) return;
        BackButton.Visibility = showBack ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(_ws, ws))
        {
            UnbindWorkspace();
            _ws = ws;
            _ws.PropertyChanged += OnWorkspacePropertyChanged;
        }
        UpdateHeader();
        EnsureAppsLoaded();
        if (!AppsRenderedMatchesCurrent())
            RenderApps();
        if (Settings.Current.ShowLaunchpadBookmarks)
            _ = LoadBookmarksAsync(forceRefresh: false);
        else
            RenderBookmarks();
    }

    /// Unsubscribes from the current workspace cleanly (called on SwitchTo/Unbind/empty->non-empty).
    internal void Unbind()
    {
        _bookmarksVersion++;
        CancelRename();
        UnbindWorkspace();
    }

    /// Permanent teardown when the host ViewWindow closes.
    internal void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unbind();
        Settings.ReadLateMerged -= OnSettingsReadLateMerged;
        Settings.LaunchpadChanged -= OnSettingsLaunchpadChanged;
        if (_views != null)
        {
            _views.LaunchpadPendingChanged -= OnPendingChanged;
            _views = null;
        }
    }

    void UnbindWorkspace()
    {
        CancelRename();
        BackButton.Visibility = Visibility.Collapsed;
        if (_ws == null) return;
        _ws.PropertyChanged -= OnWorkspacePropertyChanged;
        _ws = null;
    }

    void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Workspace.Name) or nameof(Workspace.Colour))
        {
            UpdateHeader();
            ContentChanged?.Invoke();
        }
    }

    string? EffectivePendingAppId() =>
        _views != null && _ws != null && ReferenceEquals(_views.LaunchpadPendingView, _ws)
            ? _pendingAppId
            : null;

    bool AppsRenderedMatchesCurrent() =>
        ReferenceEquals(_renderedWs, _ws)
        && string.Equals(_renderedPendingAppId, EffectivePendingAppId(), StringComparison.Ordinal)
        && _renderedApps != null
        && _renderedApps.SequenceEqual(_apps);

    void OnPendingChanged(string? appId)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnPendingChanged(appId));
            return;
        }
        _pendingAppId = appId;
        if (Visibility == Visibility.Visible && !AppsRenderedMatchesCurrent())
            RenderApps();
    }

    void OnSettingsReadLateMerged()
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            EnsureAppsLoaded();
            if (Visibility == Visibility.Visible)
            {
                if (!AppsRenderedMatchesCurrent()) RenderApps();
                if (Settings.Current.ShowLaunchpadBookmarks)
                    _ = LoadBookmarksAsync(forceRefresh: false);
                else
                    RenderBookmarks();
            }
        });
    }

    void OnSettingsLaunchpadChanged()
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            EnsureAppsLoaded();
            if (Visibility == Visibility.Visible)
            {
                if (!AppsRenderedMatchesCurrent()) RenderApps();
                if (Settings.Current.ShowLaunchpadBookmarks && _bookmarks == null)
                    _ = LoadBookmarksAsync(forceRefresh: false);
                else
                    RenderBookmarks();
            }
        });
    }

    void UpdateHeader()
    {
        if (_ws == null) return;
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(_ws.Colour);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            ViewDot.Fill = brush;
        }
        catch
        {
            ViewDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Accent");
        }
        ViewNameText.Text = _ws.Name;
    }

    // ───────────── Apps loading & rendering ─────────────

    IReadOnlyList<LaunchpadApp> CurrentApps() => Settings.Current.LaunchpadApps ?? _apps;

    void EnsureAppsLoaded()
    {
        if (Settings.Current.LaunchpadApps is { } saved)
        {
            _apps = saved.ToList();
            return;
        }

        // First-run seeding: never persist while Settings.Current.Unread is true!
        var defaults = LaunchpadCatalog.BuildDefaultApps();
        _apps = defaults;
        if (!Settings.Current.Unread)
        {
            Settings.Current.SetLaunchpadApps(defaults);
            Settings.Current.Save();
        }
    }

    void SaveApps(List<LaunchpadApp> updated)
    {
        _apps = updated;
        // Explicit user edits always record _setThisRun so they survive ReadLate()/MergeFrom().
        Settings.Current.SetLaunchpadApps(updated);
        Settings.Current.Save();
        RenderApps();
        ContentChanged?.Invoke();
    }

    void RenderApps()
    {
        var version = ++_renderVersion;
        var activePendingId = EffectivePendingAppId();
        _renderedWs = _ws;
        _renderedApps = _apps.ToList();
        _renderedPendingAppId = activePendingId;
        AppsPanel.Children.Clear();

        for (var i = 0; i < _apps.Count; i++)
        {
            var app = _apps[i];
            var index = i;
            var isPending = string.Equals(app.Id, activePendingId, StringComparison.Ordinal);

            var iconImage = new Image
            {
                Width = 32,
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(iconImage, BitmapScalingMode.HighQuality);

            var fallbackGlyph = new TextBlock
            {
                Text = app.Kind switch
                {
                    LaunchpadAppKind.DefaultBrowser => "\uE774",
                    LaunchpadAppKind.Folder => "\uE8B7",
                    _ => "\uE737"
                },
                FontFamily = (FontFamily)FindResource("Glyphs"),
                FontSize = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            fallbackGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

            var iconHost = new Grid { Width = 32, Height = 32, Margin = new Thickness(0, 2, 0, 6) };
            iconHost.Children.Add(fallbackGlyph);
            iconHost.Children.Add(iconImage);

            var label = new TextBlock
            {
                Text = isPending ? "Opening…" : app.Name,
                FontSize = 11.5,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 30,
                LineHeight = 14,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, isPending ? "Muted" : "Fg");

            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(iconHost);
            content.Children.Add(label);

            var btn = new Button
            {
                Style = (Style)FindResource("LaunchpadTileBtn"),
                Content = content,
                ToolTip = app.Name,
                IsEnabled = !isPending
            };
            AutomationProperties.SetName(btn, isPending ? $"{app.Name} (Opening)" : app.Name);
            btn.Click += (_, _) => OnAppTileClick(app);
            btn.ContextMenu = BuildTileContextMenu(app, index, _apps.Count);

            AppsPanel.Children.Add(btn);
            _ = PopulateTileIconAsync(app, iconImage, fallbackGlyph, version);
        }

        // "+ Add" tile
        var addGlyph = new TextBlock
        {
            Text = "\uE710",
            FontFamily = (FontFamily)FindResource("Glyphs"),
            FontSize = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 8)
        };
        addGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var addLabel = new TextBlock
        {
            Text = "Add",
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        addLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var addStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        addStack.Children.Add(addGlyph);
        addStack.Children.Add(addLabel);

        var addBtn = new Button
        {
            Style = (Style)FindResource("LaunchpadTileBtn"),
            Content = addStack,
            ToolTip = "Add an app or shortcut (or drop a .exe / .lnk here)"
        };
        AutomationProperties.SetName(addBtn, "Add app to launchpad");
        addBtn.Click += (s, _) => OpenAddMenu((Button)s);
        AppsPanel.Children.Add(addBtn);

        ContentChanged?.Invoke();
    }

    async Task PopulateTileIconAsync(LaunchpadApp app, Image targetImage, TextBlock fallback, int version)
    {
        var icon = await LaunchpadCatalog.GetIconAsync(app);
        if (_disposed || version != _renderVersion || icon == null) return;
        targetImage.Source = icon;
        fallback.Visibility = Visibility.Collapsed;
        ContentChanged?.Invoke();
    }

    void OnAppTileClick(LaunchpadApp app)
    {
        if (_ws == null || _views == null) return;
        _views.LaunchFromLaunchpad(_ws, app, () => NewWebTabRequested?.Invoke());
    }

    ContextMenu BuildTileContextMenu(LaunchpadApp app, int index, int count)
    {
        var menu = new ContextMenu();

        var openItem = new MenuItem { Header = "Open" };
        openItem.Click += (_, _) => OnAppTileClick(app);
        menu.Items.Add(openItem);

        var renameItem = new MenuItem { Header = "Rename…" };
        renameItem.Click += (_, _) => BeginRename(app);
        menu.Items.Add(renameItem);

        menu.Items.Add(new Separator());

        var leftItem = new MenuItem { Header = "Move left", IsEnabled = index > 0 };
        leftItem.Click += (_, _) => SaveApps(LaunchpadRules.MoveApp(CurrentApps(), app.Id, -1));
        menu.Items.Add(leftItem);

        var rightItem = new MenuItem { Header = "Move right", IsEnabled = index < count - 1 };
        rightItem.Click += (_, _) => SaveApps(LaunchpadRules.MoveApp(CurrentApps(), app.Id, 1));
        menu.Items.Add(rightItem);

        menu.Items.Add(new Separator());

        var removeItem = new MenuItem { Header = "Remove" };
        removeItem.Click += (_, _) => SaveApps(LaunchpadRules.RemoveApp(CurrentApps(), app.Id));
        menu.Items.Add(removeItem);

        return menu;
    }

    // ───────────── Inline rename ─────────────

    void BeginRename(LaunchpadApp app)
    {
        _renamingAppId = app.Id;
        RenameInput.Text = app.Name;
        RenameBar.Visibility = Visibility.Visible;
        RenameInput.Focus();
        RenameInput.SelectAll();
    }

    void CommitRename()
    {
        if (_renamingAppId is { } id)
        {
            var next = RenameInput.Text.Trim();
            if (next.Length > 0)
                SaveApps(LaunchpadRules.RenameApp(CurrentApps(), id, next));
        }
        CancelRename();
    }

    void CancelRename()
    {
        _renamingAppId = null;
        RenameBar.Visibility = Visibility.Collapsed;
    }

    void RenameSave_Click(object sender, RoutedEventArgs e) => CommitRename();
    void RenameCancel_Click(object sender, RoutedEventArgs e) => CancelRename();

    void RenameInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitRename(); e.Handled = true; }
        else if (e.Key == Key.Escape) { CancelRename(); e.Handled = true; }
    }

    // ───────────── + Add menu & Drag/Drop ─────────────

    void OpenAddMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor };

        var pickInstalled = new MenuItem { Header = "Pick installed app…" };
        var scrollStyle = new Style(typeof(ScrollViewer));
        scrollStyle.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, 420.0));
        scrollStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto));
        pickInstalled.Resources.Add(typeof(ScrollViewer), scrollStyle);

        var loadingItem = new MenuItem { Header = "Loading apps…", IsEnabled = false };
        pickInstalled.Items.Add(loadingItem);
        var submenuVersion = 0;
        pickInstalled.SubmenuOpened += async (_, _) =>
        {
            var version = ++submenuVersion;
            try
            {
                var installed = await LaunchpadCatalog.GetInstalledStartMenuAppsAsync();
                if (_disposed || version != submenuVersion) return;
                pickInstalled.Items.Clear();
                var existingKeys = CurrentApps()
                    .Where(a => a.Kind != LaunchpadAppKind.DefaultBrowser)
                    .Select(a => LaunchpadRules.NormalizeTargetKey(a.Target))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var available = installed.Where(a => !existingKeys.Contains(LaunchpadRules.NormalizeTargetKey(a.Target))).ToList();
                if (available.Count == 0)
                {
                    pickInstalled.Items.Add(new MenuItem { Header = "No additional apps found", IsEnabled = false });
                    return;
                }
                foreach (var candidate in available.Take(200))
                {
                    var item = new MenuItem { Header = candidate.Name };
                    item.Click += (_, _) => AddAppWithFeedback(candidate);
                    pickInstalled.Items.Add(item);
                }
            }
            catch (Exception ex)
            {
                Store.Log($"launchpad: installed apps menu failed: {ex.GetType().Name}");
                if (_disposed || version != submenuVersion) return;
                pickInstalled.Items.Clear();
                pickInstalled.Items.Add(new MenuItem { Header = "Couldn't load installed apps", IsEnabled = false });
            }
        };
        menu.Items.Add(pickInstalled);

        var browseItem = new MenuItem { Header = "Browse for app or shortcut…" };
        browseItem.Click += (_, _) => BrowseForApp();
        menu.Items.Add(browseItem);

        menu.IsOpen = true;
    }

    void BrowseForApp()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add app or shortcut to Launchpad",
            Filter = "Apps and shortcuts (*.exe;*.lnk)|*.exe;*.lnk",
            CheckFileExists = true,
            DereferenceLinks = false
        };
        if (dlg.ShowDialog() != true) return;
        TryAddUserFile(dlg.FileName);
    }

    void TryAddUserFile(string filePath)
    {
        var (app, error) = LaunchpadCatalog.CreateFromUserFile(filePath);
        if (app == null)
        {
            ToastRequested?.Invoke(error ?? "Couldn't add that file to the launchpad.");
            return;
        }
        AddAppWithFeedback(app);
    }

    void AddAppWithFeedback(LaunchpadApp app)
    {
        var (updated, added) = LaunchpadRules.AddApp(CurrentApps(), app);
        if (!added)
        {
            ToastRequested?.Invoke($"{app.Name} is already on the launchpad.");
            return;
        }
        SaveApps(updated);
    }

    void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        SaveApps(LaunchpadCatalog.BuildDefaultApps());
    }

    void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files
            && files.Any(f => LaunchpadRules.IsSafeLocalPath(f)
                && (Directory.Exists(f)
                    || f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
            return;

        const int maxDrop = 10;
        var addedCount = 0;
        var skippedCount = 0;
        var cappedCount = Math.Max(0, files.Length - maxDrop);
        string? lastError = null;
        var current = CurrentApps().ToList();

        foreach (var file in files.Take(maxDrop))
        {
            var (app, error) = LaunchpadCatalog.CreateFromUserFile(file);
            if (app == null) { skippedCount++; lastError = error; continue; }
            var (updated, added) = LaunchpadRules.AddApp(current, app);
            if (added)
            {
                current = updated;
                addedCount++;
            }
            else
            {
                skippedCount++;
                lastError = $"{app.Name} is already on the launchpad.";
            }
        }

        if (addedCount > 0)
        {
            SaveApps(current);
            var totalNotAdded = skippedCount + cappedCount;
            if (totalNotAdded > 0)
            {
                var detail = cappedCount > 0
                    ? $"Added {addedCount} {(addedCount == 1 ? "item" : "items")}; {totalNotAdded} skipped (max {maxDrop} per drop)."
                    : $"Added {addedCount} {(addedCount == 1 ? "item" : "items")}; {skippedCount} skipped.";
                ToastRequested?.Invoke(detail);
            }
        }
        else if (lastError != null)
        {
            ToastRequested?.Invoke(lastError);
        }

        e.Handled = true;
    }

    // ───────────── Default browser bookmarks ─────────────

    async Task LoadBookmarksAsync(bool forceRefresh)
    {
        if (!Settings.Current.ShowLaunchpadBookmarks)
        {
            RenderBookmarks();
            return;
        }
        var version = ++_bookmarksVersion;
        var result = await BrowserBookmarks.LoadAsync(forceRefresh);
        if (_disposed || version != _bookmarksVersion) return;
        _bookmarks = result;
        RenderBookmarks();
        ContentChanged?.Invoke();
    }

    void RenderBookmarks()
    {
        BookmarksPanel.Children.Clear();
        var show = Settings.Current.ShowLaunchpadBookmarks;

        if (!show)
        {
            var hiddenName = _bookmarks?.BrowserName;
            BookmarksSection.Visibility = Visibility.Visible;
            BookmarksHeading.Text = hiddenName != null ? $"{hiddenName} bookmarks" : "Browser bookmarks";
            ToggleBookmarksBtn.Content = "Show";
            AutomationProperties.SetName(ToggleBookmarksBtn, hiddenName != null ? $"Show {hiddenName} bookmarks" : "Show browser bookmarks");
            RefreshBookmarksBtn.Visibility = Visibility.Collapsed;
            BookmarksPanel.Visibility = Visibility.Collapsed;
            ShowBookmarksLink.Visibility = Visibility.Visible;
            ShowBookmarksLink.Content = hiddenName != null ? $"Show {hiddenName} bookmarks" : "Show browser bookmarks";
            return;
        }

        if (_bookmarks == null || !_bookmarks.Supported || _bookmarks.Items.Count == 0)
        {
            BookmarksSection.Visibility = Visibility.Collapsed;
            return;
        }

        BookmarksSection.Visibility = Visibility.Visible;
        var browserName = _bookmarks.BrowserName ?? "Browser";

        BookmarksHeading.Text = $"{browserName} bookmarks";
        ToggleBookmarksBtn.Content = "Hide";
        AutomationProperties.SetName(ToggleBookmarksBtn, $"Hide {browserName} bookmarks");
        RefreshBookmarksBtn.Visibility = Visibility.Visible;
        BookmarksPanel.Visibility = Visibility.Visible;
        ShowBookmarksLink.Visibility = Visibility.Collapsed;
        ShowBookmarksLink.Content = $"Show {browserName} bookmarks";

        foreach (var node in _bookmarks.Items)
        {
            var chip = node.IsFolder
                ? BuildFolderChip(node, browserName)
                : BuildUrlChip(node, browserName);
            BookmarksPanel.Children.Add(chip);
        }
    }

    Button BuildUrlChip(BookmarkNode node, string browserName)
    {
        var url = node.Url!;
        var badgeBrush = BadgeBrushes[LaunchpadRules.BookmarkColorIndex(url, BadgeBrushes.Length)];
        var badge = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = badgeBrush,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = LaunchpadRules.BookmarkMonogram(url, node.Title),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var title = new TextBlock
        {
            Text = node.Title,
            FontSize = 12,
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(badge);
        row.Children.Add(title);

        var btn = new Button
        {
            Style = (Style)FindResource("BookmarkChipBtn"),
            Content = row,
            ToolTip = $"{node.Title}\n{LaunchpadRules.HostOf(url)}"
        };
        AutomationProperties.SetName(btn, node.Title);
        btn.Click += (_, _) => OpenBookmarkInFocus(url);

        var menu = new ContextMenu();
        var focusItem = new MenuItem { Header = "Open in Focus tab" };
        focusItem.Click += (_, _) => OpenBookmarkInFocus(url);
        menu.Items.Add(focusItem);

        var browserItem = new MenuItem { Header = $"Open in {browserName}" };
        browserItem.Click += (_, _) => OpenBookmarkInBrowser(url);
        menu.Items.Add(browserItem);

        btn.ContextMenu = menu;
        return btn;
    }

    Button BuildFolderChip(BookmarkNode folder, string browserName)
    {
        var glyph = new TextBlock
        {
            Text = "\uE8B7",
            FontFamily = (FontFamily)FindResource("Glyphs"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var title = new TextBlock
        {
            Text = folder.Title,
            FontSize = 12,
            MaxWidth = 140,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var chevron = new TextBlock
        {
            Text = "\uE70D",
            FontFamily = (FontFamily)FindResource("Glyphs"),
            FontSize = 9,
            Margin = new Thickness(5, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        chevron.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(glyph);
        row.Children.Add(title);
        row.Children.Add(chevron);

        var btn = new Button
        {
            Style = (Style)FindResource("BookmarkChipBtn"),
            Content = row,
            ToolTip = folder.Title
        };
        AutomationProperties.SetName(btn, $"{folder.Title} folder");
        btn.Click += (s, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = (UIElement)s };
            PopulateFolderMenu(menu.Items, folder.Children!, browserName);
            menu.IsOpen = true;
        };
        return btn;
    }

    void PopulateFolderMenu(ItemCollection items, IReadOnlyList<BookmarkNode> children, string browserName)
    {
        foreach (var child in children)
        {
            if (child.IsFolder && child.Children != null)
            {
                var sub = new MenuItem { Header = child.Title };
                PopulateFolderMenu(sub.Items, child.Children, browserName);
                items.Add(sub);
            }
            else if (child.Url is { } url && SafeLinks.IsWebUrl(url))
            {
                var item = new MenuItem { Header = child.Title, ToolTip = LaunchpadRules.HostOf(url) };
                item.Click += (_, _) => OpenBookmarkInFocus(url);
                items.Add(item);
            }
        }
    }

    void OpenBookmarkInFocus(string url)
    {
        if (!SafeLinks.IsWebUrl(url)) return;
        OpenBookmarkInFocusRequested?.Invoke(url);
    }

    void OpenBookmarkInBrowser(string url)
    {
        if (!SafeLinks.IsWebUrl(url)) return;
        OpenBookmarkInBrowserRequested?.Invoke(url);
    }

    void RefreshBookmarks_Click(object sender, RoutedEventArgs e)
    {
        BrowserBookmarks.InvalidateCache();
        _ = LoadBookmarksAsync(forceRefresh: true);
    }

    void ToggleBookmarks_Click(object sender, RoutedEventArgs e)
    {
        var next = !Settings.Current.ShowLaunchpadBookmarks;
        Settings.Current.ShowLaunchpadBookmarks = next;
        Settings.Current.Save();
        if (next)
            _ = LoadBookmarksAsync(forceRefresh: false);
        else
            RenderBookmarks();
        ContentChanged?.Invoke();
    }

    void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && BackButton.Visibility == Visibility.Visible && _renamingAppId == null)
        {
            e.Handled = true;
            BackRequested?.Invoke();
        }
    }

    void NewWebTab_Click(object sender, RoutedEventArgs e) => NewWebTabRequested?.Invoke();
    void AddWindow_Click(object sender, RoutedEventArgs e) => AddWindowRequested?.Invoke();
}
