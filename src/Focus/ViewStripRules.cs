namespace FocusApp;

public enum PeekWatchAction { Keep, StartClose, HideNow }

/// Pure rules for inline compact [● Name] view pills in TopRow and their hover tab peek.
public static class ViewStripRules
{
    public const int HoverOpenMs = 250;
    public const int HoverCloseMs = 220;
    public const int HoverWatchMs = 250;
    // ViewPillsArea margins (12) + left dividers (9 + 7) + Back (30) + Search (32) + Add (34) + Launchpad (32)
    // + ChromeCluster incl. divider (75) + Caption (138) + window frame (16) = 385 DIPs.
    public const double BaseChromeWidth = 385;
    public const double MinTopSlotWidth = 220;
    public const double MenuPillReserve = 52;
    public const double ShowingAllMenuReserve = 96;
    public const double PillSlotWidth = 115;

    /// Computes how many inline view pills fit without starving TopSlot, given window width,
    /// window-level optional chrome width (task badge/actions, update pill), and ShowingAll state. Clamped to [1, 5].
    public static int MaxInlinePills(double windowWidth, double extraChromeWidth = 0, bool showingAll = false)
    {
        if (double.IsNaN(windowWidth) || windowWidth <= 0) return 3;
        var menuReserve = showingAll ? ShowingAllMenuReserve : MenuPillReserve;
        var budget = windowWidth - BaseChromeWidth - MinTopSlotWidth - menuReserve - Math.Max(0, extraChromeWidth);
        return Math.Clamp((int)Math.Floor(budget / PillSlotWidth), 1, 5);
    }

    /// Picks up to MaxInlinePills(windowWidth, extraChromeWidth, showingAll) views to show inline in TopRow,
    /// always keeping activeView visible (unless showingAll is true) so the user can see and rename it.
    public static (List<T> Visible, int OverflowCount) SelectVisibleViews<T>(
        double windowWidth,
        IReadOnlyList<T> views,
        T? activeView,
        bool showingAll = false,
        double extraChromeWidth = 0) where T : class
    {
        if (views.Count == 0) return ([], 0);
        var max = MaxInlinePills(windowWidth, extraChromeWidth, showingAll);
        if (views.Count <= max) return ([.. views], 0);

        var activeIdx = -1;
        if (activeView != null && !showingAll)
        {
            for (var i = 0; i < views.Count; i++)
                if (ReferenceEquals(views[i], activeView)) { activeIdx = i; break; }
        }

        var visible = new List<T>(max);
        if (activeIdx >= max)
        {
            for (var i = 0; i < max - 1; i++) visible.Add(views[i]);
            visible.Add(views[activeIdx]);
        }
        else
        {
            for (var i = 0; i < max; i++) visible.Add(views[i]);
        }
        return (visible, views.Count - max);
    }

    public static string OverflowLabel(bool showingAll, int viewCount, int overflowCount) =>
        showingAll ? "Not focused"
        : viewCount == 0 ? "No views"
        : overflowCount > 0 ? $"+{overflowCount}"
        : "";

    /// Only allow double-click inline rename when Click 1 already pressed the same active pill.
    public static bool ShouldBeginActivePillRename<T>(
        int clickCount,
        T? activeView,
        T? clickedView,
        T? firstPressView,
        bool showingAll) where T : class =>
        clickCount == 2 && !showingAll && activeView != null
        && ReferenceEquals(clickedView, activeView)
        && ReferenceEquals(firstPressView, activeView);

    public static bool ShouldOpenPeek(
        bool stripVisible,
        bool tabDragActive,
        bool menuOpen,
        bool pillExposedUnderCursor = true,
        bool overviewOpen = false,
        bool switcherOpen = false) =>
        stripVisible && !tabDragActive && !menuOpen && pillExposedUnderCursor && !overviewOpen && !switcherOpen;

    public static bool ShouldKeepPeekOpen(
        bool stripVisible,
        bool draggingTab,
        bool menuOpen,
        bool overviewOpen = false,
        bool switcherOpen = false) =>
        stripVisible && !draggingTab && !menuOpen && !overviewOpen && !switcherOpen;

    public static PeekWatchAction DecidePeekWatch(bool canStayOpen, bool cursorExposed, bool cursorInBounds) =>
        !canStayOpen || (cursorInBounds && !cursorExposed) ? PeekWatchAction.HideNow
        : cursorExposed ? PeekWatchAction.Keep
        : PeekWatchAction.StartClose;

    public static bool CanMiddleClickClose(int viewCount) => viewCount >= 1;

    public static T? ResolveDropTarget<T>(T? currentView, T? hoveredView) where T : class =>
        hoveredView != null && !ReferenceEquals(hoveredView, currentView) ? hoveredView : null;

    public static bool CanDropTabs<T>(T? currentView, T? targetView, int movingTabCount) where T : class =>
        movingTabCount > 0 && ResolveDropTarget(currentView, targetView) != null;

    public static string AccessibleHelp(string viewName, int tabCount, bool parked) => parked
        ? $"{viewName} (parked). Click to resume, hover to peek tabs, middle-click to close."
        : $"{viewName} ({(tabCount == 1 ? "1 tab" : $"{tabCount} tabs")}). Click to switch, hover to peek tabs, middle-click to close.";
}
