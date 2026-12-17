using System.IO;

namespace FocusApp;

/// When a hidden browser window tries to show itself (for example, clicking a link in another app while
/// the browser lives in another view or behind another tab), Focus re-hides it so it doesn't hijack the
/// current view. This rule decides whether to offer a quiet toast with a Switch/Show button instead.
public static class HiddenBrowserRule
{
    /// Grace window after Focus itself hides a window, suppressing spurious post-hide repaints.
    public const long SettleMs = 1500;

    /// Per-window cooldown between toasts, coalescing rapid duplicate show events.
    public const long CooldownMs = 3000;

    /// Sentinel timestamp for "never hidden" or "never notified".
    public const long Never = long.MinValue / 2;

    static readonly Dictionary<string, string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["brave"] = "Brave",
        ["chrome"] = "Chrome",
        ["msedge"] = "Edge",
        ["firefox"] = "Firefox",
        ["vivaldi"] = "Vivaldi",
        ["opera"] = "Opera",
        ["arc"] = "Arc",
        ["waterfox"] = "Waterfox",
        ["librewolf"] = "LibreWolf",
        ["zen"] = "Zen",
        ["floorp"] = "Floorp",
        ["thorium"] = "Thorium",
        ["chromium"] = "Chromium",
    };

    /// Recognises common desktop browser processes (accepts "brave", "brave.exe", or a full path).
    public static bool IsBrowserProcess(string? processOrExe) =>
        Normalize(processOrExe) is { } key && Browsers.ContainsKey(key);

    /// Clean display name for a browser process ("msedge.exe" → "Edge"); falls back to capitalised process name.
    public static string FriendlyName(string? processOrExe)
    {
        if (Normalize(processOrExe) is not { } key) return "Browser";
        if (Browsers.TryGetValue(key, out var name)) return name;
        return char.ToUpperInvariant(key[0]) + key[1..];
    }

    /// True only when a hidden browser window tried to surface outside the post-hide settle window
    /// and cooldown, while a Focus view window is visible and no quiet/full-screen app is in front.
    public static bool ShouldNotify(
        bool isBrowser,
        bool quietInFront,
        bool hostVisible,
        long nowMs,
        long lastHiddenAtMs,
        long lastNotifiedAtMs)
    {
        if (!isBrowser || quietInFront || !hostVisible) return false;
        if (lastHiddenAtMs != Never && nowMs - lastHiddenAtMs < SettleMs) return false;
        if (lastNotifiedAtMs != Never && nowMs - lastNotifiedAtMs < CooldownMs) return false;
        return true;
    }

    public static string ToastMessage(string browserName, string? viewName, bool sameView) =>
        sameView ? $"{browserName} opened a tab."
        : string.IsNullOrWhiteSpace(viewName) ? $"{browserName} opened in another view."
        : $"{browserName} opened in “{viewName}”.";

    public static string ActionLabel(bool sameView) => sameView ? "Show" : "Switch";

    static string? Normalize(string? processOrExe)
    {
        if (string.IsNullOrWhiteSpace(processOrExe)) return null;
        var s = Path.GetFileName(processOrExe.Trim());
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s.Length > 0 ? s : null;
    }
}
