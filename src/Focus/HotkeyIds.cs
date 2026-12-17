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

/// Settings → Quick switcher shortcut (Focus + Task step 2d): Ctrl+Alt+Space (default), Ctrl+Alt+K, or Off.
/// Written to settings.json as its name ("CtrlAltK").
public enum SwitcherShortcut { CtrlAltSpace, CtrlAltK, Off }

/// Pure virtual-key, label, and settings parsing rules for SwitcherShortcut.
public static class SwitcherShortcutRule
{
    public const uint VK_SPACE = 0x20, VK_K = 0x4B;

    public static (uint Vk, string? Label) Key(SwitcherShortcut shortcut) => shortcut switch
    {
        SwitcherShortcut.CtrlAltSpace => (VK_SPACE, "Ctrl+Alt+Space"),
        SwitcherShortcut.CtrlAltK => (VK_K, "Ctrl+Alt+K"),
        _ => (0, null),
    };

    /// A name read from settings.json: one this build doesn't know (or a number) falls back to CtrlAltK
    /// (deconflicted from Task's Ctrl+Alt+Space Quick capture).
    public static SwitcherShortcut Parse(string? name) =>
        name != null && !int.TryParse(name, out _) && Enum.TryParse<SwitcherShortcut>(name, ignoreCase: true, out var s) && Enum.IsDefined(s)
            ? s : SwitcherShortcut.CtrlAltK;
}
