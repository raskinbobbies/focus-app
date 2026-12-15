namespace FocusApp;

/// Small rules for the view menu and the tray (controls batch C). Pure, so the tests can check them.
public static class ViewMenuRules
{
    public const string ShowAllKey = "Ctrl+Alt+0";

    /// The key hint on "Show all windows": only when Ctrl+Alt+0 is registered. A layout where AltGr+0 types a
    /// character skips it (Hotkeys.CheckDigits), and a menu naming it would send people to a key that does nothing.
    public static string ShowAllHint(bool registered) => registered ? ShowAllKey : "";
}
