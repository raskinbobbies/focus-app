namespace FocusApp.Tasks;

/// Workspace overloads for TaskLinks (app only: Workspace needs WPF).
public static partial class TaskLinks
{
    public static bool Link(IEnumerable<Workspace> views, Workspace target, string taskId) =>
        Link(views.Select(v => v.LinkedTasks), target.LinkedTasks, taskId);

    public static void ForgetAll(Workspace ws) => ForgetAll(ws.LinkedTasks);

    public static Workspace? Unlink(IEnumerable<Workspace> views, string taskId) =>
        Unlink(views, static v => v.LinkedTasks, taskId);

    public static void Deduplicate(IEnumerable<Workspace> views) =>
        Deduplicate(views.Select(v => v.LinkedTasks));

    public static List<string> FilterForRestore(IEnumerable<Workspace> currentViews, IEnumerable<string> savedIds) =>
        FilterForRestore(currentViews.Select(v => (IReadOnlyList<string>)v.LinkedTasks), savedIds);

    public static string CategoryNameOf(Workspace ws) => CategoryNameOf(ws.Id, ws.Name, ws.NamedFromTask);

    /// Returns the first view containing a live or greyed email tab matching mailEntryId, or null.
    public static Workspace? FindViewWithMail(IEnumerable<Workspace> views, string? mailEntryId) =>
        FindViewWithMail(views, MailEntryIdsOf, mailEntryId);

    static IEnumerable<string?> MailEntryIdsOf(Workspace ws)
    {
        foreach (var tab in ws.Tabs)
            if (tab is WindowTab wt) yield return wt.MailEntryId;
            else if (tab is ClosedTab ct) yield return ct.EntryId;
    }
}
