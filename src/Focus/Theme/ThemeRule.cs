namespace FocusApp;

/// Settings → Appearance (owner, 2026-11-28). Written to settings.json as its name ("Dark").
public enum Appearance { MatchWindows, Light, Dark }

/// The colours Focus draws with (Theme.cs swaps the token dictionary to match).
public enum ThemeMode { Light, Dark, HighContrast }

/// What built-in web pages are asked for (prefers-color-scheme): Auto follows Windows.
public enum WebScheme { Auto, Light, Dark }

/// Pure rules for Theme.cs, so the tests can run them without WPF.
public static class ThemeRule
{
    /// Windows high contrast always wins; then the setting; Match Windows (or a value this build doesn't know)
    /// follows the Windows app theme (AppsUseLightTheme).
    public static ThemeMode Mode(Appearance setting, bool windowsLight, bool highContrast) =>
        highContrast ? ThemeMode.HighContrast
        : setting switch
        {
            Appearance.Light => ThemeMode.Light,
            Appearance.Dark => ThemeMode.Dark,
            _ => windowsLight ? ThemeMode.Light : ThemeMode.Dark,
        };

    /// Web pages follow the setting. Match Windows and high contrast leave them on Auto: the browser engine then
    /// follows Windows itself, high contrast's forced colours included.
    public static WebScheme Web(Appearance setting, bool highContrast) =>
        highContrast ? WebScheme.Auto
        : setting switch
        {
            Appearance.Light => WebScheme.Light,
            Appearance.Dark => WebScheme.Dark,
            _ => WebScheme.Auto,
        };

    /// A name read from settings.json: one this build doesn't know (or a number) is Match Windows.
    public static Appearance Parse(string? name) =>
        name != null && !int.TryParse(name, out _) && Enum.TryParse<Appearance>(name, ignoreCase: true, out var a) && Enum.IsDefined(a)
            ? a : Appearance.MatchWindows;

    /// Canonical wire name for the Task ↔ Focus set-theme message (Step 2d).
    public static string ToWireTheme(Appearance setting) => setting switch
    {
        Appearance.Light => "light",
        Appearance.Dark => "dark",
        _ => "system",
    };

    /// Parses a canonical lowercase wire theme name ("system" | "light" | "dark").
    public static bool TryParseWireTheme(string? wire, out Appearance setting)
    {
        switch (wire)
        {
            case "system": setting = Appearance.MatchWindows; return true;
            case "light": setting = Appearance.Light; return true;
            case "dark": setting = Appearance.Dark; return true;
            default: setting = default; return false;
        }
    }
}
