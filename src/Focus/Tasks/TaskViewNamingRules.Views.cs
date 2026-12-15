namespace FocusApp.Tasks;

/// Workspace overload for TaskViewNamingRules (app only: Workspace and TabBase need WPF).
public static partial class TaskViewNamingRules
{
    /// Collects privacy-safe tab titles from ws (never reads WebTab.Url or ClosedTab.Path).
    public static string? FromView(Workspace ws)
    {
        var titles = new List<string?>(ws.Tabs.Count);
        foreach (var tab in ws.Tabs)
        {
            var title = tab switch
            {
                WebTab web => TaskCreateRules.FromWeb(web.Title).Title,
                WindowTab w => TaskProtocol.CleanTitle(w.Title),
                ClosedTab c => TaskProtocol.CleanTitle(c.Title),
                _ => TaskProtocol.CleanTitle(tab.Title),
            };
            titles.Add(title);
        }
        return CollectTitles(titles);
    }
}
