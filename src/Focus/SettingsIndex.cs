namespace FocusApp;

/// One setting the Settings search finds (settings revamp PR 3, owner 2026-12-03). Id is the x:Name of the setting's
/// main control in SettingsWindow.xaml, and the same text marks its row there (local:SettingRow.Id). Page is its place in
/// the left list (SettingsIndex.Pages). InMore: it sits in its page's closed More section. Details: the long text of its
/// ⓘ tooltip ("" when it has none); a word found only there still finds the setting.
sealed record SettingEntry(string Id, int Page, string Title, string Description, string Keywords, string Details, bool InMore);

/// A setting a search found.
sealed record SettingHit(SettingEntry Entry);

/// What the Settings search knows, and how it matches. Pure, so it's tested without WPF. SettingsIndexTests keeps it in
/// step with the XAML: every setting there has exactly one entry here, on the page and in the More it says.
static class SettingsIndex
{
    /// The left list's pages, in order.
    public static readonly string[] Pages =
        ["General", "Views & tabs", "Rules", "Apps & windows", "Email & Outlook", "Shortcuts", "Updates & diagnostics", "Hands off"];

    /// Where the "Settings" link on an Outlook-categories-off note goes.
    public const int EmailPage = 4;

    /// Where the "Update" toast action goes.
    public const int UpdatesPage = 6;

    /// In page order, and on a page in the order the rows are shown. A new setting is one more line here, and one more
    /// row in the XAML. Keywords are extra words people may type (the title and line are searched too).
    public static readonly IReadOnlyList<SettingEntry> All =
    [
        new("Looks", 0, "Appearance", "Light, dark, or the same as Windows.", "theme dark light mode color match windows night", "Focus's own windows, the view buttons and built-in web tabs. Apps you add keep their own look. Windows high contrast always wins.", false),
        new("Startup", 0, "Start with Windows", "Focus starts in the tray when you sign in.", "startup autostart boot login sign in tray", "", false),
        new("Overlay", 0, "Show floating view switcher", "A small pill over every app shows the current view.", "pill floating switcher views overlay", "A small pill over every app with the current view. Click it to switch views, drag it to move it.", false),
        new("OverlayFullScreen", 0, "Hide floating view switcher in full-screen apps", "Hides the pill while an app is full screen.", "pill fullscreen games video overlay", "Off: the pill stays over full-screen videos, games and browsers. On: it hides while an app is full screen on its monitor.", false),
        new("TaskOpenViews", 0, "Connect with Task", "Links views with your Task app: open views on Start, show the active task bar, sync theme, create tasks, and suggest view names.", "task bridge pipe start workspace timer snooze note theme suggest name ai", "Off by default. Connects locally for your Windows account only — nothing leaves your PC. While on, Task can open or update views, Focus can finish or snooze tasks, add next-step notes, create tasks from tabs or emails, sync your theme, and suggest view names using Task's local AI.", false),
        new("SavePower", 0, "Save power for apps in background views", "Apps only in hidden views run in efficiency mode.", "battery eco ecoqos energy background", "An app whose only windows are in views you can't see runs in Windows efficiency mode (EcoQoS) until one of them shows. Apps playing sound, remote desktops, virtual machines and apps in Don't add automatically are left alone.", true),
        new("Areas", 1, "New tabs go to", "The side of the view where a new tab appears.", "tab area top left bottom side", "The tab area a new tab joins. Right-click any tab and pick Tab bar to move it to another area.", false),
        new("Webs", 1, "Web tabs open in", "Where New web tab (Ctrl+T) opens.", "browser default built-in ctrl+t brave chrome edge webview", "Where New web tab (Ctrl+T) opens. A default-browser window is an app tab with your logins, extensions and history.", false),
        new("SplitPanes", 1, "Split panes", "Show a view as several panes. Split from a tab's right-click menu (Split → Split right) or from the view name's right-click menu. Turning this off hides those entries.", "split panes divide side by side", "On: a view saved with split panes shows one window in each pane. Off: it shows as one pane, and its split is kept for when you turn this on.", false),
        new("NewWindowsJoin", 1, "New windows join their view", "A window opened from an app in a view joins that view.", "join new window popup pop-up dialog document tab desktop", "On: a window an app in a view opens (a pop-up, a dialog, another document) joins that view as a tab. Off: it opens on the desktop, unless a rule on the Rules page matches it. A rule on the Rules page that matches a new window sorts it first and wins over this.", false),
        new("ViewStrip", 1, "Show view strip", "A slim row of all views above the tab bar when you have two or more views.", "strip views switcher bar peek hover pills", "Shows a slim bar of view pills above the tab strip whenever you have two or more views. Hover a view to peek at its tabs, middle-click to close a view, or drag tabs onto a pill to move them.", false),
        new("RuleRows", 2, "Rules", "Windows and mail that go to a view by themselves.", "sort auto always put new windows mail automatic", "New windows and new mail that go to a view by themselves. Make one from a tab's or an email's right-click menu: Always put … here.", false),
        new("Ignored", 3, "Don't add automatically", "Focus never adds these apps to a view on its own. For games, use Hands off.", "ignore ignored exclude skip app list", "These apps never show the drop strip, never join a view on their own, and can't be picked in Add open window.", false),
        new("Positions", 3, "Drop strip position", "The screen edge where the strip shows while you drag a window.", "drag edge side right left top bottom", "Where the strip appears while you drag a window. It moves on the next drag.", false),
        new("HelperState", 3, "Admin apps", "Lets Focus hold windows of apps that run as administrator.", "admin elevated administrator helper uac install update remove hidden windows", "", false),
        new("OutlookCategories", 4, "Let Focus change Outlook categories", "Off each time Focus starts.", "outlook categories email mail privacy", "On: Focus adds a \"Focus: view name\" category to emails you put in a view, renames it when you rename the view, and uses it for replies and mail rules. Outlook may sync categories to your mail account, where others with access can see them. Off: Focus never adds, removes or renames a category. Emails still open as compact email tabs on the right of the top bar with floating popups, and replies and mail rules don't go to views. Categories already on emails stay as they are. This is off each time Focus starts.", false),
        new("SwitcherKey", 5, "Quick switcher shortcut", "Search every view and tab from anywhere.", "quick switcher search hotkey ctrl alt space k", "", false),
        new("OverviewKey", 5, "Overview shortcut (Alt+Q)", "Alt+Q shows all your views at once.", "keyboard shortcut hotkey alt alt+q key fractal zoom", "Alt+Q shows all views at once. While on, Focus takes Alt+Q from every app (Office uses it for its Search box), except a Hands off app in front, and, once you have opened the overview, keeps a picture of each shown app about once a minute. The buttons open the overview either way.", false),
        new("Keys", 5, "Keyboard & mouse", "Every key and mouse gesture Focus listens for.", "keys keyboard shortcut shortcuts hotkey hotkeys mouse wheel click middle drag gesture ctrl alt shift f2 f6 delete esc", "", false),
        new("CheckUpdates", 6, "Updates", "Checks GitHub Releases on startup and verifies downloads with SHA-256.", "update updates version release download check github ota", "", false),
        new("ReportGlitchButton", 6, "Report a glitch", "Save the last layout events to a file next to debug.log. No screenshots.", "glitch diagnostics log bug report layout", "", false),
        new("HandsOffRows", 7, "Hands off (never touch)", "Stricter than Don't add automatically, which only stops Focus adding an app by itself.", "hands off focus acts as if these apps don't exist game games anti-cheat anticheat maplestory valorant fortnite never touch", "", false),
    ];

    /// No words typed (empty or only spaces): nothing is being searched.
    public static bool IsBlank(string? query) => string.IsNullOrWhiteSpace(query);

    /// The settings whose title, line or keywords hold every typed word (at the start of a word, any case), or whose
    /// ⓘ text does for a word the others lack. Blank finds nothing. In page order.
    public static IReadOnlyList<SettingHit> Search(string? query)
    {
        var hits = new List<SettingHit>();
        if (IsBlank(query)) return hits;
        var terms = query!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var e in All)
            if (terms.All(t => HasWord(e.Title, t) || HasWord(e.Description, t) || HasWord(e.Keywords, t) || HasWord(e.Details, t)))
                hits.Add(new(e));
        return hits;
    }

    /// At most this many settings rows in the quick switcher: past that, typing more narrows it down.
    public const int SwitcherRows = 5;

    /// The quick switcher's settings rows (owner, 2026-12-07): Search's hits, best first, at most SwitcherRows. A title
    /// that starts with the typed text, then one holding every word, then title and keywords holding them, then the rest
    /// (the line or the ⓘ text); page order among equals. One typed character finds nothing: it would list most of them.
    public static IReadOnlyList<SettingHit> Best(string? query)
    {
        var q = query?.Trim() ?? "";
        if (q.Length < 2) return [];
        var terms = q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int Rank(SettingEntry e) => e.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0
            : terms.All(t => HasWord(e.Title, t)) ? 1
            : terms.All(t => HasWord(e.Title, t) || HasWord(e.Keywords, t)) ? 2 : 3;
        return Search(q).OrderBy(h => Rank(h.Entry)).Take(SwitcherRows).ToList(); // OrderBy is stable
    }

    /// A page's More section shows open while a hit sits in it, so a found setting is never hidden behind a closed bar.
    public static bool MoreOpens(IEnumerable<SettingHit> hits, int page) => hits.Any(h => h.Entry.Page == page && h.Entry.InMore);

    /// The line a screen reader announces as the results change.
    public static string Status(int count) => count switch
    {
        0 => "No setting matches. Try another word.",
        1 => "1 setting",
        _ => $"{count} settings",
    };

    /// Whether the status line is said again: not when it already shows these very words (shown is null while hidden).
    public static bool Announces(string? shown, string said) => shown != said;

    /// term starts a word of field: at its start or after a character that is not a letter or digit ("alt+q" and
    /// "(alt+q)" are found by "alt", "anti-cheat" by "cheat").
    static bool HasWord(string field, string term)
    {
        for (var i = field.IndexOf(term, StringComparison.OrdinalIgnoreCase); i >= 0; i = field.IndexOf(term, i + 1, StringComparison.OrdinalIgnoreCase))
            if (i == 0 || !char.IsLetterOrDigit(field[i - 1])) return true;
        return false;
    }
}
