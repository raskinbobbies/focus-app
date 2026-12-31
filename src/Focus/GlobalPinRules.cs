namespace FocusApp;

public enum GlobalPinAction { Jump, GoBack }

/// Pure decision rules for global quick-jump pins ("Pin across all views").
public static class GlobalPinRules
{
    public const int MaxPins = 6;
    public const string CapTooltip = "Up to 6 tabs can be pinned across all views";

    public static bool? SaveFlag(bool pinned) => pinned ? true : null;

    public static bool LoadFlag(bool? saved) => saved == true;

    public static bool CanPin(int currentPinnedCount, bool alreadyPinned) =>
        alreadyPinned || currentPinnedCount < MaxPins;

    public static string PinMenuText(bool isPinned) =>
        isPinned ? "Unpin from all views" : "Pin across all views";

    public static GlobalPinAction ChooseClickAction(bool isActiveTabInShowingView, bool canGoBack, bool allowToggleBack = true) =>
        allowToggleBack && isActiveTabInShowingView && canGoBack ? GlobalPinAction.GoBack : GlobalPinAction.Jump;

    public const double PinSlotWidth = 30.0;

    /// How many global pins render directly in TopRow given the available width (DIPs) for pin slots;
    /// never wastes a slot on "+1", and collapses down to 0 direct pins + 1 "+N" button when space is tight.
    public static int VisiblePinCount(double availablePinWidth, int pinCount)
    {
        var count = Math.Clamp(pinCount, 0, MaxPins);
        if (count == 0) return 0;
        if (double.IsNaN(availablePinWidth) || double.IsInfinity(availablePinWidth)) return count;
        var maxSlots = Math.Max(1, (int)Math.Floor(Math.Max(0, availablePinWidth) / PinSlotWidth));
        return count <= maxSlots ? count : Math.Max(0, maxSlots - 1);
    }

    /// Shrinks EmailTabs.MaxWidth cleanly when tight widths (e.g. 980 DIPs with all optional chrome visible)
    /// leave less than the required reserve (30 DIPs with pins, 0 DIPs without pins), keeping TopSlot usable
    /// while EmailStrip stays horizontally scrollable.
    public static double EmailStripMaxWidth(double availablePinWidth, bool hasPins = true, double baseMaxWidth = 180, double minWidth = 64)
    {
        var unconstrained = Math.Max(180, baseMaxWidth);
        if (baseMaxWidth <= minWidth) return unconstrained;
        var required = hasPins ? PinSlotWidth : 0.0;
        if (double.IsNaN(availablePinWidth) || double.IsInfinity(availablePinWidth) || availablePinWidth >= required)
            return unconstrained;
        return Math.Clamp(baseMaxWidth - (required - availablePinWidth), minWidth, baseMaxWidth);
    }

    /// True only when a pinned tab is truly active/foreground right now (never a closed tab, never a docked tab
    /// covered by Launchpad, never a hidden popup, and matching TabHistory.Current when history has a current visit).
    public static bool IsPinActive(
        bool isShowingView,
        bool showingAll,
        bool hostShown,
        bool isClosedTab,
        bool isLaunchpadOpen,
        bool isPoppedOut,
        bool isPoppedVisible,
        bool isHostActiveTab,
        bool hasHistoryCurrent,
        bool matchesHistoryCurrent)
    {
        if (!isShowingView || showingAll || !hostShown || isClosedTab) return false;
        if (!isPoppedOut && isLaunchpadOpen) return false;
        if (isPoppedOut ? !isPoppedVisible : !isHostActiveTab) return false;
        return !hasHistoryCurrent || matchesHistoryCurrent;
    }

    /// Returns <paramref name="ordered"/> followed by any items in <paramref name="all"/> not already seen (e.g. popped-out emails).
    public static List<T> MergeOrdered<T>(IEnumerable<T> ordered, IEnumerable<T> all)
    {
        var list = new List<T>();
        var seen = new HashSet<T>();
        foreach (var item in ordered) if (seen.Add(item)) list.Add(item);
        foreach (var item in all) if (seen.Add(item)) list.Add(item);
        return list;
    }

    public static string Tooltip(string? tabTitle, string? viewName, bool willToggleBack)
    {
        var title = string.IsNullOrWhiteSpace(tabTitle) ? "(untitled)" : tabTitle.Trim();
        var view = string.IsNullOrWhiteSpace(viewName) ? null : viewName.Trim();
        var text = view != null ? $"{title} · {view}" : title;
        return willToggleBack ? $"{text} · Click again to go back" : text;
    }

    /// Trims excess pinned items beyond <paramref name="max"/> in order, returning how many were unpinned.
    public static int EnforceCap<T>(IEnumerable<T> items, Func<T, bool> isPinned, Action<T, bool> setPinned, int max = MaxPins)
    {
        var limit = Math.Max(0, max);
        var kept = 0;
        var trimmed = 0;
        foreach (var item in items)
        {
            if (!isPinned(item)) continue;
            if (kept < limit) kept++;
            else { setPinned(item, false); trimmed++; }
        }
        return trimmed;
    }
}
