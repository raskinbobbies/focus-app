using System.Globalization;

namespace FocusApp.Tasks;

/// Pure display, visibility, and timer formatting rules for the active task bar and floating pill chip (Step 2a-2).
/// No WPF dependency so Focus.Tests compiles this directly; ActiveTaskDisplay.Views.cs adds Workspace overloads.
public static partial class ActiveTaskDisplay
{
    /// The 4 exact wire snooze presets and their user-facing labels.
    public static readonly IReadOnlyList<(string Preset, string Label)> SnoozePresets =
    [
        ("15m", "15 minutes"),
        ("1h", "1 hour"),
        ("later-today", "Later today"),
        ("tomorrow", "Tomorrow morning"),
    ];

    /// Formats the remaining countdown for the active task:
    /// - null or Idle -> ""
    /// - Ended -> "00:00"
    /// - Running -> remaining clamped >= 0, ceiling to whole seconds so "00:01" does not jump early;
    ///   "mm:ss" when under 1 hour, "h:mm:ss" when 1 hour or more.
    public static string FormatRemaining(ActiveTaskSnapshot? active, DateTimeOffset nowUtc)
    {
        if (active == null || active.Mode == ActiveTaskMode.Idle) return "";
        if (active.Mode == ActiveTaskMode.Ended) return "00:00";
        var remaining = active.EndsAtUtc is { } end ? end - nowUtc : TimeSpan.Zero;
        if (remaining <= TimeSpan.Zero) return "00:00";
        var totalSeconds = (long)Math.Ceiling(remaining.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:D2}:{seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:D2}:{seconds:D2}");
    }

    /// True when the slim Task bar should show in a view with the given linked task IDs.
    public static bool ShowBarInView(ActiveTaskSnapshot? active, IReadOnlyCollection<string>? linkedTasks) =>
        ShowPillChip(active) && linkedTasks != null && linkedTasks.Contains(active!.TaskId, StringComparer.OrdinalIgnoreCase);

    /// True when the floating pill should show the compact timer chip.
    public static bool ShowPillChip(ActiveTaskSnapshot? active) =>
        active is { Mode: ActiveTaskMode.Running or ActiveTaskMode.Ended };

    /// Hover tooltip for the inline TopRow timer badge: status + task title, plus optional next-step note.
    public static string FormatBadgeTooltip(ActiveTaskSnapshot active)
    {
        var status = active.Mode == ActiveTaskMode.Ended ? "Time's up" : "Time left";
        var header = string.IsNullOrWhiteSpace(active.Title) ? status : $"{status}: {active.Title}";
        return string.IsNullOrWhiteSpace(active.NextStep)
            ? header
            : $"{header}\nNext: {active.NextStep}";
    }
}
