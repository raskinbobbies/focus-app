namespace FocusApp.Tasks;

/// Workspace overload for TaskMailRules (app only: Workspace, WindowTab and ClosedTab need WPF).
public static partial class TaskMailRules
{
    public static ExistingMailTab<Workspace, WindowTab, ClosedTab> FindExistingMailTab(
        IEnumerable<Workspace> views,
        Workspace target,
        string? entryId) =>
        FindExistingMailTab(
            views,
            target,
            entryId,
            v => v.Tabs.OfType<WindowTab>(),
            t => t.MailEntryId,
            t => !t.Released && Native.IsWindow(t.Hwnd),
            v => v.Tabs.OfType<ClosedTab>(),
            t => t.EntryId);
}
