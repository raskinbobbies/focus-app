using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FocusApp;

/// A one-line message bar: text, an optional action button (and a second one before it) and a dismiss ✕. It hides itself after
/// its duration (paused while the mouse is over it or the keyboard is on it, then carrying on with the
/// time it had left). It floats over the bottom of the content area in a window of its own (ViewWindow.ToastOverlay.cs):
/// attached app windows and web pages sit above anything drawn in the view window, and a layout row would resize them.
/// Changed is raised when it shows, hides or changes its message, so that window can follow.
/// It appears over 160 ms (opacity + 8 px slide up, ease-out) while Ui.Animate; hiding is instant.
public sealed class Toast : Border
{
    readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    // Compact (auto height, not the style's 32), so the toast keeps its one-line height.
    readonly Button _action = new() { Margin = new Thickness(12, 0, 0, 0), Height = double.NaN, Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
    // A second action, shown before the first ("Keep it here" before "Undo", Decision 20).
    readonly Button _second = new() { Margin = new Thickness(12, 0, 0, 0), Height = double.NaN, Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
    readonly Button _close = new() { Margin = new Thickness(8, 0, 0, 0), ToolTip = "Dismiss" };
    readonly DispatcherTimer _timer = new();
    Action? _onAction, _onSecond;
    readonly Countdown _clock = new(); // the shown message's time left, frozen while paused
    long _shownAt; // Environment.TickCount64 when the message was first shown (kept by MoveTo)

    /// It was shown, hidden or got a new message (its size may differ): the window it floats in places itself again.
    public event Action? Changed;

    /// The keyboard goes to its first button (F6 from the view): false while nothing is shown.
    public bool FocusFirst() => Visibility == Visibility.Visible && MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    public Toast()
    {
        Visibility = Visibility.Collapsed;
        Padding = new Thickness(12, 6, 8, 6);
        CornerRadius = new CornerRadius(12); // Decision 13, like the menus
        BorderThickness = new Thickness(1);
        // Room under the card for the slide-up, inside the toast's own window (ToastPlace.BelowDips).
        Margin = new Thickness(0, 0, 0, ToastPlace.BelowDips);
        SetResourceReference(BackgroundProperty, "Surface");
        SetResourceReference(BorderBrushProperty, "Stroke");
        // Follows Windows' "Animation effects" live, like the control styles (Theme/Controls.xaml).
        SetResourceReference(Ui.AnimateProperty, SystemParameters.ClientAreaAnimationKey);
        RenderTransform = new TranslateTransform();
        _close.SetResourceReference(StyleProperty, "CloseBtn"); // named "Dismiss" there
        // Screen readers announce each message as it shows (Show raises LiveRegionChanged).
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        _action.SetResourceReference(StyleProperty, "AccentTextBtn"); // Theme/Controls.xaml
        _second.SetResourceReference(StyleProperty, "AccentTextBtn");
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_close, Dock.Right);
        DockPanel.SetDock(_action, Dock.Right);
        DockPanel.SetDock(_second, Dock.Right);
        row.Children.Add(_close);
        row.Children.Add(_action);
        row.Children.Add(_second);
        row.Children.Add(_text);
        Child = row;

        _timer.Tick += (_, _) => Hide();
        _close.Click += (_, _) => Hide();
        _action.Click += (_, _) =>
        {
            var act = _onAction;
            Hide(); // first: the action may show another toast
            act?.Invoke();
        };
        _second.Click += (_, _) =>
        {
            var act = _onSecond;
            Hide();
            act?.Invoke();
        };
        // Esc dismisses it while the keyboard is on Undo or ✕.
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Hide(); e.Handled = true; } };
        MouseEnter += (_, _) => UpdatePause();
        MouseLeave += (_, _) => UpdatePause();
        IsKeyboardFocusWithinChanged += (_, _) => UpdatePause();
    }

    /// Show a message, replacing any shown one (whose action then never runs). Default duration 10 s.
    /// second: another action, shown before the first.
    public void Show(string text, string? action = null, Action? onAction = null, TimeSpan? duration = null,
        (string Label, Action Run)? second = null)
    {
        _shownAt = Environment.TickCount64;
        Show(text, action, onAction, duration, second, announce: true);
    }

    void Show(string text, string? action, Action? onAction, TimeSpan? duration, (string Label, Action Run)? second, bool announce)
    {
        _text.Text = text;
        _text.ToolTip = text;
        _onAction = onAction;
        _action.Content = action;
        _action.Visibility = action != null ? Visibility.Visible : Visibility.Collapsed;
        _onSecond = second?.Run;
        _second.Content = second?.Label;
        _second.Visibility = second != null ? Visibility.Visible : Visibility.Collapsed;
        _timer.Stop();
        _timer.Interval = duration ?? TimeSpan.FromSeconds(10);
        _clock.Start(Environment.TickCount64, (long)_timer.Interval.TotalMilliseconds);
        if (Visibility != Visibility.Visible) Appear();
        Visibility = Visibility.Visible;
        _timer.Start();
        Changed?.Invoke();
        UpdatePause(); // shown under the mouse or with the keyboard on it: wait until it leaves
        // After the toast's window has been shown and laid out (Changed made it): on a session's first toast its
        // automation tree doesn't exist before that, and the announcement would be lost.
        if (announce)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (Visibility == Visibility.Visible)
                    (UIElementAutomationPeer.FromElement(_text) ?? UIElementAutomationPeer.CreatePeerForElement(_text))
                        ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }));
    }

    /// Move a shown message (and its action) to another window's toast, e.g. when this window is about
    /// to be destroyed or hidden, so a pending Undo isn't lost. At least a few seconds are left to act.
    /// A newer message shown there stays: this one goes, as if that one had replaced it.
    public void MoveTo(Toast other)
    {
        if (Visibility != Visibility.Visible || other == this) return;
        var (text, action, act, shownAt, left) = (_text.Text, _action.Content as string, _onAction, _shownAt, Left);
        (string, Action)? second = _onSecond is { } s && _second.Content is string label ? (label, s) : null;
        Hide();
        if (other.Visibility == Visibility.Visible && other._shownAt > shownAt) return;
        other.Show(text, action, act, left, second, announce: false); // already announced once
        other._shownAt = shownAt;
    }

    /// Take a shown message with an action off this toast, to offer it elsewhere (a tray balloon when no
    /// window is open to show it): null when there is none. At least a few seconds are left to act.
    public (string Text, string Action, Action OnAction, TimeSpan Left)? Take()
    {
        if (Visibility != Visibility.Visible || _onAction is not { } act || _action.Content is not string label) return null;
        var taken = (_text.Text, label, act, Left);
        Hide();
        return taken;
    }

    TimeSpan Left => TimeSpan.FromMilliseconds(Math.Max(3000, _clock.Left(Environment.TickCount64)));

    /// Holds the countdown while the mouse is over the toast or the keyboard is on it; when both have
    /// left, carries on with the time that was left (at least a second), not the full duration again.
    void UpdatePause()
    {
        if (Visibility != Visibility.Visible) return;
        var now = Environment.TickCount64;
        if (IsMouseOver || IsKeyboardFocusWithin)
        {
            _timer.Stop();
            _clock.Pause(now);
        }
        else if (_clock.Paused)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, _clock.Resume(now)));
            _timer.Start();
        }
    }

    void Appear()
    {
        AnimationTimeline? fade = null, slide = null;
        if (Ui.GetAnimate(this))
        {
            var time = new Duration(TimeSpan.FromMilliseconds(160));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            fade = new DoubleAnimation(0, 1, time) { EasingFunction = ease };
            slide = new DoubleAnimation(8, 0, time) { EasingFunction = ease };
        }
        BeginAnimation(OpacityProperty, fade);
        RenderTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// Hides it if it is still showing onAction's message (not one shown since).
    public void HideIf(Action onAction)
    {
        if (Visibility == Visibility.Visible && _onAction == onAction) Hide();
    }

    public void Hide()
    {
        _timer.Stop();
        _onAction = _onSecond = null;
        var was = Visibility == Visibility.Visible;
        Visibility = Visibility.Collapsed;
        if (was) Changed?.Invoke();
    }
}
