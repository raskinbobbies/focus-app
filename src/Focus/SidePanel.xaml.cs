using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FocusApp;

/// The left tab area's panel in its overlay window: the tab bar, the expand / collapse button at its top,
/// a right-edge grip while open, and the reveal from the rail's width to the open width.
public partial class SidePanel : UserControl
{
    // A hard edge at `Offset` of the panel's width: left of it shows, right of it is see-through.
    readonly GradientStop _shown = new(Colors.Black, 1), _gone = new(Colors.Transparent, 1);
    static readonly Duration OpenTime = TimeSpan.FromMilliseconds(160), CloseTime = TimeSpan.FromMilliseconds(120);

    /// The grip is being dragged (the open width follows the cursor).
    public event Action? GripDragged;
    public event Action? GripReleased;
    /// The expand / collapse button was pressed (mouse, Enter or Space).
    public event Action? ToggleClicked;

    public SidePanel(UIElement content)
    {
        InitializeComponent();
        Slot.Content = content;
        Root.OpacityMask = new LinearGradientBrush(new GradientStopCollection { _shown, _gone }, new Point(0, 0), new Point(1, 0));
        // Follows Windows' "Animation effects" live, like the control styles (Theme/Controls.xaml).
        SetResourceReference(Ui.AnimateProperty, SystemParameters.ClientAreaAnimationKey);
        Grip.DragDelta += (_, e) => GripDragged?.Invoke();
        Grip.DragCompleted += (_, _) => GripReleased?.Invoke();
        MouseEnter += (_, _) => ShowToggle();
        MouseLeave += (_, _) => ShowToggle();
        // Only focus by the keys (Tab) shows it: a click focuses it too, and the pointer then leaving must hide it.
        Toggle.IsKeyboardFocusedChanged += (_, _) =>
        {
            _keysOnToggle = Toggle.IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
            ShowToggle();
        };
    }

    bool _expanded, _keysOnToggle;

    /// The button's side: false, the rail's expand chevron (always shown); true, the collapse chevron,
    /// shown only while the pointer is over the panel or the button has the keys. Hidden it keeps its
    /// place and stays in the tab order, so Tab still reaches it.
    public bool Expanded
    {
        get => _expanded;
        set
        {
            _expanded = value;
            Toggle.Content = value ? "\uE76B" : "\uE76C"; // ChevronLeft / ChevronRight
            Toggle.ToolTip = value ? "Collapse the tab area" : "Expand the tab area";
            ShowToggle();
        }
    }

    void ShowToggle() => Toggle.Opacity = !_expanded || IsMouseOver || _keysOnToggle ? 1 : 0;

    void Toggle_Click(object sender, RoutedEventArgs e) => ToggleClicked?.Invoke();

    public bool GripShown { set => Grip.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }

    /// Show the panel from its left edge to `to` (a fraction of its width), sliding there while Ui.Animate,
    /// else at once; then done. A slide under way carries on from where it got to (its done is then dropped).
    public void Reveal(double to, bool opening, Action? done = null)
    {
        var from = _shown.Offset; // the animated value
        if (!Ui.GetAnimate(this))
        {
            Set(to);
            done?.Invoke();
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var time = opening ? OpenTime : CloseTime;
        var a = new DoubleAnimation(from, to, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        var b = new DoubleAnimation(from, to, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        Set(to); // where it rests once the animations stop
        a.Completed += (_, _) => { if (_last == a) done?.Invoke(); };
        _last = a;
        _shown.BeginAnimation(GradientStop.OffsetProperty, a);
        _gone.BeginAnimation(GradientStop.OffsetProperty, b);
    }

    DoubleAnimation? _last;

    /// At once, no slide (an animation under way stops).
    public void Set(double at)
    {
        _last = null;
        _shown.BeginAnimation(GradientStop.OffsetProperty, null);
        _gone.BeginAnimation(GradientStop.OffsetProperty, null);
        _shown.Offset = _gone.Offset = at;
    }
}
