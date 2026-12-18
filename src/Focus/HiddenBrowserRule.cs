using System.IO;

namespace FocusApp;

/// When a hidden browser window opens a new tab (either trying to show itself, or silently changing its title
/// while SW_HIDE), Focus keeps the current view in place and offers a prominent notification (toast and/or tray
/// balloon) with a Switch/Show action instead of hijacking the user's view.
public static class HiddenBrowserRule
{
    /// Grace window after Focus itself hides a window, suppressing spurious post-hide repaints on EVENT_OBJECT_SHOW.
    public const long SettleMs = 600;

    /// Per-window cooldown between show/foreground notifications, coalescing rapid duplicate events while
    /// allowing a subsequent link click to refresh the toast.
    public const long CooldownMs = 1000;

    /// Real user input must have happened within this window for a silent title change to notify,
    /// so background title changes (e.g. unread badges) never spam toasts.
    public const long TitleInputWindowMs = 2500;

    /// Deduplication window for repeated title-change events reporting the exact same title.
    public const long TitleDuplicateCooldownMs = 3000;

    /// Duration for the prominent hidden-browser toast and tray balloon fallback.
    public static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(10);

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
    /// and cooldown, while either a Focus view window or the tray icon can notify and no quiet/full-screen app is in front.
    public static bool ShouldNotify(
        bool isBrowser,
        bool quietInFront,
        bool hostOrTrayAvailable,
        long nowMs,
        long lastHiddenAtMs,
        long lastNotifiedAtMs)
    {
        if (!isBrowser || quietInFront || !hostOrTrayAvailable) return false;
        if (lastHiddenAtMs != Never && nowMs - lastHiddenAtMs < SettleMs) return false;
        if (lastNotifiedAtMs != Never && nowMs - lastNotifiedAtMs < CooldownMs) return false;
        return true;
    }

    /// True only when a hidden browser window's title changed to a distinct non-empty title while real user input
    /// occurred recently (no SettleMs since SW_HIDE never changes a window title), deduplicating rapid duplicate
    /// events for the same title while allowing a new title or a refreshed open to update the toast.
    public static bool ShouldNotifyTitleChange(
        bool isBrowser,
        bool quietInFront,
        bool hostOrTrayAvailable,
        string? previousTitle,
        string? currentTitle,
        long lastInputAgeMs,
        long nowMs,
        long lastNotifiedAtMs,
        string? lastNotifiedTitle = null)
    {
        if (!isBrowser || quietInFront || !hostOrTrayAvailable) return false;
        var next = currentTitle?.Trim();
        if (string.IsNullOrEmpty(next)) return false;
        var prev = previousTitle?.Trim();
        if (string.Equals(prev, next, StringComparison.Ordinal)) return false;
        if (lastInputAgeMs < 0 || lastInputAgeMs > TitleInputWindowMs) return false;
        if (lastNotifiedAtMs != Never
            && lastNotifiedTitle != null
            && string.Equals(lastNotifiedTitle.Trim(), next, StringComparison.Ordinal)
            && nowMs - lastNotifiedAtMs < TitleDuplicateCooldownMs)
            return false;
        return true;
    }

    public static string ToastMessage(string browserName, string? viewName, bool sameView) =>
        sameView ? $"{browserName} opened a tab."
        : string.IsNullOrWhiteSpace(viewName) ? $"{browserName} opened in another view."
        : $"{browserName} opened in “{viewName}”.";

    public static string ActionLabel(bool sameView) => sameView ? "Show" : "Switch";

    public static string TrayClickTo(bool sameView) => sameView ? "to show" : "to switch";

    static string? Normalize(string? processOrExe)
    {
        if (string.IsNullOrWhiteSpace(processOrExe)) return null;
        var s = Path.GetFileName(processOrExe.Trim());
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s.Length > 0 ? s : null;
    }
}
