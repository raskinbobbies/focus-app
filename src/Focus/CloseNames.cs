namespace FocusApp;

/// The words for taking a tab out of a view (owner, 2026-12-04). On an app tab "close" only ever means closing
/// the app's window; handing the window back to the desktop is always "Give back to desktop". Pure, so the tests
/// can check it.
public static class CloseNames
{
    public const string GiveBack = "Give back to desktop";
    public const string CloseWindow = "Close window";
    /// A greyed tab has no window open, so there is nothing to give back.
    public const string RemoveFromView = "Remove from view";
    public const string CloseTab = "Close tab";

    /// The tab menu's Delete item for count tabs, apps of them app windows: an app window goes back to the desktop,
    /// a web or greyed tab closes.
    public static string DeleteItem(int count, int apps) =>
        count == 1 ? (apps == 1 ? GiveBack : CloseTab)
        : apps == count ? $"Give back {count} tabs to desktop"
        : apps == 0 ? $"Close {count} tabs"
        : $"Give back or close {count} tabs";

    /// The Undo toast after "Hands off {exe}": the app is listed at once, Undo takes the entry off again.
    public static string HandsOffToast(string exe) => $"{exe} is now Hands off, so Focus never touches it.";
}
