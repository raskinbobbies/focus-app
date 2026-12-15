using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FocusApp;

/// Light, dark or high contrast, live: Settings → Appearance picks Light, Dark or Match Windows (the Windows app
/// theme), and Windows high contrast wins over it (ThemeRule). The colour tokens
/// (Theme/Light.xaml, Theme/Dark.xaml) are the first merged dictionary of App.xaml, swapped here,
/// so every use of a token must be a DynamicResource (or SetResourceReference in code).
/// Also gives every Focus window a dark DWM title bar in dark mode.
public static class Theme
{
    static ThemeMode? _mode;
    static Appearance _setting;
    static ResourceDictionary? _light, _dark;

    /// The token keys; high contrast maps each one to a SystemColors brush.
    static readonly string[] Keys = { "Surface", "Content", "Subtle", "SubtleDeep", "Stroke", "Fg", "Muted", "Accent", "Danger",
        "MenuHover", "MenuHoverFg", "MenuHoverMuted", "MenuHoverDanger", "FieldStroke",
        "CaptionClose", "CaptionCloseFg", "AccentFg" };

    /// Called once at startup, before any window is created.
    public static void Init(Application app)
    {
        Apply();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        // WPF raises this after it has re-read SystemParameters and SystemColors, so high contrast
        // (and switching between high-contrast themes) picks up fresh colours.
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
        // A settings.json read late may bring another Appearance (raised on the thread that saved).
        Settings.ReadLateMerged += () => app.Dispatcher.BeginInvoke(Apply);
        app.Exit += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
            SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
        };
    }

    /// Gives the window the theme's title bar from its first paint, and on every theme change.
    public static void Track(Window w) => w.SourceInitialized += (_, _) => SetTitleBar(w);

    // Raised on SystemEvents' own thread. Background priority lets WPF finish its own settings update first.
    static void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) =>
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, Apply);

    static void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) Apply();
    }

    /// Applies Settings → Appearance (UI thread): the settings page calls it after a change.
    public static void Apply()
    {
        var app = Application.Current;
        if (app == null) return;
        var setting = Settings.Current.Appearance;
        var mode = ThemeRule.Mode(setting, AppsUseLightTheme(), SystemParameters.HighContrast);
        // High contrast is rebuilt every time: switching between high-contrast themes keeps the mode. A new setting
        // always goes on (web pages follow it even when Focus's colours stay the same).
        if (mode == _mode && setting == _setting && mode != ThemeMode.HighContrast) return;
        _mode = mode;
        _setting = setting;
        Web = ThemeRule.Web(setting, mode == ThemeMode.HighContrast);

        var dict = mode switch
        {
            ThemeMode.Dark => _dark ??= Load("Dark"),
            ThemeMode.HighContrast => HighContrast(),
            _ => _light ??= Load("Light"),
        };
        var merged = app.Resources.MergedDictionaries;
        if (merged.Count > 0) merged[0] = dict; else merged.Add(dict);

        foreach (Window w in app.Windows) SetTitleBar(w);
        Changed?.Invoke();
    }

    /// The theme's colours were swapped or the setting changed (UI thread): for what copies them elsewhere (the admin
    /// helper's strip, web pages' colour scheme).
    public static event Action? Changed;

    /// What built-in web pages are asked for (WebKeeper sets each page's profile to it).
    public static WebScheme Web { get; private set; }

    static ResourceDictionary Load(string name) =>
        new() { Source = new Uri($"pack://application:,,,/Theme/{name}.xaml", UriKind.Absolute) };

    static ResourceDictionary HighContrast()
    {
        Brush[] brushes =
        {
            SystemColors.WindowBrush,       // Surface
            SystemColors.WindowBrush,       // Content
            SystemColors.ControlBrush,      // Subtle
            SystemColors.ControlBrush,      // SubtleDeep: a fill under text, so never WindowText
            SystemColors.WindowTextBrush,   // Stroke: lines only, never a fill under text
            SystemColors.WindowTextBrush,   // Fg
            SystemColors.GrayTextBrush,     // Muted
            SystemColors.HighlightBrush,    // Accent
            SystemColors.HotTrackBrush,     // Danger
            SystemColors.HighlightBrush,    // MenuHover: Subtle would be the menu's own colour
            SystemColors.HighlightTextBrush, // MenuHoverFg
            SystemColors.HighlightTextBrush, // MenuHoverMuted
            SystemColors.HighlightTextBrush, // MenuHoverDanger
            SystemColors.WindowTextBrush,   // FieldStroke
            SystemColors.HighlightBrush,    // CaptionClose
            SystemColors.HighlightTextBrush, // CaptionCloseFg
            SystemColors.HighlightTextBrush, // AccentFg: text or a knob on an Accent fill
        };
        var d = new ResourceDictionary();
        for (var i = 0; i < Keys.Length; i++) d[Keys[i]] = brushes[i];
        return d;
    }

    /// AppsUseLightTheme (HKCU Personalize): 0 = dark. Missing (older Windows) = light.
    static bool AppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch { return true; }
    }

    static void SetTitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = _mode == ThemeMode.Dark ? 1 : 0;
        // 20 since Windows 10 20H1; 19 before it.
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref dark, sizeof(int));
    }

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
