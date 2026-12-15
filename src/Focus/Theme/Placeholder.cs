using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FocusApp;

/// <summary>
/// The faint text an empty box shows (<c>local:Placeholder.Text="Search settings"</c>). The shared TextBox templates
/// (<c>BareField</c> and <c>Field</c> in <c>Theme/Controls.xaml</c>) draw it in the box's own text area, with the box's
/// font, padding and alignment, so it starts at the exact same pixel as the caret and typed text. Don't overlay a
/// TextBlock by hand. Screen readers get it as the box's help text, unless the box already has one.
/// </summary>
public static class Placeholder
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Placeholder), new PropertyMetadata("", OnTextChanged));

    public static string GetText(DependencyObject box) => (string)box.GetValue(TextProperty);

    public static void SetText(DependencyObject box, string value) => box.SetValue(TextProperty, value);

    static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box) return;
        var help = AutomationProperties.GetHelpText(box);
        if (string.IsNullOrEmpty(help) || help == e.OldValue as string)
            AutomationProperties.SetHelpText(box, (string?)e.NewValue ?? "");
    }
}
