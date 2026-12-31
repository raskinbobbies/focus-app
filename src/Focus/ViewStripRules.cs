namespace FocusApp;

/// Pure rules for the compact always-visible view strip above TopRow and its hover tab peek.
public static class ViewStripRules
{
    public const int MaxPreviewIcons = 4;
    public const int HoverOpenMs = 250;
    public const int HoverCloseMs = 220;

    public static bool ShouldShow(bool settingOn, int viewCount) => settingOn && viewCount >= 2;
    public sealed record IconPreview<T>(IReadOnlyList<T> Items, int Overflow);

    public static IconPreview<T> SliceIcons<T>(IReadOnlyList<T> tabs, int max = MaxPreviewIcons)
    {
        if (tabs.Count == 0 || max <= 0) return new([], Math.Max(0, tabs.Count));
        if (tabs.Count <= max) return new(tabs, 0);
        var slice = new T[max];
        for (var i = 0; i < max; i++) slice[i] = tabs[i];
        return new(slice, tabs.Count - max);
    }

    public static string OverflowText(int overflow) => overflow > 0 ? $"+{overflow}" : "";
    public static bool ShouldOpenPeek(
        bool stripVisible,
        bool tabDragActive,
        bool menuOpen,
        bool ownsForeground = true,
        bool overviewOpen = false,
        bool switcherOpen = false) =>
        stripVisible && !tabDragActive && !menuOpen && ownsForeground && !overviewOpen && !switcherOpen;
    public static bool CanMiddleClickClose(int viewCount) => viewCount >= 1;
    public static T? ResolveDropTarget<T>(T? currentView, T? hoveredView) where T : class =>
        hoveredView != null && !ReferenceEquals(hoveredView, currentView) ? hoveredView : null;
    public static bool CanDropTabs<T>(T? currentView, T? targetView, int movingTabCount) where T : class =>
        movingTabCount > 0 && ResolveDropTarget(currentView, targetView) != null;
    public static string AccessibleHelp(string viewName, int tabCount, bool parked) => parked
        ? $"{viewName} (parked). Click to resume, hover to peek tabs, middle-click to close."
        : $"{viewName} ({(tabCount == 1 ? "1 tab" : $"{tabCount} tabs")}). Click to switch, hover to peek tabs, middle-click to close.";
}
