using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FocusApp;

/// Pure, deterministic rules for the Empty-View Launchpad: path & .lnk validation, Chromium ProgId mapping,
/// bounded Bookmarks JSON parsing, app list operations, Settings JSON parsing/merging, and the pending app launch
/// state machine. Linked directly into Focus.Tests (no WPF or Win32 calls).
public static class LaunchpadRules
{
    public const int MaxLocalStateBytes = 2 * 1024 * 1024;
    public const int MaxBookmarksBytes = 4 * 1024 * 1024;
    public const int MaxBookmarkDepth = 8;
    public const int MaxBookmarkNodes = 500;
    public const int MaxBookmarkTitleLength = 200;
    public const int MaxAppNameLength = 80;

    public const long ColdDeadlineMs = 20_000;
    public const long WarmDeadlineMs = 8_000;
    public const int PollIntervalMs = 150;

    // ───────────── Path & .lnk safety validation ─────────────

    /// Strict local-path guard used before icon extraction, disk probing, saving, or execution.
    /// Rejects null/empty, control characters, relative paths, UNC paths, device paths (\\?\, \\.\),
    /// and NTFS alternate data streams (':' after the drive-letter index 1).
    public static bool IsSafeLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var s = path.Trim();
        if (s.Length < 3) return false;
        foreach (var ch in s)
            if (char.IsControl(ch)) return false;
        // Reject device paths (\\?\ and \\.\) and UNC paths (\\server\..., //server/...).
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal)
            || s.StartsWith(@"\\.\", StringComparison.Ordinal)
            || s.StartsWith(@"\\", StringComparison.Ordinal)
            || s.StartsWith("//", StringComparison.Ordinal)
            || SafeLinks.IsUncPath(s))
            return false;
        // Must be a drive-rooted local path: "C:\..." or "C:/...".
        if (!char.IsAsciiLetter(s[0]) || s[1] != ':' || s[2] is not ('\\' or '/'))
            return false;
        // Reject alternate data streams (any ':' after the drive colon at index 1).
        if (s.IndexOf(':', 2) >= 0) return false;
        return true;
    }

    /// Validates a LaunchpadApp's target according to its kind.
    public static bool IsSafeTarget(string? target, LaunchpadAppKind kind) =>
        kind == LaunchpadAppKind.DefaultBrowser
            ? string.IsNullOrEmpty(target) || IsSafeLocalPath(target)
            : IsSafeLocalPath(target);

    /// Validates metadata extracted from a `.lnk` shortcut via IShellLinkW (SLGP_RAWPATH / SLR_NO_UI).
    /// Rejects UNC/device/relative/ADS targets, unsafe icon locations, unsafe working directories,
    /// and (for user-dropped/browsed shortcuts) any non-empty command-line arguments.
    public static bool ValidateShellLink(ShellLinkInfo? info, bool rejectArguments = true)
    {
        if (info == null) return false;
        if (!IsSafeLocalPath(info.TargetPath)) return false;
        if (rejectArguments && !string.IsNullOrWhiteSpace(info.Arguments)) return false;
        if (!string.IsNullOrWhiteSpace(info.IconLocation) && !IsSafeLocalPath(info.IconLocation)) return false;
        if (!string.IsNullOrWhiteSpace(info.WorkingDirectory) && !IsSafeLocalPath(info.WorkingDirectory)) return false;
        return true;
    }

    /// True if a resolved `.lnk` target is supported by Launchpad: must be a safe local path
    /// that is either an existing directory or an `.exe` file (rejects `.pdf`, `.docx`, `.bat`, `.cmd`, etc.).
    public static bool IsSupportedShellLinkTarget(string? targetPath, bool isDirectory)
    {
        if (!IsSafeLocalPath(targetPath)) return false;
        return isDirectory || targetPath!.Trim().EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    /// Known launcher-exe → window-process aliases (e.g. Windows Terminal's wt.exe spawns WindowsTerminal.exe).
    public static string? KnownProcessAlias(string? targetPath)
    {
        var proc = NormalizeProcessName(targetPath);
        if (proc == null) return null;
        if (proc.Equals("wt", StringComparison.OrdinalIgnoreCase)) return "WindowsTerminal";
        if (proc.Equals("launcher", StringComparison.OrdinalIgnoreCase)
            && targetPath != null && targetPath.Contains("Opera", StringComparison.OrdinalIgnoreCase))
            return "opera";
        return null;
    }

    /// Recomputes expected process names directly from a freshly resolved target path
    /// (preserving known aliases like wt.exe → WindowsTerminal, never trusting stale shortcut metadata).
    public static IReadOnlySet<string> ExpectedProcessesForResolvedTarget(string resolvedTargetPath, bool isFolder)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (isFolder)
        {
            set.Add("explorer");
            return set;
        }
        if (KnownProcessAlias(resolvedTargetPath) is { } alias)
        {
            set.Add(alias);
            return set;
        }
        if (NormalizeProcessName(resolvedTargetPath) is { } derived)
            set.Add(derived);
        return set;
    }

    /// Chooses a safe working directory for launching targetPath. Targets under WindowsApps (e.g. wt.exe)
    /// use the user profile folder instead of the restricted WindowsApps directory.
    public static string ResolveWorkingDirectory(string targetPath, string userProfileDir)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return userProfileDir;
        if (targetPath.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            || targetPath.Contains("/Microsoft/WindowsApps/", StringComparison.OrdinalIgnoreCase))
            return userProfileDir;
        var dir = Path.GetDirectoryName(targetPath);
        return string.IsNullOrWhiteSpace(dir) ? userProfileDir : dir;
    }

    /// Extracts the normalized process name (without .exe) from a path or process string.
    public static string? NormalizeProcessName(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) return null;
        var key = Settings.AppKey(pathOrName);
        return key.Length > 0 ? key : null;
    }

    /// Computes the set of expected process names for a Launchpad tile launch.
    public static IReadOnlySet<string> ExpectedProcessesFor(LaunchpadApp app, string? resolvedTargetPath = null)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (app.ExpectedProcesses is { Length: > 0 })
        {
            foreach (var p in app.ExpectedProcesses)
                if (NormalizeProcessName(p) is { } norm) set.Add(norm);
        }
        if (set.Count > 0) return set;
        if (app.Kind == LaunchpadAppKind.Folder)
        {
            set.Add("explorer");
            return set;
        }
        if (NormalizeProcessName(resolvedTargetPath ?? app.Target) is { } derived)
            set.Add(derived);
        return set;
    }

    /// True if the target process is excluded from Focus attachment (Hands off, ignored apps, or Classic Outlook).
    public static bool IsExcludedTarget(string? processName, HandsOffList handsOff, Func<string, bool> isIgnored)
    {
        var norm = NormalizeProcessName(processName);
        if (norm == null) return false;
        if (handsOff.Matches(norm + ".exe") || handsOff.Matches(norm)) return true;
        if (isIgnored(norm)) return true;
        // Classic Outlook's main window is refused by JoinRefusal and stays on the desktop.
        if (norm.Equals("OUTLOOK", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// Returns the normalized Office process ("EXCEL", "WINWORD", "POWERPNT") if this launch targets Office, else null.
    public static string? OfficeProcessFor(IEnumerable<string> expectedProcesses)
    {
        foreach (var p in expectedProcesses)
            if (OfficeCrashRule.NormalizeProcess(p) is { } office) return office;
        return null;
    }

    // ───────────── Chromium ProgId → Bookmarks mapping ─────────────

    /// Maps a Windows https ProgId to its Chromium browser user-data specification, or null if unsupported.
    public static ChromiumBrowserSpec? MapChromiumProgId(string? progId)
    {
        if (string.IsNullOrWhiteSpace(progId)) return null;
        var id = progId.Trim();
        if (id.StartsWith("MSEdgeHTM", StringComparison.OrdinalIgnoreCase))
            return new("Microsoft Edge", @"Microsoft\Edge\User Data", UseLocalAppData: true, FlatProfile: false);
        if (id.StartsWith("ChromeHTML", StringComparison.OrdinalIgnoreCase))
            return new("Google Chrome", @"Google\Chrome\User Data", UseLocalAppData: true, FlatProfile: false);
        if (id.StartsWith("BraveHTML", StringComparison.OrdinalIgnoreCase))
            return new("Brave", @"BraveSoftware\Brave-Browser\User Data", UseLocalAppData: true, FlatProfile: false);
        if (id.StartsWith("VivaldiHTM", StringComparison.OrdinalIgnoreCase))
            return new("Vivaldi", @"Vivaldi\User Data", UseLocalAppData: true, FlatProfile: false);
        if (id.StartsWith("OperaGX", StringComparison.OrdinalIgnoreCase))
            return new("Opera GX", @"Opera Software\Opera GX Stable", UseLocalAppData: false, FlatProfile: true);
        if (id.StartsWith("Opera", StringComparison.OrdinalIgnoreCase))
            return new("Opera", @"Opera Software\Opera Stable", UseLocalAppData: false, FlatProfile: true);
        return null;
    }

    /// Rejects path separators, traversal sequences, colons, control chars, and overly long profile directory names.
    public static bool IsSafeProfileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var s = name.Trim();
        if (s.Length == 0 || s.Length > 128) return false;
        if (s is "." or ".." || s.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var ch in s)
        {
            if (char.IsControl(ch) || ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return false;
        }
        return true;
    }

    /// Resolves a child path inside baseDir and verifies canonical containment (GetFullPath stays strictly under baseDir).
    public static string? ResolveContainedPath(string baseDir, params string[] segments)
    {
        if (string.IsNullOrWhiteSpace(baseDir)) return null;
        try
        {
            var fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var combined = fullBase;
            foreach (var seg in segments)
            {
                if (string.IsNullOrWhiteSpace(seg) || Path.IsPathRooted(seg)) return null;
                combined = Path.Combine(combined, seg);
            }
            var fullTarget = Path.GetFullPath(combined);
            var prefix = fullBase + Path.DirectorySeparatorChar;
            return fullTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? fullTarget : null;
        }
        catch { return null; }
    }

    /// Extracts `profile.last_used` from Chromium's `Local State` JSON, falling back to "Default".
    public static string ExtractActiveProfileName(string? localStateJson)
    {
        if (string.IsNullOrWhiteSpace(localStateJson)) return "Default";
        if (Encoding.UTF8.GetByteCount(localStateJson) > MaxLocalStateBytes) return "Default";
        try
        {
            using var doc = JsonDocument.Parse(localStateJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("profile", out var profile)
                && profile.ValueKind == JsonValueKind.Object
                && profile.TryGetProperty("last_used", out var lastUsed)
                && lastUsed.ValueKind == JsonValueKind.String
                && lastUsed.GetString() is { } name
                && IsSafeProfileName(name))
            {
                return name.Trim();
            }
        }
        catch { }
        return "Default";
    }

    /// Parses Chromium's `Bookmarks` JSON (`roots.bookmark_bar.children`) with strict bounds on bytes,
    /// recursion depth, total nodes, title length, and `SafeLinks.IsWebUrl(url)` filtering.
    public static IReadOnlyList<BookmarkNode> ParseChromiumBookmarks(string? bookmarksJson)
    {
        if (string.IsNullOrWhiteSpace(bookmarksJson)) return [];
        if (Encoding.UTF8.GetByteCount(bookmarksJson) > MaxBookmarksBytes) return [];
        try
        {
            using var doc = JsonDocument.Parse(bookmarksJson, new JsonDocumentOptions { MaxDepth = 32 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return [];
            if (!doc.RootElement.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Object) return [];
            if (!roots.TryGetProperty("bookmark_bar", out var bar) || bar.ValueKind != JsonValueKind.Object) return [];
            if (!bar.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array) return [];
            var count = 0;
            return ParseBookmarkChildren(children, depth: 0, ref count);
        }
        catch { return []; }
    }

    static List<BookmarkNode> ParseBookmarkChildren(JsonElement array, int depth, ref int count)
    {
        var list = new List<BookmarkNode>();
        if (depth > MaxBookmarkDepth || count >= MaxBookmarkNodes) return list;

        foreach (var el in array.EnumerateArray())
        {
            if (count >= MaxBookmarkNodes) break;
            if (el.ValueKind != JsonValueKind.Object) continue;
            var type = el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var rawName = el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;

            if (string.Equals(type, "url", StringComparison.OrdinalIgnoreCase))
            {
                var url = el.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (!SafeLinks.IsWebUrl(url)) continue;
                var title = ClampTitle(rawName, fallback: HostOf(url!));
                list.Add(new BookmarkNode(title, url!));
                count++;
            }
            else if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase))
            {
                if (depth >= MaxBookmarkDepth) continue;
                if (!el.TryGetProperty("children", out var sub) || sub.ValueKind != JsonValueKind.Array) continue;
                count++;
                var subItems = ParseBookmarkChildren(sub, depth + 1, ref count);
                if (subItems.Count == 0) continue;
                var title = ClampTitle(rawName, fallback: "Folder");
                list.Add(new BookmarkNode(title, null, subItems));
            }
        }
        return list;
    }

    static string ClampTitle(string? raw, string fallback)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) s = fallback;
        return s.Length <= MaxBookmarkTitleLength ? s : s[..MaxBookmarkTitleLength];
    }

    /// Returns the host of an http(s) URL (without leading "www."), or empty string.
    public static string HostOf(string? url)
    {
        if (!SafeLinks.IsWebUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        var host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && host.Length > 4 ? host[4..] : host;
    }

    /// Deterministic single-letter monogram for a bookmark's domain (zero network requests).
    public static string BookmarkMonogram(string? url, string? title = null)
    {
        var host = HostOf(url);
        foreach (var ch in host)
            if (char.IsLetterOrDigit(ch)) return char.ToUpperInvariant(ch).ToString();
        if (!string.IsNullOrWhiteSpace(title))
        {
            foreach (var ch in title.Trim())
                if (char.IsLetterOrDigit(ch)) return char.ToUpperInvariant(ch).ToString();
        }
        return "?";
    }

    /// Deterministic color palette index for a bookmark's domain.
    public static int BookmarkColorIndex(string? url, int paletteSize)
    {
        if (paletteSize <= 0) return 0;
        var host = HostOf(url).ToLowerInvariant();
        uint hash = 2166136261;
        foreach (var ch in host)
        {
            hash ^= ch;
            hash *= 16777619;
        }
        return (int)(hash % (uint)paletteSize);
    }

    // ───────────── App list helpers & Settings JSON ─────────────

    public static (List<LaunchpadApp> List, bool Added) AddApp(IReadOnlyList<LaunchpadApp> current, LaunchpadApp app)
    {
        var list = current.ToList();
        if (string.IsNullOrWhiteSpace(app.Name) || !IsSafeTarget(app.Target, app.Kind))
            return (list, false);

        var normTarget = app.Kind == LaunchpadAppKind.DefaultBrowser ? "" : NormalizeTargetKey(app.Target);
        foreach (var existing in list)
        {
            if (app.Kind == LaunchpadAppKind.DefaultBrowser && existing.Kind == LaunchpadAppKind.DefaultBrowser)
                return (list, false);
            if (app.Kind != LaunchpadAppKind.DefaultBrowser
                && existing.Kind != LaunchpadAppKind.DefaultBrowser
                && string.Equals(NormalizeTargetKey(existing.Target), normTarget, StringComparison.OrdinalIgnoreCase))
                return (list, false);
        }

        var id = string.IsNullOrWhiteSpace(app.Id) ? Guid.NewGuid().ToString("N")[..12] : app.Id.Trim();
        var name = ClampAppName(app.Name);
        list.Add(app with { Id = id, Name = name });
        return (list, true);
    }

    public static List<LaunchpadApp> RenameApp(IReadOnlyList<LaunchpadApp> current, string id, string newName)
    {
        var list = current.ToList();
        var trimmed = ClampAppName(newName);
        if (trimmed.Length == 0) return list;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, id, StringComparison.Ordinal))
            {
                list[i] = list[i] with { Name = trimmed };
                break;
            }
        }
        return list;
    }

    public static List<LaunchpadApp> MoveApp(IReadOnlyList<LaunchpadApp> current, string id, int delta)
    {
        var list = current.ToList();
        var idx = list.FindIndex(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (idx < 0 || delta == 0) return list;
        var target = Math.Clamp(idx + delta, 0, list.Count - 1);
        if (target == idx) return list;
        var item = list[idx];
        list.RemoveAt(idx);
        list.Insert(target, item);
        return list;
    }

    public static List<LaunchpadApp> RemoveApp(IReadOnlyList<LaunchpadApp> current, string id)
    {
        var list = current.ToList();
        list.RemoveAll(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        return list;
    }

    public static string NormalizeTargetKey(string path)
    {
        var s = path.Trim();
        try
        {
            var full = Path.GetFullPath(s);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd('\\', '/');
        }
        catch { return s.TrimEnd('\\', '/'); }
    }

    static string ClampAppName(string name)
    {
        var s = (name ?? "").Trim();
        return s.Length <= MaxAppNameLength ? s : s[..MaxAppNameLength];
    }

    /// Defensively parses `LaunchpadApps` from settings.json before `Deserialize<Settings>()`.
    /// Returns null if the JSON node is null (first-run / unset), or a valid list (possibly empty) skipping malformed entries.
    public static List<LaunchpadApp>? ParseAppsJson(JsonArray? arr)
    {
        if (arr == null) return null;
        var list = new List<LaunchpadApp>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in arr)
        {
            if (node is not JsonObject obj) continue;
            var id = obj[nameof(LaunchpadApp.Id)] is JsonValue iv && iv.TryGetValue<string>(out var idStr) ? idStr.Trim() : "";
            var name = obj[nameof(LaunchpadApp.Name)] is JsonValue nv && nv.TryGetValue<string>(out var nameStr) ? ClampAppName(nameStr) : "";
            var target = obj[nameof(LaunchpadApp.Target)] is JsonValue tv && tv.TryGetValue<string>(out var targetStr) ? targetStr.Trim() : "";
            var kind = LaunchpadAppKind.Exe;
            if (obj[nameof(LaunchpadApp.Kind)] is JsonValue kv)
            {
                if (kv.TryGetValue<string>(out var kindStr))
                {
                    if (int.TryParse(kindStr, out _) || !Enum.TryParse<LaunchpadAppKind>(kindStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                        continue;
                    kind = parsed;
                }
                else if (kv.TryGetValue<int>(out var kindInt) && Enum.IsDefined(typeof(LaunchpadAppKind), kindInt))
                {
                    kind = (LaunchpadAppKind)kindInt;
                }
                else continue;
            }
            if (name.Length == 0 || !IsSafeTarget(target, kind)) continue;
            if (id.Length == 0) id = Guid.NewGuid().ToString("N")[..12];
            if (!seenIds.Add(id)) continue;

            string[]? expected = null;
            if (obj[nameof(LaunchpadApp.ExpectedProcesses)] is JsonArray procArr)
            {
                var procs = new List<string>();
                foreach (var p in procArr)
                    if (p is JsonValue pv && pv.TryGetValue<string>(out var ps) && NormalizeProcessName(ps) is { } norm)
                        procs.Add(norm);
                if (procs.Count > 0) expected = procs.ToArray();
            }

            list.Add(new LaunchpadApp(id, name, target, kind, expected));
        }
        return list;
    }

    /// True when the view's main content area has no docked tabs (0 tabs, or only popped-out floating
    /// windows such as a floating task email), or when the user explicitly toggled the Launchpad open.
    public static bool ShouldShowLaunchpad(bool hasView, bool hasDockedContent, bool userOpened = false) =>
        hasView && (!hasDockedContent || userOpened);
}

/// Snapshot of one pending Launchpad app launch awaiting its new top-level window.
public sealed record PendingAppLaunch<TView>(
    TView View,
    string Label,
    IReadOnlySet<string> ExpectedProcesses,
    bool IsWarm,
    long StartedAt,
    long DeadlineAt,
    HashSet<IntPtr> ExistingWindows,
    long Generation);

/// Pure, deterministic state machine for Launchpad's single in-flight pending app launch.
public sealed class LaunchpadLaunchRule<TView> where TView : class
{
    long _generation;
    public PendingAppLaunch<TView>? Pending { get; private set; }

    /// Attempts to arm a new pending launch. Returns false if another launch is still active (not expired).
    public bool TryStart(
        TView view,
        string label,
        IReadOnlySet<string> expectedProcesses,
        bool isRunning,
        IEnumerable<IntPtr> existingWindows,
        long nowMs,
        out PendingAppLaunch<TView> active)
    {
        if (Pending is { } existing && nowMs < existing.DeadlineAt)
        {
            active = existing;
            return false;
        }
        var deadline = nowMs + (isRunning ? LaunchpadRules.WarmDeadlineMs : LaunchpadRules.ColdDeadlineMs);
        var launch = new PendingAppLaunch<TView>(
            view,
            label,
            expectedProcesses,
            isRunning,
            nowMs,
            deadline,
            new HashSet<IntPtr>(existingWindows),
            ++_generation);
        Pending = launch;
        active = launch;
        return true;
    }

    /// True while a pending launch is waiting for a window of processName (so NoteCreated / NoteShownByOther yield to it).
    public bool MatchesProcess(string? processName, long nowMs)
    {
        if (Pending is not { } p || nowMs >= p.DeadlineAt) return false;
        var norm = LaunchpadRules.NormalizeProcessName(processName);
        return norm != null && p.ExpectedProcesses.Contains(norm);
    }

    /// True if hwnd is a brand-new, unattached window matching the active pending launch.
    public bool ShouldClaimWindow(IntPtr hwnd, string? processName, bool alreadyAttached, long nowMs)
    {
        if (hwnd == IntPtr.Zero || alreadyAttached) return false;
        if (Pending is not { } p || nowMs >= p.DeadlineAt) return false;
        if (p.ExistingWindows.Contains(hwnd)) return false;
        var norm = LaunchpadRules.NormalizeProcessName(processName);
        return norm != null && p.ExpectedProcesses.Contains(norm);
    }

    /// True if there is a pending launch whose deadline has passed.
    public bool IsExpired(long nowMs) => Pending is { } p && nowMs >= p.DeadlineAt;

    /// Clears the pending launch if its generation matches (or unconditionally when generation is null).
    public bool Cancel(long? generation = null)
    {
        if (Pending == null) return false;
        if (generation != null && Pending.Generation != generation.Value) return false;
        Pending = null;
        return true;
    }

    /// Clears the pending launch if it belongs to view (e.g. view deleted mid-launch).
    public bool CancelForView(TView view)
    {
        if (Pending == null || !ReferenceEquals(Pending.View, view)) return false;
        Pending = null;
        return true;
    }
}
