using System.Globalization;
using System.Text;

namespace FocusApp.Tasks;

/// Pure title-gathering, eligibility, sanitization, and toast rules for local AI view naming (Step 3).
/// No WPF dependency so Focus.Tests compiles this directly; TaskViewNamingRules.Views.cs adds Workspace overloads.
public static partial class TaskViewNamingRules
{
    public const int MaxTitleCount = 8;

    static readonly char[] QuoteChars = ['"', '\'', '\u201C', '\u201D'];

    /// True for Focus's default generic view names ("View N" with positive N, or "New view").
    public static bool IsGenericViewName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        if (trimmed.Equals("New view", StringComparison.OrdinalIgnoreCase)) return true;
        if (!trimmed.StartsWith("View ", StringComparison.Ordinal)) return false;
        var rest = trimmed.AsSpan(5);
        if (rest.IsEmpty || rest[0] == '0') return false;
        foreach (var c in rest)
            if (c is < '0' or > '9') return false;
        return int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0;
    }

    /// Scrubs raw tab titles (never letting raw http/https URLs through), drops filler/blank titles,
    /// deduplicates case-insensitively, takes up to 8 titles, joins with '\n', and caps at 600 text elements.
    /// Returns null if no meaningful titles remain.
    public static string? CollectTitles(IEnumerable<string?>? rawTitles)
    {
        if (rawTitles == null) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<string>(MaxTitleCount);
        foreach (var raw in rawTitles)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cleaned = TaskCreateRules.FromWeb(raw).Title;
            if (string.IsNullOrWhiteSpace(cleaned) || IsFillerTitle(cleaned)) continue;
            if (!seen.Add(cleaned)) continue;
            picked.Add(cleaned);
            if (picked.Count >= MaxTitleCount) break;
        }
        if (picked.Count == 0) return null;
        var joined = string.Join('\n', picked);
        var info = new StringInfo(joined);
        if (info.LengthInTextElements > TaskProtocol.MaxTitles)
            joined = info.SubstringByTextElements(0, TaskProtocol.MaxTitles).TrimEnd();
        return joined.Length == 0 ? null : joined;
    }

    static bool IsFillerTitle(string title) =>
        title.Equals("New tab", StringComparison.OrdinalIgnoreCase)
        || title.Equals("Web page", StringComparison.OrdinalIgnoreCase)
        || title.Equals("Task", StringComparison.OrdinalIgnoreCase);

    /// Strips control/bidi/newline chars, trims whitespace and surrounding quotes,
    /// caps at 40 text elements without splitting grapheme clusters, and returns null if empty.
    public static string? CleanSuggestedName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
            if (!TaskProtocol.IsBlockedTitleChar(c)) sb.Append(c);
        var cleaned = sb.ToString();
        while (true)
        {
            var next = cleaned.Trim().Trim(QuoteChars).Trim();
            if (next.Length == cleaned.Length) break;
            cleaned = next;
        }
        if (cleaned.Length == 0) return null;
        var info = new StringInfo(cleaned);
        if (info.LengthInTextElements > TaskProtocol.MaxSuggestedName)
            cleaned = info.SubstringByTextElements(0, TaskProtocol.MaxSuggestedName).TrimEnd();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// Quiet toast text for a non-Ok suggest-view-name outcome (shown only on explicit user click).
    public static string? ToastForError(TaskCallResult res) => res.Status switch
    {
        TaskCallStatus.NotRunning => "Task isn't running.",
        TaskCallStatus.NoAnswer => "Task didn't answer.",
        TaskCallStatus.VersionMismatch => "Update Task or Focus.",
        TaskCallStatus.Failed => res.Error switch
        {
            "model-unavailable" => "Download the local AI model in Task Settings first.",
            "busy" => "Task's local AI is busy right now.",
            _ => "Couldn't suggest a view name.",
        },
        _ => null,
    };
}
