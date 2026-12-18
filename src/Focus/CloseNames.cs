namespace FocusApp;

/// The words for taking a tab out of a view (owner, 2026-12-04). On an app tab "close" only ever means closing
/// the app's window; handing the window back to the desktop is always "Give back to desktop". Pure, so the tests
/// can check it.
public static class CloseNames
{
    public const string GiveBack = "Give back to desktop";
    public const string CloseWindow = "Close window";
    public const string CloseViewAndWindows = "Close view and windows";
    /// A greyed tab has no window open, so there is nothing to give back.
    public const string RemoveFromView = "Remove from view";
    public const string CloseTab = "Close tab";

    /// The tab menu's Delete item for count tabs, apps of them app windows, closed of them greyed (not open):
    /// an app window goes back to the desktop, a single greyed tab removes from view, a web tab closes.
    public static string DeleteItem(int count, int apps, int closed = 0) =>
        count == 1 ? (apps == 1 ? GiveBack : closed == 1 ? RemoveFromView : CloseTab)
        : apps == count ? $"Give back {count} tabs to desktop"
        : apps == 0 ? $"Close {count} tabs"
        : $"Give back or close {count} tabs";

    /// The Undo toast after "Hands off {exe}": the app is listed at once, Undo takes the entry off again.
    public static string HandsOffToast(string exe) => $"{exe} is now Hands off, so Focus never touches it.";
}

/// Pure rules for "Close view and windows": show only for unparked views that hold at least one open closable
/// window, never run while quitting/releasing, parked, or when no views exist, require the view to stay active
/// and visible on its host across the sequential loop, and close the view only once every closable window has
/// actually closed (waiting up to PerWindowWaitMs per window sequentially so Office COM timeouts can finish).
public static class CloseViewWindowsRule
{
    public const int PollIntervalMs = 100;
    public const int PerWindowWaitMs = 6000;

    public static bool ShowMenuItem(bool hasClosableWindows, bool parked = false) =>
        !parked && hasClosableWindows;

    public static bool CanRun(bool quitting, bool releasing, bool viewExists, int viewCount, bool parked = false) =>
        !quitting && !releasing && viewExists && viewCount >= 1 && !parked;

    public static bool ShouldContinue(bool quitting, bool releasing, bool viewExists, int viewCount, bool parked, bool activeVisibleOnHost) =>
        CanRun(quitting, releasing, viewExists, viewCount, parked) && activeVisibleOnHost;

    public static bool ShouldFinishCloseView(bool quitting, bool releasing, bool viewExists, int viewCount, int remainingClosableWindows, bool parked = false) =>
        CanRun(quitting, releasing, viewExists, viewCount, parked) && remainingClosableWindows == 0;

    public static string StayedOpenToast(string viewName) =>
        $"“{viewName}” stayed open — finish closing its open window(s) first.";
}
