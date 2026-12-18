namespace FocusApp;

/// What a view window's ✕ / WM_CLOSE does when Focus is not quitting.
public enum MainCloseAction { Minimize, HideToTray }

/// Empty-state visual mode for the shared main window.
public enum EmptyStateKind { HasView, NoViews, AllPoppedOrParked }

/// Text and Overview button availability for the window's empty state.
public sealed record EmptyStateCopy(
    EmptyStateKind Kind,
    string Title,
    string Line,
    bool OverviewEnabled);

/// Pure rules for keeping Focus's main window reachable on the Windows taskbar.
public static class TaskbarRules
{
    /// The shared main window minimizes to the taskbar on close so Focus never disappears from the taskbar;
    /// popped-out view windows still hide to the tray while the main window (or other views) remain reachable.
    public static MainCloseAction CloseAction(bool shared) =>
        shared ? MainCloseAction.Minimize : MainCloseAction.HideToTray;

    /// An unbound main window may hide only when another Focus view window is currently visible on the taskbar;
    /// if hiding it would leave zero Focus windows on the taskbar, keep it visible/minimized instead.
    public static bool ShouldHideMainWhenUnbound(bool anyOtherVisibleHost) => anyOtherVisibleHost;

    /// Diagnostic source label for a window close: button click wins over the SC_CLOSE it posts.
    public static string CloseSource(bool fromButton, bool fromSysCommand) =>
        fromButton ? "close button" : fromSysCommand ? "SC_CLOSE" : "WM_CLOSE";

    /// Whether a WndProc message is a TaskbarCreated broadcast that this window should act on.
    public static bool ShouldHandleTaskbarCreated(int taskbarCreatedMsg, int msg, bool isVisible, IntPtr hwnd) =>
        taskbarCreatedMsg != 0 && msg == taskbarCreatedMsg && isVisible && hwnd != IntPtr.Zero;

    /// Whether a WndProc message is a TaskbarButtonCreated notification that this window should act on.
    public static bool ShouldHandleTaskbarButtonCreated(int taskbarButtonCreatedMsg, int msg, bool isVisible, IntPtr hwnd) =>
        taskbarButtonCreatedMsg != 0 && msg == taskbarButtonCreatedMsg && isVisible && hwnd != IntPtr.Zero;

    /// Picks a host window for an Undo toast when a closed view was not actively shown:
    /// requires a window that is visible AND not minimized (IsShown), else null so Undo falls back to the tray.
    public static T? PickUndoHost<T>(IEnumerable<T> candidates, Func<T, bool> isShown) where T : class
    {
        foreach (var candidate in candidates)
            if (isShown(candidate)) return candidate;
        return null;
    }

    /// Distinguishes an empty bound view, truly 0 views, and an unbound main window while other views are popped out or parked.
    public static EmptyStateCopy DescribeEmptyState(bool hasBoundView, int totalViews)
    {
        if (hasBoundView)
            return new(
                EmptyStateKind.HasView,
                "This view is empty",
                "Add a web tab or open window, or drag any window onto the drop strip.",
                OverviewEnabled: true);
        if (totalViews > 0)
            return new(
                EmptyStateKind.AllPoppedOrParked,
                "All views are popped out or parked",
                "Open Overview to pick a view, use the view menu above, or create a new view.",
                OverviewEnabled: true);
        return new(
            EmptyStateKind.NoViews,
            "No views yet",
            "Create a view to group your tabs, apps, and emails — or drag any window onto the drop strip.",
            OverviewEnabled: false);
    }

    public static string CloseTooltip(bool shared) =>
        shared ? "Minimize to taskbar (Quit from tray)" : "Hide popped-out view";

    public static string CloseHelpText(bool shared) =>
        shared
            ? "Minimizes Focus to the taskbar; quit Focus from the tray"
            : "Hides this popped-out view; reopen it from the tray or view menu";
}
