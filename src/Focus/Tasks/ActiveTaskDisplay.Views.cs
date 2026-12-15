namespace FocusApp.Tasks;

/// Workspace overloads for ActiveTaskDisplay (app only: Workspace needs WPF).
public static partial class ActiveTaskDisplay
{
    public static bool ShowBarInView(ActiveTaskSnapshot? active, Workspace? view) =>
        ShowBarInView(active, view?.LinkedTasks);

    /// Returns the first view linked to active.TaskId, or null when idle or unlinked.
    public static Workspace? FindLinkedView(ActiveTaskSnapshot? active, IEnumerable<Workspace> views) =>
        ShowPillChip(active)
            ? views.FirstOrDefault(v => v.LinkedTasks.Contains(active!.TaskId, StringComparer.OrdinalIgnoreCase))
            : null;
}
