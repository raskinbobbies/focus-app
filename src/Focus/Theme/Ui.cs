using System.Windows;

namespace FocusApp;

/// Attached properties the shared control styles (Theme/Controls.xaml) read, so one button
/// template serves the plain, icon and round Add buttons.
public static class Ui
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(CornerRadius), typeof(Ui), new FrameworkPropertyMetadata(new CornerRadius(8)));

    public static CornerRadius GetRadius(DependencyObject o) => (CornerRadius)o.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject o, CornerRadius v) => o.SetValue(RadiusProperty, v);

    /// Whether hover fades play. The styles set it from the ClientAreaAnimation system resource, which
    /// follows Windows' "Animation effects" setting live; templates read it as a trigger condition.
    public static readonly DependencyProperty AnimateProperty = DependencyProperty.RegisterAttached(
        "Animate", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false));

    public static bool GetAnimate(DependencyObject o) => (bool)o.GetValue(AnimateProperty);
    public static void SetAnimate(DependencyObject o, bool v) => o.SetValue(AnimateProperty, v);
}
