namespace FocusApp.Tasks;

/// Where a task's email already lives among Focus's tabs (Focus + Task step 1, S4).
public enum ExistingMailKind
{
    None,
    InTarget,
    InOtherView,
    ClosedInTarget,
    ClosedInOtherView,
}

/// Discriminated lookup result for an existing live or greyed email tab across views.
public readonly record struct ExistingMailTab<TView, TLive, TClosed>(
    ExistingMailKind Kind,
    TView? View = default,
    TLive? LiveTab = default,
    TClosed? ClosedTab = default)
    where TView : class
    where TLive : class
    where TClosed : class;

/// Pure rules for opening a task's linked email (Focus + Task step 1, S1 & S4).
/// No WPF/COM dependency so Focus.Tests compiles this directly; TaskMailRules.Views.cs adds the Workspace overload.
public static partial class TaskMailRules
{
    /// How many times a just-opened Outlook inspector is polled for its title (~2.15 s in all).
    public const int TitlePollAttempts = 30;

    /// The wait before title poll number attempt (0-based): quick at first so Focus attaches the inspector as soon as
    /// Outlook titles it, then slower. 10 x 15 ms + 20 x 100 ms = 2150 ms, the old 20 x 100 ms plus a little.
    public static int TitlePollDelayMs(int attempt) => attempt < 10 ? 15 : 100;

    /// Searches all views for an existing live or greyed email tab matching entryId (case-insensitive).
    /// Live tabs take precedence over greyed tabs, and target takes precedence over other views within each tier.
    public static ExistingMailTab<TView, TLive, TClosed> FindExistingMailTab<TView, TLive, TClosed>(
        IEnumerable<TView> views,
        TView target,
        string? entryId,
        Func<TView, IEnumerable<TLive>> liveTabs,
        Func<TLive, string?> liveEntryId,
        Func<TLive, bool> isLive,
        Func<TView, IEnumerable<TClosed>> closedTabs,
        Func<TClosed, string?> closedEntryId)
        where TView : class
        where TLive : class
        where TClosed : class
    {
        if (string.IsNullOrWhiteSpace(entryId)) return default;

        (TView? View, TLive? Tab) otherLive = default;
        TClosed? targetClosed = null;
        (TView? View, TClosed? Tab) otherClosed = default;

        foreach (var view in views)
        {
            var isTarget = ReferenceEquals(view, target);
            foreach (var tab in liveTabs(view))
            {
                if (!isLive(tab) || !string.Equals(liveEntryId(tab), entryId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (isTarget) return new(ExistingMailKind.InTarget, view, LiveTab: tab);
                if (otherLive.View == null) otherLive = (view, tab);
            }
            foreach (var tab in closedTabs(view))
            {
                if (!string.Equals(closedEntryId(tab), entryId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (isTarget) targetClosed ??= tab;
                else if (otherClosed.View == null) otherClosed = (view, tab);
            }
        }

        if (otherLive.View != null) return new(ExistingMailKind.InOtherView, otherLive.View, LiveTab: otherLive.Tab);
        if (targetClosed != null) return new(ExistingMailKind.ClosedInTarget, target, ClosedTab: targetClosed);
        if (otherClosed.View != null) return new(ExistingMailKind.ClosedInOtherView, otherClosed.View, ClosedTab: otherClosed.Tab);
        return default;
    }

    /// S1: if a Hands-off / full-screen app came to the front OR the user left the target view during
    /// the slow Outlook COM call, the opened email must join quietly instead of stealing focus.
    public static bool ShouldJoinQuietly(bool quietInFront, bool targetStillShowing) =>
        quietInFront || !targetStillShowing;
}
