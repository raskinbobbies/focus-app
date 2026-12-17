using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FocusApp.Tasks;

/// Lightweight no-activate popover opened from ViewOverlay's compact timer chip (Step 2a-2).
/// Mirrors ViewOverlayList (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE + MA_NOACTIVATE) so clicking
/// Done / Snooze / Keep going never steals focus from the foreground app.
sealed class TaskPillPopover : Window
{
    readonly ViewManager _views;
    readonly Grid _root = new() { Margin = new Thickness(8, 8, 8, 12) };
    readonly Border _card;
    readonly TextBlock _title = new();
    readonly TextBlock _nextStep = new();
    readonly Button _keepGoing;
    readonly Button _openView;
    readonly Box _pill, _work;
    readonly int _pillInset, _gap;
    readonly Func<Native.POINT, bool> _onPill;
    AltReleaseWatch? _watch;
    IntPtr _hwnd;
    bool _closing;
    internal IntPtr Hwnd => _hwnd;

    public TaskPillPopover(ViewManager views, ActiveTaskSnapshot active, Box pill, Box work, int pillInset, int gap, Func<Native.POINT, bool> onPill)
    {
        _views = views;
        _pill = pill;
        _work = work;
        _pillInset = pillInset;
        _gap = gap;
        _onPill = onPill;

        Title = "Active task";
        AutomationProperties.SetName(this, "Active task");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 280;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "Fg");
        SetResourceReference(Ui.AnimateProperty, SystemParameters.ClientAreaAnimationKey);

        var app = Application.Current;
        var body = new StackPanel();

        // Header: accent dot + full task title (wrapped/trimmed).
        var header = new DockPanel { LastChildFill = true };
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 5, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        dot.SetResourceReference(Shape.FillProperty, "Accent");
        DockPanel.SetDock(dot, Dock.Left);
        header.Children.Add(dot);

        _title.FontSize = 14;
        _title.FontWeight = FontWeights.SemiBold;
        _title.TextWrapping = TextWrapping.Wrap;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.MaxHeight = 60;
        _title.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        header.Children.Add(_title);
        body.Children.Add(header);

        // Optional muted NextStep text.
        _nextStep.Margin = new Thickness(16, 4, 0, 0);
        _nextStep.FontSize = 12;
        _nextStep.TextWrapping = TextWrapping.Wrap;
        _nextStep.TextTrimming = TextTrimming.CharacterEllipsis;
        _nextStep.MaxHeight = 40;
        _nextStep.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        body.Children.Add(_nextStep);

        // Primary actions: Keep going (Ended only), Done, Note, Open view (linked view only).
        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        _keepGoing = MakeButton("Keep going", "AccentTextBtn", () => _ = _views.KeepGoingActiveTaskAsync());
        _keepGoing.ToolTip = "Keep working on this task in Task";
        actions.Children.Add(_keepGoing);
        var doneBtn = MakeButton("Done", "Btn", () => _ = _views.CompleteActiveTaskAsync());
        doneBtn.ToolTip = "Mark the active task done";
        actions.Children.Add(doneBtn);
        var noteBtn = MakeButton("Note", "Btn", _views.PromptActiveTaskNote);
        noteBtn.ToolTip = "Add or edit a next-step note";
        actions.Children.Add(noteBtn);
        _openView = MakeButton("Open view", "Btn", OpenLinkedView);
        _openView.ToolTip = "Switch to this task's linked view";
        actions.Children.Add(_openView);
        body.Children.Add(actions);

        // Snooze preset row.
        var snoozeHeader = new TextBlock { Text = "Snooze", FontSize = 11.5, Margin = new Thickness(0, 8, 0, 4) };
        snoozeHeader.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        body.Children.Add(snoozeHeader);

        var snoozeRow = new WrapPanel();
        foreach (var (preset, label) in ActiveTaskDisplay.SnoozePresets)
        {
            var wire = preset;
            var btn = MakeButton(ShortLabel(preset), "Btn", () => _ = _views.SnoozeActiveTaskAsync(wire));
            btn.ToolTip = $"Snooze: {label}";
            snoozeRow.Children.Add(btn);
        }
        body.Children.Add(snoozeRow);

        var shadow = new Border
        {
            CornerRadius = new CornerRadius(14),
            Effect = (System.Windows.Media.Effects.Effect)app.FindResource("MenuShadow"),
        };
        shadow.SetResourceReference(Border.BackgroundProperty, "Content");

        var card = _card = new Border
        {
            CornerRadius = new CornerRadius(14),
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

        Update(active);
        Deactivated += (_, _) => Dismiss();
        Closed += (_, _) => { _closing = true; StopWatching(); };
    }

    static string ShortLabel(string preset) => preset switch
    {
        "15m" => "15m",
        "1h" => "1h",
        "later-today" => "Later today",
        "tomorrow" => "Tomorrow",
        _ => preset,
    };

    Button MakeButton(string text, string styleKey, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)Application.Current.FindResource(styleKey),
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            FontSize = 12,
            Margin = new Thickness(0, 0, 6, 4),
            Focusable = false,
        };
        AutomationProperties.SetName(btn, text);
        btn.Click += (_, _) =>
        {
            if (_closing) return;
            StopWatching();
            try { onClick(); }
            catch (Exception ex) { Store.Log($"task pill popover: {text} failed: {ex}"); }
            Dismiss();
        };
        return btn;
    }

    void OpenLinkedView()
    {
        if (ActiveTaskDisplay.FindLinkedView(_views.ActiveTask, _views.Views) is { } linked)
            _views.Open(linked, "task");
    }

    public void Update(ActiveTaskSnapshot active)
    {
        _title.Text = active.Title;
        _title.ToolTip = active.Title;
        var hasNext = !string.IsNullOrWhiteSpace(active.NextStep);
        _nextStep.Visibility = hasNext ? Visibility.Visible : Visibility.Collapsed;
        _nextStep.Text = hasNext ? active.NextStep : "";
        _nextStep.ToolTip = hasNext ? active.NextStep : null;
        _keepGoing.Visibility = active.Mode == ActiveTaskMode.Ended ? Visibility.Visible : Visibility.Collapsed;
        _openView.Visibility = ActiveTaskDisplay.FindLinkedView(active, _views.Views) != null
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_hwnd != IntPtr.Zero && !_closing) Position();
    }

    public void Open()
    {
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        ViewOverlay.NoActivate(this, _hwnd);
        const uint SWP_NOSIZE = 0x1;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _pill.Left, _pill.Top, 0, 0, SWP_NOSIZE | Native.SWP_NOACTIVATE);
        _root.Opacity = 0;
        Show();
        Position();
        Appear(OverlayPlace.OpensUp(_pill, _work));
        _watch = new AltReleaseWatch(_ => { }, Dismiss, ButtonDown);
    }

    void Position()
    {
        UpdateLayout();
        Native.GetWindowRect(_hwnd, out var r);
        var inset = (int)Math.Round(_card.PointToScreen(new Point(0, 0)).X) - r.Left;
        var up = OverlayPlace.OpensUp(_pill, _work);
        var y = up ? _pill.Top - _gap - r.Height : _pill.Bottom + _gap;
        var x = _pill.Right - _pillInset - (r.Width - inset);
        var slack = inset - _pillInset;
        (x, y) = OverlayPlace.Clamp(x, y, r.Width, r.Height, _work with { Left = _work.Left - slack, Right = _work.Right + slack });
        const uint SWP_NOSIZE = 0x1;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    void Appear(bool up)
    {
        _root.Opacity = 1;
        if (!Ui.GetAnimate(this)) return;
        var time = new Duration(TimeSpan.FromMilliseconds(160));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
        _root.RenderTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(up ? 8 : -8, 0, time) { EasingFunction = ease });
    }

    void ButtonDown(Native.POINT p)
    {
        if (_closing || _onPill(p) || Native.GetWindowRect(_hwnd, out var r) && r.Contains(p)) return;
        Dismiss();
    }

    void StopWatching()
    {
        _watch?.Dispose();
        _watch = null;
    }

    public void Dismiss()
    {
        StopWatching();
        if (_closing) return;
        _closing = true;
        Dispatcher.BeginInvoke(Close, DispatcherPriority.Input);
    }
}
