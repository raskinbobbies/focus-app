namespace FocusApp;

/// The ids of Focus's global hotkeys (Hotkeys re-exports them). Here, apart from the WPF window that registers them, so the
/// rule that lists the registered keys (ShortcutList) is tested without it.
public static class HotkeyIds
{
    public const int Switcher = 100;
    /// Ctrl+Alt+digit: the id is DigitBase + the digit (0 = Show all windows).
    public const int DigitBase = 200;
    /// Alt+` and Alt+Shift+`.
    public const int CycleNext = 300, CyclePrev = 301;
    /// Alt+Q: the overview.
    public const int Overview = 400;
    /// Ctrl+Alt+G: save a glitch report now.
    public const int Glitch = 500;
}
