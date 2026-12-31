using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FocusApp;

/// Which screen edge the drop strip shows at (settings page, 6a). Right is where it always was.
public enum StripEdge { Right, Left, Top, Bottom }

/// A view's tab areas (Decision 1, 2026-11-27): a strip along the top, a sidebar on the left (grouped
/// Files · Web · Apps), a strip along the bottom. Each tab is in one; an area with no tabs is hidden.
public enum TabArea { Top, Left, Bottom }

/// App-wide UI settings (new tabs' area, sidebar width, the settings page) and the email panel state per view.
/// Kept apart from workspaces.json so view saving stays untouched.
public sealed partial class Settings
{
    /// The values set this run (property names), by the settings page or Focus itself, whatever the value:
    /// a late read of the file (ReadLate) takes every other value from it. Parse's own sets don't count.
    readonly HashSet<string> _setThisRun = new(StringComparer.Ordinal);
    void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        field = value;
        _setThisRun.Add(name);
    }

    /// The area new tabs go to (settings page). Older files had a tab layout instead ("Vertical": the
    /// sidebar), read as Left. Written as its name ("Bottom").
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TabArea NewTabArea { get => _newTabArea; set => Set(ref _newTabArea, value); }
    TabArea _newTabArea;
    public double SidebarWidth { get => _sidebarWidth; set => Set(ref _sidebarWidth, value); }
    double _sidebarWidth = 272;
    /// The "still running in the tray" hint was shown once; never again.
    public bool TrayHintShown { get => _trayHintShown; set => Set(ref _trayHintShown, value); }
    bool _trayHintShown;
    /// A new top-level window opened by an app in a view joins that view (Decision 7).
    public bool NewWindowsJoin { get => _newWindowsJoin; set => Set(ref _newWindowsJoin, value); }
    bool _newWindowsJoin = true;
    /// New web tab makes a built-in (WebView2) tab instead of a default-browser window (Decision 15). Off by
    /// default: the default browser is used when Focus supports it.
    public bool BuiltInWebTabs { get => _builtInWebTabs; set => Set(ref _builtInWebTabs, value); }
    bool _builtInWebTabs;
    /// Where the drop strip shows; read as each drag shows it. Written as its name ("Top").
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public StripEdge StripPosition { get => _stripPosition; set => Set(ref _stripPosition, value); }
    StripEdge _stripPosition = StripEdge.Right;
    /// Apps that never show the drop strip, never join a view as a new window and can't be added with
    /// "+ Window", one entry per app as "notepad.exe" (Ignore and Unignore keep it so). Matched on the
    /// process name. Read-only here: Parse fills it, and the JSON writer only needs the getter.
    public IReadOnlyList<string> IgnoredApps => _ignoredApps;
    readonly List<string> _ignoredApps = new();
    // The same apps by AppKey, for IsIgnored (asked on every drag and every new window).
    readonly HashSet<string> _ignoredKeys = new(StringComparer.OrdinalIgnoreCase);
    /// Kept for settings.json backwards compatibility; held windows are always placed strictly inside their pane body
    /// with their own title bars.
    public bool NewViewsShowTitleBars { get => _newViewsShowTitleBars; set => Set(ref _newViewsShowTitleBars, value); }
    bool _newViewsShowTitleBars = true;
    /// Apps whose every window is in a view not on screen run in Windows efficiency mode (Efficiency.cs).
    public bool SaveBackgroundPower { get => _saveBackgroundPower; set => Set(ref _saveBackgroundPower, value); }
    bool _saveBackgroundPower = true;
    /// The email panel stays open until hidden (Decision 1, 2026-11-27). Off by default: it hides by itself
    /// 2 s after the pointer leaves it (MailAutoHide).
    public bool KeepEmailPanelOpen { get => _keepEmailPanelOpen; set => Set(ref _keepEmailPanelOpen, value); }
    bool _keepEmailPanelOpen;
    /// "Let Task open views" (Focus + Task step 1). Off by default: while on, Focus listens on a local
    /// current-user named pipe so the Task app can open a task's view when Start is pressed.
    public bool AllowTaskOpenViews { get => _allowTaskOpenViews; set => Set(ref _allowTaskOpenViews, value); }
    bool _allowTaskOpenViews;
    /// Split panes (fractal, review M3). On by default (owner, 2026-12-04; Split is in the tab menu and the view menu).
    /// Off: the Split entries hide, and a view saved with a split shows as one pane, each tab in its own area, its tree
    /// untouched in workspaces.json. Every setting is written in full, so a settings.json saved before this default
    /// keeps its explicit value; only a file without the key gets on. A late read takes it like any plain value.
    public bool SplitPanes { get => _splitPanes; set => Set(ref _splitPanes, value); }
    bool _splitPanes = true;
    /// "Let Focus change Outlook categories" (owner, 2026-12-03). Off on every start, whatever settings.json says:
    /// never written to it (JsonIgnore), dropped from it by Parse, and never taken by a late read (MergeFrom).
    /// Only the settings page turns it on, for this run.
    [JsonIgnore]
    public bool ChangeOutlookCategories { get => _changeOutlookCategories; set => _changeOutlookCategories = value; }
    bool _changeOutlookCategories;
    /// Settings → Appearance (owner, 2026-11-28): Match Windows (the default), Light or Dark. Windows high contrast
    /// wins over it (ThemeRule). Written as its name ("Dark").
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Appearance Appearance { get => _appearance; set => Set(ref _appearance, value); }
    Appearance _appearance;

    /// The view overlay (Decision 16): a small always-on-top pill to switch views from. On by default.
    public bool ShowViewOverlay { get => _showViewOverlay; set => Set(ref _showViewOverlay, value); }
    bool _showViewOverlay = true;
    /// Compact always-visible view strip above TopRow when 2+ views exist. On by default.
    public bool ShowViewStrip
    {
        get => _showViewStrip;
        set
        {
            var changed = _showViewStrip != value;
            Set(ref _showViewStrip, value);
            if (changed && !ViewStripEvents.Parsing) ViewStripEvents.Changed?.Invoke();
        }
    }
    bool _showViewStrip = true;
    /// Alt+Q opens the overview (fractal 9a; on by default, owner). Off: Alt+Q is left to every app (Office's Search box)
    /// and no background last-seen pictures (OverviewKeys.BackgroundCaptures). Merged on a late read like the rest.
    public bool OverviewShortcut { get => _overviewShortcut; set => Set(ref _overviewShortcut, value); }
    bool _overviewShortcut = true;
    /// Quick switcher global shortcut: Ctrl+Alt+K (default, deconflicted from Task's Ctrl+Alt+Space), Ctrl+Alt+Space, or Off.
    /// Written as its name ("CtrlAltK"). Merged on a late read like the rest.
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SwitcherShortcut SwitcherShortcut { get => _switcherShortcut; set => Set(ref _switcherShortcut, value); }
    SwitcherShortcut _switcherShortcut = SwitcherShortcut.CtrlAltK;
    /// Check GitHub Releases for updates automatically on startup. On by default.
    public bool CheckForUpdates { get => _checkForUpdates; set => Set(ref _checkForUpdates, value); }
    bool _checkForUpdates = true;
    /// The overlay hides while a window is full screen on its monitor (Decision 16's first rule). Off by default
    /// (owner, 2026-11-27): it stays shown, above the full-screen window.
    public bool HideOverlayInFullScreen { get => _hideOverlayInFullScreen; set => Set(ref _hideOverlayInFullScreen, value); }
    bool _hideOverlayInFullScreen;
    /// The monitor the overlay was last on (OverlayPlace.MonitorKey); null: the primary monitor.
    public string? OverlayMonitor { get => _overlayMonitor; set => Set(ref _overlayMonitor, value); }
    string? _overlayMonitor;
    /// Where the overlay was left on each monitor, by OverlayPlace.MonitorKey. Read-only here like
    /// IgnoredApps: Parse fills it, SetOverlaySpot changes it, and a late read merges it entry by entry.
    public IReadOnlyDictionary<string, OverlaySpot> OverlaySpots => _overlaySpots;
    readonly Dictionary<string, OverlaySpot> _overlaySpots = new(StringComparer.OrdinalIgnoreCase);
    public void SetOverlaySpot(string monitor, OverlaySpot spot) => _overlaySpots[monitor] = spot;

    /// The Hands off list (Decision 18), saved as an array of exe names. A file without it starts from
    /// HandsOffList.Defaults; one with it, even empty, keeps what it says. One instance for the run (Parse
    /// makes it, a late read merges into it), so HandsOffList.Changed can be watched.
    public HandsOffList HandsOffApps => _handsOff;
    HandsOffList _handsOff = new();
    /// The Hands off defaults version HandsOffApps has seen (HandsOffList.AddNewDefaults): a file without it has seen
    /// none, so Parse adds the later defaults to its saved list once; every file written after has this run's.
    public int HandsOffDefaults { get; set; } = HandsOffList.DefaultsVersion;

    /// Auto-sort rules (Decision 20), in the order they're tried. Read-only here like IgnoredApps: Parse fills
    /// it, SetSortRules replaces it, and a late read adds the file's that this run doesn't have (SortRules.Merge).
    public IReadOnlyList<SortRule> SortRules => _sortRules;
    List<SortRule> _sortRules = new();
    public void SetSortRules(IEnumerable<SortRule> rules)
    {
        _sortRules = rules.ToList();
        _setThisRun.Add(nameof(SortRules));
    }

    /// Pinned apps on the Empty-View Launchpad. Null means not yet seeded (first run); an empty list means the
    /// user explicitly cleared all tiles. Read-only here like SortRules: Parse fills it, SetLaunchpadApps replaces it.
    public IReadOnlyList<LaunchpadApp>? LaunchpadApps => _launchpadApps;
    List<LaunchpadApp>? _launchpadApps;
    public void SetLaunchpadApps(IEnumerable<LaunchpadApp> apps)
    {
        _launchpadApps = apps.ToList();
        _setThisRun.Add(nameof(LaunchpadApps));
        if (!LaunchpadEvents.Parsing) LaunchpadEvents.Changed?.Invoke();
    }

    /// Whether the Empty-View Launchpad shows the default browser's Bookmarks Bar. On by default.
    public bool ShowLaunchpadBookmarks
    {
        get => _showLaunchpadBookmarks;
        set
        {
            var changed = _showLaunchpadBookmarks != value;
            Set(ref _showLaunchpadBookmarks, value);
            if (changed && !LaunchpadEvents.Parsing) LaunchpadEvents.Changed?.Invoke();
        }
    }
    bool _showLaunchpadBookmarks = true;

    // Kept in a nested static holder so Parse/SetLaunchpadApps/ShowLaunchpadBookmarks in unit tests
    // never trigger Settings's static constructor (FilePath/Current).
    static class LaunchpadEvents
    {
        [ThreadStatic] public static bool Parsing;
        public static Action? Changed;
    }

    static class ViewStripEvents
    {
        [ThreadStatic] public static bool Parsing;
        public static Action? Changed;
    }

    /// Whether a process ("notepad", as Native.GetProcessName gives it) is on the ignored list.
    public bool IsIgnored(string process) => _ignoredKeys.Contains(AppKey(process));

    /// Adds an app ("notepad", "notepad.exe" or a path) as "notepad.exe". False if it's empty or already there.
    public bool Ignore(string name)
    {
        var key = AppKey(name);
        if (key.Length == 0 || !_ignoredKeys.Add(key)) return false;
        _ignoredApps.Add(key + ".exe");
        return true;
    }

    /// Takes an app off the list, whichever way it was written.
    public void Unignore(string name)
    {
        var key = AppKey(name);
        _ignoredKeys.Remove(key);
        _ignoredApps.RemoveAll(a => string.Equals(AppKey(a), key, StringComparison.OrdinalIgnoreCase));
    }

    /// An app name as typed, picked or pasted as a path, down to the file name without ".exe".
    public static string AppKey(string name)
    {
        var n = name.Trim().Trim('"').Trim();
        n = n[(n.LastIndexOfAny(['\\', '/']) + 1)..];
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }
    /// Email panel shown, keyed by Workspace.Id.
    public Dictionary<Guid, bool> EmailPanel { get; set; } = new();
    /// Left tab area expanded with its button (true) or a rail (false, the default), keyed by Workspace.Id.
    public Dictionary<Guid, bool> SidebarExpanded { get; set; } = new();
    /// The Outlook category Outlook last accepted for each view (4a), keyed by Workspace.Id, so a rename made
    /// while Outlook was closed still finds the view's emails after a restart.
    public Dictionary<Guid, string> OutlookCategory { get; set; } = new();

    /// App-wide: one settings file shared by every view and window.
    public static Settings Current { get; } = Load();

    /// Drop a deleted view's state.
    public void ForgetView(Guid id)
    {
        // OutlookCategory stays until the view's Undo expires (ViewManager.Outlook.cs), so Undo keeps it.
        if (EmailPanel.Remove(id) | SidebarExpanded.Remove(id)) Save();
    }

    /// Drop per-view entries for views that no longer exist (deleted while another build ran, say).
    public void ForgetViewsExcept(IEnumerable<Guid> live)
    {
        var keep = live.ToHashSet();
        var dead = EmailPanel.Keys.Where(id => !keep.Contains(id)).ToList();
        foreach (var id in dead) EmailPanel.Remove(id);
        var deadSides = SidebarExpanded.Keys.Where(id => !keep.Contains(id)).ToList();
        foreach (var id in deadSides) SidebarExpanded.Remove(id);
        var deadCats = OutlookCategory.Keys.Where(id => !keep.Contains(id)).ToList();
        foreach (var id in deadCats) OutlookCategory.Remove(id);
        if (dead.Count + deadSides.Count + deadCats.Count > 0) Save();
    }

    /// Closed when the file exists but couldn't be read (locked by antivirus or another instance): the defaults
    /// in memory must not overwrite the good file. Each save tries the read again (ReadLate).
    readonly ReadGate _gate = new();
    bool _notSavingTold;

    static readonly string FilePath = DefaultPath();

    /// Where settings.json is. In the tests (FOCUS_TESTS, set only by Focus.Tests.csproj) it is in the temp folder
    /// the test set as Focus.SettingsDir, and with none set, or one outside the temp folder, it throws: no test can
    /// reach the real file.
    internal static string DefaultPath()
    {
#if FOCUS_TESTS
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (AppContext.GetData("Focus.SettingsDir") is not string dir || dir.Length == 0
            || !Path.GetFullPath(dir).StartsWith(temp, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Tests must set Focus.SettingsDir to a folder in the temp folder before using Settings.");
        return Path.Combine(Path.GetFullPath(dir), "settings.json");
#else
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Focus", "settings.json");
#endif
    }

    /// Store.Log and Store.TellNotSaving in the app (Settings.App.cs). The tests don't link that file, so there
    /// these calls are left out.
    static partial void Log(string text);
    static partial void TellNotSaving(string text);

    public static Settings Load()
    {
        // An IO error is retried and never counts as bad JSON. Any exception from Parse (bad JSON, or JSON of the
        // wrong shape) does: kept as .bad, then defaults that may be saved. It must not crash startup either way
        // (Current is a static initializer).
        var r = SafeFile.Read(FilePath, Parse, tries: 4, waitMs: 250);
        var s = r.Value ?? new();
        s._gate.Started(r.Outcome);
        if (r.Outcome == ReadOutcome.Bad)
        {
            Log($"settings.json unreadable, kept as .bad: {r.Error}");
            SafeFile.KeepBadCopy(FilePath);
        }
        else if (r.Outcome == ReadOutcome.Unreadable) Log($"settings.json couldn't be read after 4 tries, using defaults and not saving until it can be read: {r.Error}");
        s.KeepDroppedValues(s);
        return s;
    }

    /// Parse left out a value it couldn't read: the file is kept as .bad before a save writes over it.
    void KeepDroppedValues(Settings read)
    {
        if (read._dropped.Count == 0) return;
        Log($"settings.json has values that can't be read ({string.Join(", ", read._dropped)}): defaults used for them, the file kept as .bad");
        SafeFile.KeepBadCopy(FilePath);
    }
    readonly List<string> _dropped = new();

    /// True while the start's read hasn't worked yet.
    public bool Unread => _gate.Unread;

    /// A try at the unread file without waiting for a change to save, so its Hands off and ignore lists apply
    /// soon. True once read: then it is saved, with what this run changed meanwhile.
    public bool RetryRead()
    {
        lock (_saveLock)
        {
            if (!_gate.Unread) return true;
            if (!_gate.MayWrite(ReadLate)) return false;
            Save();
            return true;
        }
    }
    readonly object _saveLock = new();

    /// One more try at a settings.json the start couldn't read. Read: its values are merged in (a value set this
    /// run keeps this run's), then saving goes on.
    ReadOutcome ReadLate()
    {
        var r = SafeFile.Read(FilePath, Parse);
        if (r.Outcome == ReadOutcome.Ok)
        {
            KeepDroppedValues(r.Value!);
            var n = MergeFrom(r.Value!);
            Log($"settings.json read at last: {n} values taken from it, the ones changed this run kept");
            if (n > 0) ReadLateMerged?.Invoke();
        }
        else if (r.Outcome == ReadOutcome.Bad)
        {
            Log($"settings.json read at last but doesn't parse, kept as .bad: {r.Error}");
            SafeFile.KeepBadCopy(FilePath);
        }
        return r.Outcome;
    }

    /// The file's values for everything this run hasn't set (SettingsMerge). The per-view dictionaries and the
    /// ignore list started empty this run, so all they hold was set this run: merged entry by entry, this run's
    /// entry winning.
    int MergeFrom(Settings file)
    {
        var n = 0;
        foreach (var (id, v) in file.EmailPanel) if (EmailPanel.TryAdd(id, v)) n++;
        foreach (var (id, v) in file.SidebarExpanded) if (SidebarExpanded.TryAdd(id, v)) n++;
        foreach (var (id, v) in file.OutlookCategory) if (OutlookCategory.TryAdd(id, v)) n++;
        foreach (var a in file.IgnoredApps) if (Ignore(a)) n++;
        n += _handsOff.Merge(file.HandsOffApps);
        // Entry by entry like IgnoredApps: a rule made this run before the file could be read keeps the file's rules.
        var (rules, taken) = FocusApp.SortRules.Merge(_sortRules, file._sortRules);
        _sortRules = rules;
        n += taken;
        if (!_setThisRun.Contains(nameof(LaunchpadApps)) && file._launchpadApps != null)
        {
            _launchpadApps = file._launchpadApps.ToList();
            n++;
        }
        n += OverlayPlace.MergeSpots(_overlaySpots, file.OverlaySpots);
        var props = typeof(Settings).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0 && p.Name is not (nameof(EmailPanel) or nameof(SidebarExpanded) or nameof(OutlookCategory) or nameof(ChangeOutlookCategories)))
            .ToDictionary(p => p.Name);
        var set = new HashSet<string>(_setThisRun); // the copies below record themselves
        n += SettingsMerge.Merge(props.Keys, set, name => props[name].SetValue(this, props[name].GetValue(file)));
        return n;
    }

    /// Per-view keys that aren't a Guid (an earlier build keyed by view name) or values that
    /// aren't a bool are skipped, not a reason to throw the whole file away.
    internal static Settings Parse(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject root) throw new JsonException("not a JSON object");
        var panels = root[nameof(EmailPanel)] as JsonObject;
        root.Remove(nameof(EmailPanel));
        var sides = root[nameof(SidebarExpanded)] as JsonObject;
        root.Remove(nameof(SidebarExpanded));
        var cats = root[nameof(OutlookCategory)] as JsonObject;
        root.Remove(nameof(OutlookCategory));
        // Never read from the file (every start is off), and a value of any type is dropped before Deserialize,
        // so it can't send the file to .bad.
        root.Remove(nameof(ChangeOutlookCategories));
        // The settings page's values (6a): one this build can't read (an unknown edge, a stray number)
        // falls back to the default instead of throwing the whole file away.
        var edge = root[nameof(StripPosition)] as JsonValue;
        root.Remove(nameof(StripPosition));
        var area = root[nameof(NewTabArea)] as JsonValue;
        root.Remove(nameof(NewTabArea));
        var look = root[nameof(Appearance)] as JsonValue;
        root.Remove(nameof(Appearance));
        var switcherKey = root[nameof(SwitcherShortcut)] as JsonValue;
        root.Remove(nameof(SwitcherShortcut));
        var vertical = root["Vertical"] as JsonValue;
        root.Remove("Vertical");
        var ignored = root[nameof(IgnoredApps)] as JsonArray;
        root.Remove(nameof(IgnoredApps));
        var spots = root[nameof(OverlaySpots)] as JsonObject;
        root.Remove(nameof(OverlaySpots));
        var handsOff = root[nameof(HandsOffApps)] as JsonArray;
        root.Remove(nameof(HandsOffApps));
        var seen = root[nameof(HandsOffDefaults)] as JsonValue;
        root.Remove(nameof(HandsOffDefaults));
        var seenVersion = seen != null && seen.TryGetValue<int>(out var version) ? version : 0;
        var rules = root[nameof(SortRules)] as JsonArray;
        root.Remove(nameof(SortRules));
        var launchpadApps = root[nameof(LaunchpadApps)] as JsonArray;
        root.Remove(nameof(LaunchpadApps));
        // One wrong-typed value must not reset everything else (the Hands off list above all): it is left out and
        // the rest read again.
        Settings? s = null;
        var dropped = new List<string>();
        LaunchpadEvents.Parsing = true;
        ViewStripEvents.Parsing = true;
        try
        {
            while (s == null)
            {
                try { s = root.Deserialize<Settings>() ?? new(); }
                catch (JsonException ex) when (ex.Path?.Split('.', '[') is [_, var bad, ..] && root.Remove(bad)) { dropped.Add(bad); }
            }
        }
        finally { LaunchpadEvents.Parsing = false; ViewStripEvents.Parsing = false; }
        s._dropped.AddRange(dropped);
        if (edge != null && edge.TryGetValue<string>(out var e) && !int.TryParse(e, out _)
            && Enum.TryParse<StripEdge>(e, ignoreCase: true, out var pos) && Enum.IsDefined(pos))
            s.StripPosition = pos;
        if (area != null && area.TryGetValue<string>(out var areaName) && !int.TryParse(areaName, out _)
            && Enum.TryParse<TabArea>(areaName, ignoreCase: true, out var where) && Enum.IsDefined(where))
            s.NewTabArea = where;
        else if (area == null && vertical != null && vertical.TryGetValue<bool>(out var side) && side)
            s.NewTabArea = TabArea.Left;
        if (look != null && look.TryGetValue<string>(out var lookName)) s.Appearance = ThemeRule.Parse(lookName);
        if (switcherKey != null && switcherKey.TryGetValue<string>(out var switcherName)) s.SwitcherShortcut = SwitcherShortcutRule.Parse(switcherName);
        // Through Ignore, so "notepad", "Notepad.exe" and a full path written by hand become one entry.
        foreach (var n in ignored ?? new JsonArray())
            if (n is JsonValue v && v.TryGetValue<string>(out var a)) s.Ignore(a);
        if (handsOff != null)
        {
            s._handsOff = new(handsOff.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var e) ? e : "").Where(e => e.Length > 0));
            s._handsOff.AddNewDefaults(seenVersion);
        }
        // A newer build's version is kept, so going back to this build never makes that one re-add what it added.
        s.HandsOffDefaults = Math.Max(seenVersion, HandsOffList.DefaultsVersion);
        foreach (var (key, spot) in OverlayPlace.ParseSpots(spots)) s._overlaySpots[key] = spot;
        s._sortRules = FocusApp.SortRules.Parse(rules);
        s._launchpadApps = LaunchpadRules.ParseAppsJson(launchpadApps);
        s.EmailPanel = SettingsMerge.ViewFlags(panels);
        s.SidebarExpanded = SettingsMerge.ViewFlags(sides);
        s.OutlookCategory = new();
        foreach (var (key, value) in cats ?? new JsonObject())
            if (Guid.TryParse(key, out var id) && value is JsonValue v && v.TryGetValue<string>(out var cat))
                s.OutlookCategory[id] = cat;
        s._setThisRun.Clear(); // read from the file, not set this run
        return s;
    }

    /// A late read took values from settings.json (on the thread that saved): what was applied from the
    /// defaults at start (the view overlay's setting and spot) is applied again.
    public static event Action? ReadLateMerged;

    /// Launchpad pinned apps or bookmarks visibility changed: keeps all open Focus windows in sync.
    public static event Action? LaunchpadChanged
    {
        add => LaunchpadEvents.Changed += value;
        remove => LaunchpadEvents.Changed -= value;
    }

    /// ShowViewStrip changed: keeps all open Focus windows and Settings in sync.
    public static event Action? ViewStripChanged
    {
        add => ViewStripEvents.Changed += value;
        remove => ViewStripEvents.Changed -= value;
    }

    /// Settings were saved (on the thread that saved them): for what copies a setting elsewhere (the admin
    /// helper's strip edge).
    public static event Action? Saved;

    /// False if it wasn't written (the file couldn't be read at start, or the write failed; logged).
    public bool Save()
    {
        lock (_saveLock) // one save at a time; what Saved and the hooks start is only queued, so none waits on it
        {
            if (!_gate.MayWrite(ReadLate))
            {
                Log("settings.json not saved: it still can't be read, so it isn't written over");
                if (!_notSavingTold) { _notSavingTold = true; TellNotSaving("Focus can't read its settings file, so changes aren't saved for now. See debug.log."); }
                return false;
            }
            try
            {
                SafeFile.WriteAtomic(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                Saved?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                Log($"settings.json not saved: {ex.Message}");
                return false;
            }
        }
    }
}
