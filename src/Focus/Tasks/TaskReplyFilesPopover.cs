using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FocusApp.Tasks;

/// Compact Fluent popover anchored below TaskReplyFilesButton for selecting open Office files in the active
/// Task view and opening an Outlook Reply / Reply all draft with those attachments via Task.
sealed class TaskReplyFilesPopover : Window
{
    readonly FrameworkElement _anchor;
    readonly Func<CancellationToken, Task<IReadOnlyList<ReplyFileItem>>> _scan;
    readonly Func<bool, IReadOnlyList<string>, CancellationToken, Task<TaskCallResult>> _send;
    readonly Action<bool, int> _onSuccess;

    readonly Grid _root = new() { Margin = new Thickness(8, 6, 8, 12) };
    readonly Border _card;
    readonly TextBlock _subtitleText = new();
    readonly Button _refreshBtn;
    readonly StackPanel _listPanel = new();
    readonly TextBlock _stateText = new();
    readonly TextBlock _statusText = new();
    readonly Button _replyAllBtn;
    readonly Button _replyBtn;

    readonly List<(ReplyFileItem Item, CheckBox Box)> _rows = new();
    CancellationTokenSource? _opCts;
    IntPtr _hwnd;
    bool _scanning;
    bool _sending;
    bool _closing;
    bool _updatingChecks;

    public TaskReplyFilesPopover(
        Window owner,
        FrameworkElement anchor,
        string? taskTitle,
        Func<CancellationToken, Task<IReadOnlyList<ReplyFileItem>>> scan,
        Func<bool, IReadOnlyList<string>, CancellationToken, Task<TaskCallResult>> send,
        Action<bool, int> onSuccess)
    {
        _anchor = anchor;
        _scan = scan;
        _send = send;
        _onSuccess = onSuccess;

        Owner = owner;
        Title = "Reply with files";
        AutomationProperties.SetName(this, "Reply with files");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 340;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "Fg");
        SetResourceReference(Ui.AnimateProperty, SystemParameters.ClientAreaAnimationKey);
        Theme.Track(this);

        var app = Application.Current;
        var body = new StackPanel();

        // Header: title + compact Refresh icon button.
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        _refreshBtn = new Button
        {
            Content = "\uE72C",
            Style = (Style)app.FindResource("IconBtn"),
            Width = 26,
            Height = 26,
            FontSize = 13,
            ToolTip = "Refresh open files",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_refreshBtn, "Refresh open files");
        _refreshBtn.Click += (_, _) => _ = RunScanAsync();
        DockPanel.SetDock(_refreshBtn, Dock.Right);
        header.Children.Add(_refreshBtn);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = new TextBlock
        {
            Text = "Reply with files",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        titleStack.Children.Add(heading);

        _subtitleText.FontSize = 11.5;
        _subtitleText.TextTrimming = TextTrimming.CharacterEllipsis;
        _subtitleText.Margin = new Thickness(0, 1, 6, 0);
        _subtitleText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        titleStack.Children.Add(_subtitleText);
        UpdateTaskTitle(taskTitle);

        header.Children.Add(titleStack);
        body.Children.Add(header);

        // Scanning / empty placeholder.
        _stateText.FontSize = 12.5;
        _stateText.TextWrapping = TextWrapping.Wrap;
        _stateText.Margin = new Thickness(0, 4, 0, 4);
        _stateText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        body.Children.Add(_stateText);

        // Scrollable file list.
        var scroller = new ScrollViewer
        {
            MaxHeight = 240,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _listPanel,
        };
        body.Children.Add(scroller);

        // Inline status / error message.
        _statusText.FontSize = 12;
        _statusText.TextWrapping = TextWrapping.Wrap;
        _statusText.Margin = new Thickness(0, 8, 0, 0);
        _statusText.Visibility = Visibility.Collapsed;
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        body.Children.Add(_statusText);

        // Footer: Reply all (primary) + Reply (secondary).
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };

        _replyAllBtn = new Button
        {
            Content = "Reply all",
            Style = (Style)app.FindResource("AccentBtn"),
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 6, 0),
            IsEnabled = false,
        };
        AutomationProperties.SetName(_replyAllBtn, "Reply all");
        _replyAllBtn.Click += (_, _) => _ = SendAsync(replyAll: true);
        footer.Children.Add(_replyAllBtn);

        _replyBtn = new Button
        {
            Content = "Reply",
            Style = (Style)app.FindResource("Btn"),
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12.5,
            IsEnabled = false,
        };
        AutomationProperties.SetName(_replyBtn, "Reply");
        _replyBtn.Click += (_, _) => _ = SendAsync(replyAll: false);
        footer.Children.Add(_replyBtn);
        body.Children.Add(footer);

        var shadow = new Border
        {
            CornerRadius = new CornerRadius(12),
            Effect = (System.Windows.Media.Effects.Effect)app.FindResource("MenuShadow"),
        };
        shadow.SetResourceReference(Border.BackgroundProperty, "Content");

        var card = _card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            SnapsToDevicePixels = true,
            Child = body,
        };
        card.SetResourceReference(Border.BackgroundProperty, "Content");
        card.SetResourceReference(Border.BorderBrushProperty, "Stroke");

        _root.Children.Add(shadow);
        _root.Children.Add(card);
        _root.RenderTransform = new TranslateTransform();
        Content = _root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Dismiss();
            }
        };
        Deactivated += (_, _) => { if (!_sending) Dismiss(); };
        Closed += (_, _) =>
        {
            _closing = true;
            CancelOps();
        };
    }

    public void UpdateTaskTitle(string? taskTitle)
    {
        var trimmed = string.IsNullOrWhiteSpace(taskTitle) ? null : taskTitle.Trim();
        _subtitleText.Text = trimmed ?? "";
        _subtitleText.ToolTip = trimmed;
        _subtitleText.Visibility = trimmed != null ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Open()
    {
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        _root.Opacity = 0;
        Show();
        Position();
        Appear();
        _ = RunScanAsync();
    }

    async Task RunScanAsync()
    {
        if (_closing || _sending) return;
        CancelOps();
        var cts = _opCts = new CancellationTokenSource();
        _scanning = true;
        _rows.Clear();
        _listPanel.Children.Clear();
        _stateText.Text = "Checking open files…";
        _stateText.Visibility = Visibility.Visible;
        ClearStatus();
        UpdateButtons();
        Position();

        IReadOnlyList<ReplyFileItem> items;
        try
        {
            items = await _scan(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Store.Log($"reply with files: scan failed: {ex.GetType().Name}: {ex.Message}");
            items = [];
        }

        if (_closing || cts.IsCancellationRequested) return;
        _scanning = false;
        RenderItems(items);
        UpdateButtons();
        Position();
    }

    void RenderItems(IReadOnlyList<ReplyFileItem> items)
    {
        _rows.Clear();
        _listPanel.Children.Clear();
        if (items.Count == 0)
        {
            _stateText.Text = "No open Excel, Word, or PowerPoint files in this view.";
            _stateText.Visibility = Visibility.Visible;
            return;
        }

        _stateText.Visibility = Visibility.Collapsed;
        var checkStyle = CreateCheckBoxStyle();
        foreach (var item in items)
        {
            var labelStack = new StackPanel();
            var nameText = new TextBlock
            {
                Text = item.DisplayName,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = item.LocalPath ?? item.SourcePathOrUrl ?? item.DisplayName,
                FontSize = 13,
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, item.CanAttach ? "Fg" : "Muted");
            labelStack.Children.Add(nameText);

            if (!string.IsNullOrWhiteSpace(item.StatusNote))
            {
                var statusNote = new TextBlock
                {
                    Text = item.StatusNote,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 1, 0, 0),
                };
                statusNote.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                labelStack.Children.Add(statusNote);
            }

            var cb = new CheckBox
            {
                Style = checkStyle,
                Content = labelStack,
                IsEnabled = item.CanAttach,
                IsChecked = item.DefaultChecked,
                Margin = new Thickness(0, 3, 0, 3),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(cb, item.StatusNote != null ? $"{item.DisplayName} ({item.StatusNote})" : item.DisplayName);
            cb.Checked += OnRowCheckChanged;
            cb.Unchecked += OnRowCheckChanged;
            _rows.Add((item, cb));
            _listPanel.Children.Add(cb);
        }
    }

    void OnRowCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingChecks) return;
        if (sender is CheckBox cb && cb.IsChecked == true && SelectedPaths().Count > TaskProtocol.MaxReplyFiles)
        {
            _updatingChecks = true;
            cb.IsChecked = false;
            _updatingChecks = false;
            ShowStatus($"Up to {TaskProtocol.MaxReplyFiles} files can be attached at once.", isError: false);
            Position();
            return;
        }
        ClearStatus();
        UpdateButtons();
    }

    List<string> SelectedPaths()
    {
        var paths = new List<string>();
        foreach (var (item, box) in _rows)
            if (box.IsChecked == true && item.CanAttach && !string.IsNullOrWhiteSpace(item.LocalPath))
                paths.Add(item.LocalPath);
        return paths;
    }

    async Task SendAsync(bool replyAll)
    {
        if (_closing || _scanning || _sending) return;
        var paths = SelectedPaths();
        if (paths.Count == 0) return;

        CancelOps();
        var cts = _opCts = new CancellationTokenSource();
        _sending = true;
        SetRowsEnabled(false);
        UpdateButtons();
        ShowStatus("Opening draft…", isError: false);
        Position();

        TaskCallResult res;
        try
        {
            res = await _send(replyAll, paths, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Store.Log($"reply with files: send failed: {ex.GetType().Name}: {ex.Message}");
            res = new TaskCallResult(TaskCallStatus.NoAnswer);
        }

        if (_closing || cts.IsCancellationRequested) return;
        _sending = false;

        if (res.Status == TaskCallStatus.Ok)
        {
            _onSuccess(replyAll, res.Attached ?? paths.Count);
            Dismiss();
            return;
        }

        SetRowsEnabled(true);
        UpdateButtons();
        ShowStatus(TaskReplyFilesRules.ErrorMessage(res) ?? "Couldn't open the reply draft.", isError: true);
        Position();
    }

    void SetRowsEnabled(bool enabled)
    {
        foreach (var (item, box) in _rows)
            box.IsEnabled = enabled && item.CanAttach;
    }

    void UpdateButtons()
    {
        var anyChecked = !_scanning && !_sending && SelectedPaths().Count > 0;
        _replyAllBtn.IsEnabled = anyChecked;
        _replyBtn.IsEnabled = anyChecked;
        _refreshBtn.IsEnabled = !_scanning && !_sending;
    }

    void ShowStatus(string message, bool isError)
    {
        _statusText.Text = message;
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "Danger" : "Muted");
        _statusText.Visibility = Visibility.Visible;
    }

    void ClearStatus()
    {
        _statusText.Text = "";
        _statusText.Visibility = Visibility.Collapsed;
    }

    void Position()
    {
        if (_hwnd == IntPtr.Zero || _closing || !_anchor.IsVisible) return;
        UpdateLayout();
        if (!Native.GetWindowRect(_hwnd, out var r)) return;

        Point topLeft, botRight;
        try
        {
            topLeft = _anchor.PointToScreen(new Point(0, 0));
            botRight = _anchor.PointToScreen(new Point(_anchor.ActualWidth, _anchor.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var anchorBox = new Box((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y),
            (int)Math.Round(botRight.X), (int)Math.Round(botRight.Y));
        var workRect = Native.WorkAreaAt(new Native.POINT
        {
            X = (anchorBox.Left + anchorBox.Right) / 2,
            Y = (anchorBox.Top + anchorBox.Bottom) / 2,
        });
        var work = new Box(workRect.Left, workRect.Top, workRect.Right, workRect.Bottom);

        var cardOffsetX = (int)Math.Round(_card.PointToScreen(new Point(0, 0)).X) - r.Left;
        var cardOffsetTop = (int)Math.Round(_card.PointToScreen(new Point(0, 0)).Y) - r.Top;
        const int gap = 4;

        // Right-align visible card with the anchor button, right below it (or above if it doesn't fit below).
        var x = anchorBox.Right - (r.Width - cardOffsetX);
        var y = anchorBox.Bottom + gap - cardOffsetTop;
        if (y + r.Height > work.Bottom && anchorBox.Top - gap - r.Height >= work.Top)
            y = anchorBox.Top - gap - r.Height + cardOffsetTop;

        (x, y) = OverlayPlace.Clamp(x, y, r.Width, r.Height, work);
        const uint SWP_NOSIZE = 0x1;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    void Appear()
    {
        _root.Opacity = 1;
        if (!Ui.GetAnimate(this)) return;
        var time = new Duration(TimeSpan.FromMilliseconds(140));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
        _root.RenderTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, time) { EasingFunction = ease });
    }

    void CancelOps()
    {
        var cts = _opCts;
        _opCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    public void Dismiss()
    {
        CancelOps();
        if (_closing) return;
        _closing = true;
        Dispatcher.BeginInvoke(Close, DispatcherPriority.Input);
    }

    static Style CreateCheckBoxStyle()
    {
        var app = Application.Current;
        var style = new Style(typeof(CheckBox));
        style.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("Fg")));
        style.Setters.Add(new Setter(FocusVisualStyleProperty, app.FindResource("FocusRingInset")));
        style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));

        var template = new ControlTemplate(typeof(CheckBox));
        var root = new FrameworkElementFactory(typeof(Border));
        root.Name = "RowBg";
        root.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        root.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        root.SetValue(Border.PaddingProperty, new Thickness(4, 4, 4, 4));
        root.SetValue(SnapsToDevicePixelsProperty, true);

        var grid = new FrameworkElementFactory(typeof(Grid));
        var colBox = new FrameworkElementFactory(typeof(ColumnDefinition));
        colBox.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var colContent = new FrameworkElementFactory(typeof(ColumnDefinition));
        colContent.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        grid.AppendChild(colBox);
        grid.AppendChild(colContent);

        var box = new FrameworkElementFactory(typeof(Border));
        box.Name = "Box";
        box.SetValue(Grid.ColumnProperty, 0);
        box.SetValue(WidthProperty, 16.0);
        box.SetValue(HeightProperty, 16.0);
        box.SetValue(MarginProperty, new Thickness(0, 2, 8, 0));
        box.SetValue(VerticalAlignmentProperty, VerticalAlignment.Top);
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        box.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        box.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        box.SetValue(Border.BorderBrushProperty, new DynamicResourceExtension("Muted"));

        var check = new FrameworkElementFactory(typeof(TextBlock));
        check.Name = "CheckMark";
        check.SetValue(TextBlock.TextProperty, "\uE73E");
        check.SetValue(TextBlock.FontFamilyProperty, app.FindResource("Glyphs"));
        check.SetValue(TextBlock.FontSizeProperty, 10.0);
        check.SetValue(TextBlock.ForegroundProperty, new DynamicResourceExtension("AccentFg"));
        check.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        check.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        check.SetValue(VisibilityProperty, Visibility.Collapsed);
        box.AppendChild(check);
        grid.AppendChild(box);

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(Grid.ColumnProperty, 1);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        grid.AppendChild(content);

        root.AppendChild(grid);
        template.VisualTree = root;

        var checkedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        checkedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Accent"), "Box"));
        checkedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("Accent"), "Box"));
        checkedTrigger.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible, "CheckMark"));
        template.Triggers.Add(checkedTrigger);

        var hoverTrigger = new MultiTrigger();
        hoverTrigger.Conditions.Add(new System.Windows.Condition(IsMouseOverProperty, true));
        hoverTrigger.Conditions.Add(new System.Windows.Condition(IsEnabledProperty, true));
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Subtle"), "RowBg"));
        template.Triggers.Add(hoverTrigger);

        var disabledTrigger = new Trigger { Property = IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(OpacityProperty, 0.55, "RowBg"));
        disabledTrigger.Setters.Add(new Setter(CursorProperty, Cursors.Arrow));
        template.Triggers.Add(disabledTrigger);

        style.Setters.Add(new Setter(TemplateProperty, template));
        return style;
    }
}
