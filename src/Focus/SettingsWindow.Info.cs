using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FocusApp;

/// The ⓘ beside a setting's title (settings revamp PR 5, owner 2026-12-04). Its long text is its HelpText, shown as a
/// tooltip when the pointer rests on it. WPF doesn't show a tooltip for keyboard focus, so Tab to the ⓘ opens it here and
/// leaving it closes it.
public partial class SettingsWindow
{
    void InfoTip_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Button { ToolTip: ToolTip tip } button) return;
        // Only Tab and arrows: a click focuses it too, and the pointer's own tooltip is already showing then.
        if (InputManager.Current.MostRecentInputDevice is not KeyboardDevice) return;
        tip.PlacementTarget = button;
        tip.IsOpen = true;
    }

    void InfoTip_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Button { ToolTip: ToolTip tip }) tip.IsOpen = false;
    }
}
