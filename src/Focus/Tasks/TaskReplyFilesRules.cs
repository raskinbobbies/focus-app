using System.IO;

namespace FocusApp.Tasks;

/// Attachment readiness of an open Office document in the active Task view.
public enum ReplyFileState { Ready, Unsaved, Unverified, CloudOnly, NetworkFile, NeverSaved, Unreadable }

/// Classified open Office file shown in the "Reply with files" popover.
public sealed record ReplyFileItem(
    string DisplayName,
    string? LocalPath,
    string? SourcePathOrUrl,
    ReplyFileState State,
    string? StatusNote,
    bool CanAttach,
    bool DefaultChecked);

/// Pure classification and user-facing message rules for Focus → Task "Reply with files…".
/// No WPF dependency so Focus.Tests compiles this directly.
public static class TaskReplyFilesRules
{
    public const string UnsavedBadge = "Unsaved changes — press Ctrl+S first";
    public const string UnverifiedBadge = "Couldn't verify saved state";
    public const string CloudOnlyBadge = "Cloud-only — download/save locally to attach";
    public const string NetworkFileBadge = "Network file — save locally to attach";
    public const string NeverSavedBadge = "Not saved yet — save first";
    public const string UnreadableBadge = "Couldn't read file — finish editing or retry";

    public static string? StatusBadge(ReplyFileState state) => state switch
    {
        ReplyFileState.Unsaved => UnsavedBadge,
        ReplyFileState.Unverified => UnverifiedBadge,
        ReplyFileState.CloudOnly => CloudOnlyBadge,
        ReplyFileState.NetworkFile => NetworkFileBadge,
        ReplyFileState.NeverSaved => NeverSavedBadge,
        ReplyFileState.Unreadable => UnreadableBadge,
        _ => null,
    };

    /// Normalizes Office COM's Saved flag (bool for Excel/Word, MsoTriState int -1/0 for PowerPoint).
    public static bool? ParseOfficeSavedFlag(object? raw) => raw switch
    {
        bool b => b,
        int i => i != 0,
        short s => s != 0,
        long l => l != 0,
        Enum e => Convert.ToInt32(e) != 0,
        _ => null,
    };

    /// True when path is a UNC/network, device/extended-length (\\?\ or \\.\), or file:// path that cannot be
    /// attached directly over Focus → Task's strict drive-letter local path contract.
    public static bool IsNetworkPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Trim();
        return p.StartsWith(@"\\", StringComparison.Ordinal)
            || p.StartsWith("//", StringComparison.Ordinal)
            || p.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            || (Uri.TryCreate(p, UriKind.Absolute, out var u) && u.IsUnc);
    }

    /// Effective path/URL to resolve on disk: COM's explicit answer wins (including "" for never-saved);
    /// when COM returned null (busy/unreadable), falls back to cachedFilePath if non-empty.
    public static string? EffectivePath(string? comPath, string? cachedFilePath) =>
        comPath ?? (string.IsNullOrWhiteSpace(cachedFilePath) ? null : cachedFilePath.Trim());

    /// Classifies an open Office document from its COM path/URL (null = COM unreadable, "" = never saved),
    /// Saved flag, resolved local file path, window title fallback, and optional cached tab.FilePath.
    public static ReplyFileItem Classify(
        string? comPath,
        bool? saved,
        string? resolvedLocalPath,
        string? fallbackTitle = null,
        string? cachedFilePath = null)
    {
        // COM explicitly reported an empty path -> never saved.
        if (comPath != null && string.IsNullOrWhiteSpace(comPath))
        {
            return new ReplyFileItem(
                DisplayNameOf(null, fallbackTitle),
                LocalPath: null,
                SourcePathOrUrl: null,
                State: ReplyFileState.NeverSaved,
                StatusNote: NeverSavedBadge,
                CanAttach: false,
                DefaultChecked: false);
        }

        var rawEffective = EffectivePath(comPath, cachedFilePath);
        var source = string.IsNullOrWhiteSpace(rawEffective) ? null : rawEffective.Trim();

        // COM couldn't answer and there is no cached FilePath -> unreadable (busy / cell edit / modal).
        if (source == null)
        {
            return new ReplyFileItem(
                DisplayNameOf(null, fallbackTitle),
                LocalPath: null,
                SourcePathOrUrl: null,
                State: ReplyFileState.Unreadable,
                StatusNote: UnreadableBadge,
                CanAttach: false,
                DefaultChecked: false);
        }

        // UNC, \\?\, or file:// paths are non-attachable network/non-local files.
        if (IsNetworkPath(source))
        {
            return new ReplyFileItem(
                DisplayNameOf(source, fallbackTitle),
                LocalPath: null,
                SourcePathOrUrl: source,
                State: ReplyFileState.NetworkFile,
                StatusNote: NetworkFileBadge,
                CanAttach: false,
                DefaultChecked: false);
        }

        var local = string.IsNullOrWhiteSpace(resolvedLocalPath) ? null : resolvedLocalPath.Trim();
        if (local != null && !TaskProtocol.IsValidRootedLocalPath(local))
            local = null;

        if (local == null)
        {
            return new ReplyFileItem(
                DisplayNameOf(source, fallbackTitle),
                LocalPath: null,
                SourcePathOrUrl: source,
                State: ReplyFileState.CloudOnly,
                StatusNote: CloudOnlyBadge,
                CanAttach: false,
                DefaultChecked: false);
        }

        if (saved == false)
        {
            return new ReplyFileItem(
                DisplayNameOf(local, fallbackTitle),
                LocalPath: local,
                SourcePathOrUrl: source,
                State: ReplyFileState.Unsaved,
                StatusNote: UnsavedBadge,
                CanAttach: true,
                DefaultChecked: false);
        }

        if (saved == null)
        {
            return new ReplyFileItem(
                DisplayNameOf(local, fallbackTitle),
                LocalPath: local,
                SourcePathOrUrl: source,
                State: ReplyFileState.Unverified,
                StatusNote: UnverifiedBadge,
                CanAttach: true,
                DefaultChecked: false);
        }

        return new ReplyFileItem(
            DisplayNameOf(local, fallbackTitle),
            LocalPath: local,
            SourcePathOrUrl: source,
            State: ReplyFileState.Ready,
            StatusNote: null,
            CanAttach: true,
            DefaultChecked: true);
    }

    static int DedupCautionRank(ReplyFileState state) => state switch
    {
        ReplyFileState.Unsaved => 2,
        ReplyFileState.Unverified => 1,
        ReplyFileState.Ready => 0,
        _ => -1,
    };

    /// Deduplicates items pointing to the same local file (case-insensitive), preferring more cautious states
    /// (Unsaved > Unverified > Ready) if multiple windows show the same document, and caps pre-checked items at MaxReplyFiles.
    public static List<ReplyFileItem> PrepareList(IEnumerable<ReplyFileItem> items)
    {
        var result = new List<ReplyFileItem>();
        var byLocal = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.LocalPath is { Length: > 0 } local)
            {
                if (byLocal.TryGetValue(local, out var existingIndex))
                {
                    if (DedupCautionRank(item.State) > DedupCautionRank(result[existingIndex].State))
                        result[existingIndex] = item;
                    continue;
                }
                byLocal[local] = result.Count;
            }
            result.Add(item);
        }

        var checkedCount = 0;
        for (var i = 0; i < result.Count; i++)
        {
            if (!result[i].DefaultChecked) continue;
            checkedCount++;
            if (checkedCount > TaskProtocol.MaxReplyFiles)
                result[i] = result[i] with { DefaultChecked = false };
        }
        return result;
    }

    /// True when an open "Reply with files" popover should stay open across a TaskBar refresh
    /// (e.g., Running → Ended timer transition for the same view and active task).
    public static bool ShouldKeepPopoverOpen(
        bool windowVisible,
        bool showBar,
        Guid? popoverWorkspaceId,
        Guid? currentWorkspaceId,
        string? popoverTaskId,
        string? activeTaskId) =>
        windowVisible
        && showBar
        && popoverWorkspaceId != null
        && popoverWorkspaceId == currentWorkspaceId
        && !string.IsNullOrWhiteSpace(popoverTaskId)
        && string.Equals(popoverTaskId, activeTaskId, StringComparison.OrdinalIgnoreCase);

    /// Extracts a clean display filename from a local path, https/file URL, or window title fallback.
    public static string DisplayNameOf(string? pathOrUrl, string? fallbackTitle = null)
    {
        if (!string.IsNullOrWhiteSpace(pathOrUrl))
        {
            var trimmed = pathOrUrl.Trim();
            if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var uri = new Uri(trimmed);
                    var seg = uri.Segments.Length > 0 ? Uri.UnescapeDataString(uri.Segments[^1]).Trim('/') : "";
                    if (seg.Length > 0) return seg;
                }
                catch (UriFormatException) { }
            }
            else
            {
                try
                {
                    var name = Path.GetFileName(trimmed);
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
                catch (ArgumentException) { }
            }
        }
        return !string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle.Trim() : "Untitled document";
    }

    /// Quiet toast shown on ViewWindow after Task opens the Outlook reply draft.
    public static string SuccessToast(bool replyAll, int attachedCount)
    {
        var kind = replyAll ? "Reply all" : "Reply";
        return attachedCount switch
        {
            <= 0 => $"Opened {kind} draft.",
            1 => $"Opened {kind} draft with 1 file.",
            _ => $"Opened {kind} draft with {attachedCount} files.",
        };
    }

    /// Concise user-facing inline error message for a failed Focus → Task reply-with-attachments call.
    /// Returns null when the call succeeded.
    public static string? ErrorMessage(TaskCallResult result) => result.Status switch
    {
        TaskCallStatus.Ok => null,
        TaskCallStatus.NotRunning => result.Error == "quitting"
            ? "Task is closing — try again once it's open."
            : "Task isn't running.",
        TaskCallStatus.NoAnswer => "Task didn't answer in time.",
        TaskCallStatus.VersionMismatch => "Update Task or Focus to use Reply with files.",
        TaskCallStatus.Failed => result.Error switch
        {
            "no-mail" => "This task isn't linked to an email.",
            "outlook-not-running" => "Open Outlook first to create a reply draft.",
            "mail-not-found" => "Couldn't find this task's email in Outlook.",
            "not-found" => "This task is no longer in Task.",
            "no-files" => "Selected files couldn't be found on disk.",
            "too-large" => "Too many or too-long file paths — pick fewer",
            "bad-request" => "Couldn't attach those files. Try refreshing and picking again.",
            "unsupported" => "Update Task to use Reply with files.",
            "disabled" => "Turn on Task integration in Settings to reply with files.",
            "unavailable" => "Outlook couldn't create the reply draft right now.",
            "quitting" => "Task is closing — try again once it's open.",
            _ => "Couldn't open the reply draft.",
        },
        _ => "Couldn't open the reply draft.",
    };
}
