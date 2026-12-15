using System.IO;

namespace FocusApp;

/// The layout self-check's state (GlitchRules): the ring of the last layout lines, the flicker watch and the
/// per-issue limit. Always on and cheap: it runs only where Focus already lays a window out or hides it, with numbers
/// Focus already has. It makes no call on any window; a Hands off window is never recorded (MayWatch). The self-check
/// watches no admin window, though Focus's own log lines that name one are copied in (ViewWindow.LogLimited).
static class Glitch
{
    static readonly LayoutRing Ring = new();
    static readonly FlickerWatch Flicker = new();
    static readonly GlitchLimit Limit = new();
    static readonly object Lock = new();

    static string Stamp => DateTime.Now.ToString("HH:mm:ss.fff");

    static long _userAt;

    /// The user turned a tab or view cycle (Ctrl+Tab, the wheel, Alt+`): calls in the next UserMs aren't flicker.
    /// Reads no window. Safe from any thread.
    public static void UserCycled() => Interlocked.Exchange(ref _userAt, Math.Max(1, Environment.TickCount64));

    /// A layout line debug.log already got: into the ring too.
    public static void Note(string line)
    {
        try { Ring.Add(Stamp, line); }
        catch { } // passive: never stops the caller (review-265 M1)
    }

    /// A check's line, at most every LimitMs per window and issue: to debug.log and the ring.
    static void Report(IntPtr window, string issue, string line, long now)
    {
        bool due;
        lock (Lock) due = Limit.Due($"{window.ToInt64():X} {issue}", now);
        if (!due) return;
        Store.Log(line);
        Note(line);
    }

    /// Focus's own call on tab's window (kind: "move", "restore", "hide"): into the ring, and the flicker watch.
    public static void Act(WindowTab tab, string kind, PxRect? rect = null)
    {
        if (WindowGuard.Releasing) return; // a give-back at Quit or a crash: no lookups, no file IO
        try
        {
            if (!GlitchRules.MayWatch(tab.Saved.ViaHelper, () => HandsOff.Pid(tab.Saved.Pid))) return;
            var now = Environment.TickCount64;
            var call = GlitchRules.Act(kind, rect);
            Note($"call [{tab.Process}] {call}");
            // The user is cycling tabs or views: A/B/A is their doing, not a flicker (review-265 N1). Still in the ring.
            if (GlitchRules.UserDriven(Interlocked.Read(ref _userAt), now)) return;
            (int BackAndForth, List<string> Calls)? f;
            lock (Lock) f = Flicker.Add(tab.Hwnd, call, now);
            if (f is { } x) Report(tab.Hwnd, "flicker", GlitchRules.FlickerLine(tab.Process, x.BackAndForth, x.Calls), now);
        }
        catch { } // passive: a hide or layout goes on whatever this hits (review-265 M1)
    }

    /// After a layout of tab's window into area: how went in (cropped, frameless, title bar), the rect asked for, and
    /// the rect EdgeBlockers read in this layout (null: none, e.g. Hands off or unsure). minimised: the read
    /// PlaceActiveTab made before restoring it. inPane: the pane layout line (#263) already says when it kept bigger.
    public static void Check(WindowTab tab, string how, PxRect area, PxRect asked, PxRect? now, bool minimised, bool inPane)
    {
        try
        {
            if (!GlitchRules.MayWatch(tab.Saved.ViaHelper, () => HandsOff.Pid(tab.Saved.Pid))) return;
            var at = Environment.TickCount64;
            if (minimised) Report(tab.Hwnd, "minimised", GlitchRules.MinimisedLine(tab.Process), at);
            if (now is not { } n) return;
            // Kept bigger than asked (its minimum size): one line for it, not three (review-265 N2).
            var bigger = PanePlacement.KeptBigger(asked, n);
            if (bigger && inPane) return;
            if (!bigger && GlitchRules.OffTarget(asked, n)) Report(tab.Hwnd, "off", GlitchRules.OffTargetLine(tab.Process, how, asked, n), at);
            // Its crop is cut to its pane (overflow cut, owner 2026-12-04): nothing of it shows past the pane.
            if (inPane && tab.OverflowCut != null) return;
            if (GlitchRules.PastArea(area, GlitchRules.Visible(how == "cropped", area, asked, n)) is { } p)
                Report(tab.Hwnd, "past", GlitchRules.PastAreaLine(tab.Process, how, p), at);
        }
        catch { } // passive (review-265 M1)
    }

    /// How many lines the last report held.
    public static int LastCount { get; private set; }

    /// "Report a glitch": the ring into glitch-<time>.log next to debug.log. Its path, or null if it couldn't be written.
    public static string? WriteReport()
    {
        var when = DateTime.Now;
        var path = Path.Combine(Store.Dir, $"glitch-{when:yyyyMMdd-HHmmss}.log");
        try
        {
            Directory.CreateDirectory(Store.Dir);
            var lines = Ring.Lines();
            LastCount = lines.Count;
            Store.WriteAtomic(path, LayoutRing.Report(when.ToString("yyyy-MM-dd HH:mm:ss"), lines));
            Store.Log($"glitch report written: {Path.GetFileName(path)}");
            // Only the newest reports stay (review-265 N4); Focus's own files, matched by name.
            foreach (var old in GlitchRules.ToPrune(Directory.GetFiles(Store.Dir, "glitch-*.log").Select(Path.GetFileName).OfType<string>()))
                try { File.Delete(Path.Combine(Store.Dir, old)); } catch { }
            return path;
        }
        catch (Exception ex)
        {
            Store.Log($"glitch report not written: {ex.Message}");
            return null;
        }
    }
}
