namespace FocusApp.Tasks;

/// Pure rules for task-to-view links, save/restore filtering, auto-close suppression, and neutral Outlook
/// category naming (Focus + Task step 1). No WPF dependency so Focus.Tests compiles this directly;
/// TaskLinks.Views.cs adds the Workspace overloads.
public static partial class TaskLinks
{
    public const int MaxLinksPerView = 50;

    /// Validates a task id (32 ASCII hex digits, no whitespace) and returns it in lowercase; null if invalid.
    public static string? NormalizeId(string? id) =>
        id is { Length: 32 } && id.All(char.IsAsciiHexDigit) ? id.ToLowerInvariant() : null;

    /// Moves taskId off any other view's list (one task, one view), adds it to target if absent,
    /// and enforces MaxLinksPerView (dropping the oldest entries first). False if taskId is invalid.
    public static bool Link(IEnumerable<List<string>> views, List<string> target, string taskId)
    {
        if (NormalizeId(taskId) is not { } id) return false;
        foreach (var list in views)
            if (!ReferenceEquals(list, target))
                list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        var existing = target.FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (existing < 0) target.Add(id);
        else target[existing] = id;
        TrimToCap(target);
        return true;
    }

    public static void ForgetAll(List<string> links) => links.Clear();

    /// Removes taskId from whichever view holds it (normalizing taskId) and returns that view, or null if absent.
    public static T? Unlink<T>(IEnumerable<T> views, Func<T, List<string>> linksOf, string taskId)
        where T : class
    {
        if (NormalizeId(taskId) is not { } id) return null;
        T? found = null;
        foreach (var view in views)
            if (linksOf(view).RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)) > 0)
                found ??= view;
        return found;
    }

    /// True only when the view has no remaining linked tasks, at least 2 views exist, and no quiet/full-screen app is in front.
    public static bool ShouldOfferTidyUp(int remainingLinkedTasks, int totalViews, bool quietInFront) =>
        remainingLinkedTasks == 0 && totalViews >= 2 && !quietInFront;

    /// Cleans invalid ids, removes duplicates across all views (first view wins), and caps each view at MaxLinksPerView.
    public static void Deduplicate(IEnumerable<List<string>> views)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in views)
        {
            var local = new HashSet<string>(StringComparer.Ordinal);
            var clean = new List<string>(list.Count);
            foreach (var raw in list)
                if (NormalizeId(raw) is { } id && !seen.Contains(id) && local.Add(id))
                    clean.Add(id);
            TrimToCap(clean);
            foreach (var id in clean) seen.Add(id);
            list.Clear();
            list.AddRange(clean);
        }
    }

    /// Filters saved task ids for Undo restore: drops invalid ids, duplicates, and any id already held by
    /// a view in currentViews, and caps the result at MaxLinksPerView.
    public static List<string> FilterForRestore(IEnumerable<IReadOnlyList<string>> currentViews, IEnumerable<string>? savedIds)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in currentViews)
            foreach (var raw in list)
                if (NormalizeId(raw) is { } id) held.Add(id);
        var kept = new List<string>();
        if (savedIds != null)
            foreach (var raw in savedIds)
                if (NormalizeId(raw) is { } id && held.Add(id))
                    kept.Add(id);
        TrimToCap(kept);
        return kept;
    }

    /// Neutral Outlook category name while the view still carries its task-derived name, so a task's title
    /// never reaches the mail server unless the user chooses that name themselves.
    public static string CategoryNameOf(Guid viewId, string name, bool namedFromTask) =>
        namedFromTask ? $"Task {viewId.ToString("N")[..8]}" : name;

    /// Save helpers: omitted (null) for non-task views so workspaces.json stays unchanged.
    public static List<string>? LinksForSave(IReadOnlyList<string> links) => links.Count > 0 ? [.. links] : null;
    public static bool? NamedFromTaskForSave(bool namedFromTask) => namedFromTask ? true : null;

    /// A view linked to a task is never auto-closed when its last tab leaves (including when Outlook quits).
    public static bool CanAutoClose(int tabCount, int viewCount, int linkedTaskCount) =>
        tabCount == 0 && viewCount >= 2 && linkedTaskCount == 0;

    /// A late-read merge never discards the default view if it has a linked task.
    public static bool IsUntouchedDefault(bool isDefaultView, string name, int tabCount, int linkedTaskCount) =>
        isDefaultView && name == "General" && tabCount == 0 && linkedTaskCount == 0;

    /// Finds the first view whose live or greyed email tabs contain mailEntryId (case-insensitive).
    public static T? FindViewWithMail<T>(IEnumerable<T> views, Func<T, IEnumerable<string?>> mailEntryIds, string? mailEntryId)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(mailEntryId)) return null;
        foreach (var view in views)
            foreach (var id in mailEntryIds(view))
                if (string.Equals(id, mailEntryId, StringComparison.OrdinalIgnoreCase))
                    return view;
        return null;
    }

    static void TrimToCap(List<string> list)
    {
        if (list.Count > MaxLinksPerView)
            list.RemoveRange(0, list.Count - MaxLinksPerView);
    }
}
