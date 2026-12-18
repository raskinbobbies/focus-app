namespace FocusApp;

/// How a close went. Ready: every check passed. Asked: they passed, and then its app was asked to close it. All the
/// others are refusals, which never prove that the window has gone, not even NoPid (no pid could be read).
public enum CloseEnd { Ready, Asked, GivenBack, NotInView, NoPid, OtherPid, Listed, UnknownName, OtherStart, Threw }

/// What CloseRule may read. GivenBack: WindowTab.GivenBack (Released too). InView: its view still has the tab.
/// SavedPid, SavedStart: from when it was attached. Pid: the handle's, 0 if it has none. Look: HandsOff.LookPid.
/// Start: Native.GetProcessStartTime, 0 if it can't be read. It skips both listed apps and unknown names (HandsOff.PidOrUnknown, fail-closed).
public sealed record CloseReads(Func<bool> GivenBack, Func<bool> InView, uint SavedPid, long SavedStart,
    Func<uint> Pid, Func<uint, uint, long, ZSeen?> Look, Func<uint, long> Start);

/// The window to ask, as saved with its tab. GivenBack: as in CloseReads.
public sealed record CloseTarget(IntPtr Hwnd, uint Pid, long Start, Func<bool> GivenBack, string Process = "");

/// The calls the checks and the close use. Look and Start: as in CloseReads. Post asks a window to close.
/// CloseExcel: tries to close a single Excel window via COM so hidden workbooks in other views stay open;
/// takes a revalidation callback (mayStillClose) and returns true when handled/aborted, false to fall back to Post.
public sealed record CloseCalls(Func<IntPtr, uint> Pid, Func<uint, uint, long, ZSeen?> Look, Func<uint, long> Start, Action<IntPtr> Post,
    Func<IntPtr, Func<bool>, Task<bool>>? CloseExcel = null);

/// Outcome of ExcelCloseClaim.TryTimeout().
public enum ExcelTimeoutOutcome { QueuedTimeout, RunningTimeout, ComClaimed }

/// Single-int atomic close ownership between an Excel COM worker and its timeout handler:
/// 0 = Queued, 1 = Running, 2 = ComClaimed, 3 = TimedOut.
public sealed class ExcelCloseClaim
{
    public const int Queued = 0, Running = 1, ComClaimed = 2, TimedOut = 3;
    int _state = Queued;

    public int State => Volatile.Read(ref _state);
    public bool ComOwned => Volatile.Read(ref _state) == ComClaimed;

    /// Transitions Queued (0) -> Running (1). Returns false if already TimedOut (3) or otherwise advanced.
    public bool TryStart() => Interlocked.CompareExchange(ref _state, Running, Queued) == Queued;

    /// Transitions Running (1) -> ComClaimed (2). Returns false if already TimedOut (3) or not Running.
    public bool TryClaimComClose() => Interlocked.CompareExchange(ref _state, ComClaimed, Running) == Running;

    /// Atomically resolves timeout ownership:
    /// - Queued (0) -> TimedOut (3): QueuedTimeout (callback never started; not hung, no window-close fallback).
    /// - Running (1) -> TimedOut (3): RunningTimeout (callback hung while running; mark app hung, no window-close fallback).
    /// - ComClaimed (2): ComClaimed (COM already invoked Close(); save prompt likely open, no window-close fallback).
    public ExcelTimeoutOutcome TryTimeout()
    {
        while (true)
        {
            var cur = Volatile.Read(ref _state);
            if (cur == Queued)
            {
                if (Interlocked.CompareExchange(ref _state, TimedOut, Queued) == Queued)
                    return ExcelTimeoutOutcome.QueuedTimeout;
            }
            else if (cur == Running)
            {
                if (Interlocked.CompareExchange(ref _state, TimedOut, Running) == Running)
                    return ExcelTimeoutOutcome.RunningTimeout;
            }
            else if (cur == ComClaimed)
            {
                return ExcelTimeoutOutcome.ComClaimed;
            }
            else
            {
                return ExcelTimeoutOutcome.QueuedTimeout;
            }
        }
    }
}

/// A close that was refused. App: the name saved with the tab. AppListed: that name is on the Hands off list.
public readonly record struct RefusedClose(string App, CloseEnd End, bool AppListed);

/// The checks before Focus asks a window to close, which can't be undone (Decision 2). Its handle may be another
/// app's by now, even a game's (Decision 18). Pure, so the tests can check their order. Nothing runs after a refusal.
public static class CloseRule
{
    public static bool IsExcel(string? process) =>
        process != null && process.Equals("EXCEL", StringComparison.OrdinalIgnoreCase);

    /// Whether an Excel workbook counts as a real user workbook (not an add-in and not PERSONAL.XLS*).
    public static bool IsRealExcelWorkbook(bool isAddin, string? name) =>
        !isAddin && (name == null || !name.StartsWith("PERSONAL.XLS", StringComparison.OrdinalIgnoreCase));

    /// The window that's checked is the one that's asked.
    public static CloseEnd Run(CloseTarget t, Func<bool> inView, Action mark, CloseCalls c)
    {
        var reads = Reads(t, inView, c);
        return Run(reads, mark, () => Ask(t, reads, mark, c));
    }

    static void Ask(CloseTarget t, CloseReads reads, Action mark, CloseCalls c)
    {
        if (!IsExcel(t.Process) || c.CloseExcel is not { } closeExcel)
        {
            c.Post(t.Hwnd);
            return;
        }
        Task<bool> task;
        try { task = closeExcel(t.Hwnd, () => Check(reads) == CloseEnd.Ready); }
        catch (Exception) { c.Post(t.Hwnd); return; }
        if (task.IsCompleted)
        {
            if (!task.IsCompletedSuccessfully || !task.Result) c.Post(t.Hwnd);
            return;
        }
        var scheduler = SynchronizationContext.Current != null
            ? TaskScheduler.FromCurrentSynchronizationContext()
            : TaskScheduler.Default;
        _ = task.ContinueWith(done =>
        {
            if ((!done.IsCompletedSuccessfully || !done.Result) && Check(reads) == CloseEnd.Ready)
            {
                mark();
                c.Post(t.Hwnd);
            }
        }, CancellationToken.None, TaskContinuationOptions.None, scheduler);
    }

    /// The same checks, but the window isn't asked to close.
    public static CloseEnd Check(CloseTarget t, Func<bool> inView, CloseCalls c) => Check(Reads(t, inView, c));

    static CloseReads Reads(CloseTarget t, Func<bool> inView, CloseCalls c) =>
        new(t.GivenBack, inView, t.Pid, t.Start, () => c.Pid(t.Hwnd), c.Look, c.Start);

    /// The checks, then mark and post. mark: what must be noted just before the post.
    public static CloseEnd Run(CloseReads r, Action mark, Action post)
    {
        var end = Check(r);
        if (end != CloseEnd.Ready) return end;
        mark();
        post();
        return CloseEnd.Asked;
    }

    /// The checks alone. Ready doesn't allow a post later: only Run posts, after its own checks.
    public static CloseEnd Check(CloseReads r)
    {
        try
        {
            if ((Held() ?? SamePid() ?? Name() ?? SamePid()) is { } first) return first;
            // Only now: with an unknown name, Start would open the process. Two missing times match.
            if (r.Start(r.SavedPid) != r.SavedStart) return CloseEnd.OtherStart;
            return Name() ?? SamePid() ?? Held() ?? CloseEnd.Ready;
        }
        catch (Exception) { return CloseEnd.Threw; }

        CloseEnd? Held() => r.GivenBack() ? CloseEnd.GivenBack : r.InView() ? null : CloseEnd.NotInView;

        CloseEnd? SamePid()
        {
            var now = r.Pid();
            return now == 0 ? CloseEnd.NoPid : now == r.SavedPid ? null : CloseEnd.OtherPid;
        }

        // From a new snapshot (0), never an old name. HeldUnknown is refused too: it's only for keeping a window
        // and giving it back. With an empty list it's Fine for any pid.
        CloseEnd? Name() => r.Look(r.SavedPid, r.SavedPid, 0) switch
        {
            ZSeen.Fine => null,
            ZSeen.Listed => CloseEnd.Listed,
            _ => CloseEnd.UnknownName,
        };
    }

    /// app: WindowTab.Process, an exe name without its ".exe". A missing one ("" or "?") never counts as listed, even
    /// if an entry such as "*" would match it.
    public static bool AppListed(HandsOffList list, string app) =>
        app is not ("" or "?") && (list.Matches(app) || list.Matches(app + ".exe"));

    /// What the owner is told about the windows one action didn't ask to close: null if there were none.
    public static string? Message(IReadOnlyList<RefusedClose> refused)
    {
        // Listed, but its saved name isn't: it's another app, so that one isn't named. Grey ✕ is never suggested,
        // even if both are listed: the start time isn't read, so the window isn't confirmed.
        var listed = refused.Where(r => r is { End: CloseEnd.Listed, AppListed: true }).Select(ListedText).FirstOrDefault();
        return refused.Count switch
        {
            0 => null,
            1 => (listed ?? $"Focus can't confirm that {Short(refused[0].App)} is the same window, so it didn't ask it to close.") + " "
                + "Leave its tab and Focus open, and tell me. Don't give it back, close its view or quit Focus.",
            var n => $"Focus didn't ask {n} windows to close. Leave their tabs and Focus open, and tell me."
                + (listed == null ? "" : $" {listed}"),
        };

        static string ListedText(RefusedClose r) => $"{Short(r.App)} is on the Hands off list, so Focus didn't ask it to close.";

        // Windows cuts a balloon off at 255 characters, so a long name must not push the advice out.
        static string Short(string app) => app is "" or "?" ? "this app" : app.Length > 30 ? app[..29] + "…" : app;
    }

    /// The debug.log line for a refusal: never a handle, pid, title or app name.
    public static string LogLine(CloseEnd end) => "a window wasn't asked to close: " + end switch
    {
        CloseEnd.GivenBack => "it was given back",
        CloseEnd.NotInView => "its tab has left the view",
        CloseEnd.NoPid => "its process couldn't be found",
        CloseEnd.OtherPid => "its process isn't the one it was added with",
        CloseEnd.Listed => "it's Hands off",
        CloseEnd.UnknownName => "its app's name can't be read",
        CloseEnd.OtherStart => "its process's start time isn't the one it was added with",
        _ => "a check failed",
    };
}
