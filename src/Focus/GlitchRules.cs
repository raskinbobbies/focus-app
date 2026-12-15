namespace FocusApp;

/// Passive layout self-check (owner 2026-12-03: "flickers, or windows not showing properly"). Pure: every number comes
/// from Focus's own layout (the rect it asked for, the area it laid out into) and reads Focus already makes of a held
/// window (EdgeBlockers' rect, the minimised read before a restore). Nothing here asks a window anything.
public static class GlitchRules
{
    /// How far a held window may be from where Focus put it before it counts ("a few px": rounding, DPI steps).
    public const int Tolerance = 4;
    /// Flicker: Focus's own calls on one window within this time...
    public const long FlickerMs = 500;
    /// ...going back and forth (to a state it had just left) more than this many times.
    public const int FlickerMax = 3;
    /// One line per issue per window at most this often.
    public const long LimitMs = 5000;
    /// What "Report a glitch" writes: the last this many layout lines, however old (a report is often asked for
    /// well after the glitch).
    public const int KeepLines = 300;

    /// What the tray says once "Report a glitch" ran: path null when it couldn't be written.
    public static string SavedMessage(string? path, int lines) =>
        path == null ? "Couldn't save the glitch report. See debug.log."
        : lines == 0 ? "Nothing has been recorded since Focus started, so the glitch report is empty."
        : $"Glitch report saved: {path}";
    /// Calls this soon after the user cycled tabs or views (Ctrl+Tab, the wheel, Alt+`) are theirs: not a flicker.
    public const long UserMs = 1000;

    /// The user turned a tab or view cycle at markedAt (Environment.TickCount64; 0: never), and now is within UserMs of
    /// it, so Focus's calls on a window are the user's doing and stay out of the flicker watch (review-265 N1).
    public static bool UserDriven(long markedAt, long now) => markedAt != 0 && now >= markedAt && now - markedAt <= UserMs;

    /// Only a hide HideRule really made is recorded (review-265 N3): not one it refused (given back, admin, other
    /// process, Hands off), which leaves the window as it was.
    public static bool RecordsHide(HideEnd end) => end == HideEnd.Hidden;

    /// Only windows Focus holds and lays out itself: never an admin window (the helper places it, later) and never a
    /// Hands off one (asked last, so an admin window costs no lookup).
    public static bool MayWatch(bool admin, Func<bool> handsOff) => !admin && !handsOff();

    /// The window's rect differs from the one asked for by more than Tolerance on some side.
    public static bool OffTarget(PxRect asked, PxRect now) =>
        Math.Abs(now.Left - asked.Left) > Tolerance || Math.Abs(now.Top - asked.Top) > Tolerance
        || Math.Abs(now.Right - asked.Right) > Tolerance || Math.Abs(now.Bottom - asked.Bottom) > Tolerance;

    /// What of the window shows on screen, from its rect now. regioned: its title bar is cut by a region the size of
    /// area (cropped), so what shows keeps area's size wherever the window went; otherwise everything inside its
    /// borders shows (title bar shown, or a frameless window whose region is its visible frame), the borders being
    /// what asked reaches past area by.
    public static PxRect Visible(bool regioned, PxRect area, PxRect asked, PxRect now)
    {
        int l = now.Left + area.Left - asked.Left, t = now.Top + area.Top - asked.Top;
        return regioned
            ? new(l, t, Math.Min(l + area.Width, now.Right), Math.Min(t + area.Height, now.Bottom))
            : new(l, t, now.Right - (asked.Right - area.Right), now.Bottom - (asked.Bottom - area.Bottom));
    }

    /// How far what shows reaches past area on each side (0 where it doesn't), past Tolerance: over a tab strip, a
    /// divider or the view's edge. Null when it stays inside.
    public static (int Left, int Top, int Right, int Bottom)? PastArea(PxRect area, PxRect visible)
    {
        int l = Math.Max(0, area.Left - visible.Left), t = Math.Max(0, area.Top - visible.Top);
        int r = Math.Max(0, visible.Right - area.Right), b = Math.Max(0, visible.Bottom - area.Bottom);
        return Math.Max(Math.Max(l, t), Math.Max(r, b)) > Tolerance ? (l, t, r, b) : null;
    }

    public static string OffTargetLine(string process, string how, PxRect asked, PxRect now) =>
        $"glitch [{process}] off target ({how}): asked {Show(asked)}, now {Show(now)}";

    public static string PastAreaLine(string process, string how, (int L, int T, int R, int B) p) =>
        $"glitch [{process}] over Focus's strip, divider or edge ({how}): past its area by left {p.L}, top {p.T}, right {p.R}, bottom {p.B} px";

    /// Often normal (Win+D, held while minimised), so a note, not a glitch (review-265 N5).
    public static string MinimisedLine(string process) =>
        $"note [{process}] was minimised when Focus showed it (restored)";

    /// How many report files stay next to debug.log.
    public const int KeepReports = 10;

    /// Report files to delete: all but the newest KeepReports. Only names Focus gives them (glitch-yyyyMMdd-HHmmss.log),
    /// which sort by time.
    public static List<string> ToPrune(IEnumerable<string> names) =>
        names.Where(n => System.Text.RegularExpressions.Regex.IsMatch(n, @"^glitch-\d{8}-\d{6}\.log$"))
            .OrderByDescending(n => n, StringComparer.Ordinal).Skip(KeepReports).ToList();

    /// One of Focus's own calls on a window, as the flicker watch and the report show it.
    public static string Act(string kind, PxRect? r) => r is { } x ? $"{kind} {Show(x)}" : kind;

    public static string FlickerLine(string process, int backAndForth, IEnumerable<string> calls) =>
        $"glitch [{process}] flicker: {backAndForth} back-and-forth calls by Focus in {FlickerMs} ms: {string.Join(", ", calls)}";

    public static string Show(PxRect r) => $"{r.Left},{r.Top} {r.Width}x{r.Height}";
}

/// Focus's own calls on each window (Act strings) in the last FlickerMs. A call that takes a window back to a state
/// it had in that time, but not the one just before (hide, show, hide; or A, B, A), is a back-and-forth; more than
/// FlickerMax of them is a flicker. A drag (each move somewhere new) or the same layout again is none.
public sealed class FlickerWatch
{
    readonly Dictionary<IntPtr, List<(long At, string Call)>> _calls = [];

    /// Records call; the calls to report when this one makes a flicker (the window then starts afresh), else null.
    public (int BackAndForth, List<string> Calls)? Add(IntPtr window, string call, long now)
    {
        if (_calls.Count > 256) foreach (var k in _calls.Where(p => now - p.Value[^1].At > GlitchRules.FlickerMs).Select(p => p.Key).ToList()) _calls.Remove(k);
        if (!_calls.TryGetValue(window, out var list)) _calls[window] = list = [];
        list.RemoveAll(c => now - c.At > GlitchRules.FlickerMs);
        list.Add((now, call));
        var n = 0;
        for (var i = 2; i < list.Count; i++)
            if (list[i].Call != list[i - 1].Call && list.Take(i - 1).Any(c => c.Call == list[i].Call)) n++;
        if (n <= GlitchRules.FlickerMax) return null;
        var calls = list.Select(c => c.Call).ToList();
        _calls.Remove(window);
        return (n, calls);
    }
}

/// One line per key (a window and an issue) at most every LimitMs.
public sealed class GlitchLimit
{
    readonly Dictionary<string, long> _last = [];

    public bool Due(string key, long now)
    {
        if (_last.TryGetValue(key, out var at) && now - at < GlitchRules.LimitMs && now >= at) return false;
        if (_last.Count > 512) _last.Clear();
        _last[key] = now;
        return true;
    }
}

/// The last KeepLines layout lines, for "Report a glitch". Lines are only what debug.log gets or Focus's own calls
/// with the app's process name: no window titles beyond what debug.log already holds. Safe from any thread.
public sealed class LayoutRing(int max = GlitchRules.KeepLines)
{
    readonly Queue<string> _q = new();

    public void Add(string stamp, string line)
    {
        lock (_q)
        {
            _q.Enqueue($"{stamp} {line}");
            while (_q.Count > max) _q.Dequeue();
        }
    }

    public List<string> Lines()
    {
        lock (_q) return [.. _q];
    }

    /// The report file's text: a header, then the events oldest first.
    public static string Report(string when, List<string> lines) =>
        $"Focus glitch report {when}: the last layout events ({lines.Count})"
        + Environment.NewLine + string.Join(Environment.NewLine, lines) + Environment.NewLine;
}
