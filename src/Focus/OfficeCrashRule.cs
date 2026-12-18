using System.Collections.Concurrent;

namespace FocusApp;

/// Result of probing an Office process's exit status (Native.GetProcessExitStatus / Native.ProcessExitWatch).
public enum ProcessExitKind { StillRunning, CleanExit, AbnormalExit, Gone }

/// Token identifying one scheduled follow-up crash probe for a specific Office process and PID.
public readonly record struct OfficeProbeToken(string Process, uint Pid, long Gen, long ProcessEpoch, bool ExpectedAlive);

/// Tracks Excel multi-workbook COM closes (keyed by HWND), per-PID follow-up probe generations,
/// and per-Office-process invalidation epochs. Pure (thread-safe for COM-thread multi-workbook writes),
/// so probe lifecycle rules are directly unit-tested in tests/Focus.Tests.
public sealed class OfficeCrashProbeTracker
{
    public const long MultiWorkbookCloseWindowMs = 5_000;

    readonly ConcurrentDictionary<IntPtr, (uint Pid, long At)> _excelMultiWorkbookClose = new();
    readonly ConcurrentDictionary<string, long> _processEpoch = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<uint, OfficeProbeToken> _activeByPid = new();
    long _nextGen;

    /// Current invalidation epoch for a normalized Office process ("EXCEL", "WINWORD", "POWERPNT").
    public long ProcessEpoch(string? process)
    {
        var norm = OfficeCrashRule.NormalizeProcess(process);
        return norm != null && _processEpoch.TryGetValue(norm, out var epoch) ? epoch : 0;
    }

    /// Records that OfficeDocs.TryCloseWorkbookOnCom claimed a multi-workbook COM close for (pid, hwnd).
    /// Safe to call from the Office COM thread. Returns the "EXCEL" process epoch at recording time.
    public long NoteMultiWorkbookClose(uint pid, IntPtr hwnd, long nowMs)
    {
        var epoch = ProcessEpoch("EXCEL");
        if (pid == 0 || hwnd == IntPtr.Zero) return epoch;
        if (_excelMultiWorkbookClose.Count > 32)
        {
            foreach (var kv in _excelMultiWorkbookClose)
                if (nowMs - kv.Value.At > MultiWorkbookCloseWindowMs)
                    _excelMultiWorkbookClose.TryRemove(kv);
        }
        _excelMultiWorkbookClose[hwnd] = (pid, nowMs);
        return epoch;
    }

    /// True if hwnd still holds the exact recorded multi-workbook COM close entry (not yet consumed,
    /// not expired, not cleared by an intentional close of pid, and EXCEL's process epoch has not advanced).
    public bool HasMultiWorkbookClose(IntPtr hwnd, uint pid, long recordedAtMs, long recordedEpoch, long nowMs)
    {
        if (hwnd == IntPtr.Zero || pid == 0) return false;
        if (ProcessEpoch("EXCEL") != recordedEpoch) return false;
        if (!_excelMultiWorkbookClose.TryGetValue(hwnd, out var entry)) return false;
        if (entry.Pid != pid || entry.At != recordedAtMs) return false;
        if (nowMs - entry.At <= MultiWorkbookCloseWindowMs) return true;
        _excelMultiWorkbookClose.TryRemove(new KeyValuePair<IntPtr, (uint Pid, long At)>(hwnd, entry));
        return false;
    }

    /// Consumes (removes) any recorded multi-workbook COM close for hwnd and returns true only if
    /// it matched pid and was within MultiWorkbookCloseWindowMs.
    public bool ConsumeMultiWorkbookClose(IntPtr hwnd, uint pid, long nowMs)
    {
        if (hwnd == IntPtr.Zero || pid == 0) return false;
        if (!_excelMultiWorkbookClose.TryRemove(hwnd, out var entry)) return false;
        return entry.Pid == pid && nowMs - entry.At <= MultiWorkbookCloseWindowMs;
    }

    /// Drops any stale multi-workbook COM close entry for a specific hwnd (e.g. starting a new close on hwnd).
    public void ClearMultiWorkbookClose(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) _excelMultiWorkbookClose.TryRemove(hwnd, out _);
    }

    /// Removes all recorded multi-workbook COM close entries belonging to pid.
    public void ClearMultiWorkbookClosesForPid(uint pid)
    {
        if (pid == 0) return;
        foreach (var kv in _excelMultiWorkbookClose)
            if (kv.Value.Pid == pid)
                _excelMultiWorkbookClose.TryRemove(kv);
    }

    /// Returns the current active follow-up probe for pid if one is still current, else null.
    public OfficeProbeToken? ActiveProbe(uint pid) =>
        _activeByPid.TryGetValue(pid, out var active) && IsProbeCurrent(active) ? active : null;

    /// Whether pid currently has an active follow-up probe expecting the process to stay alive.
    public bool HasActiveExpectedAlive(uint pid) =>
        ActiveProbe(pid)?.ExpectedAlive == true;

    /// Starts (or supersedes) the active follow-up probe for pid on the UI thread.
    /// Returns the new token and any superseded token so the caller can immediately dispose its watch handle.
    public (OfficeProbeToken Token, OfficeProbeToken? Superseded) StartProbe(string? process, uint pid, bool expectedAlive)
    {
        var norm = OfficeCrashRule.NormalizeProcess(process)
            ?? throw new ArgumentException($"Not an Office process: {process}", nameof(process));
        _activeByPid.TryGetValue(pid, out var prev);
        var token = new OfficeProbeToken(norm, pid, ++_nextGen, ProcessEpoch(norm), expectedAlive);
        _activeByPid[pid] = token;
        return (token, prev.Gen != 0 ? prev : null);
    }

    /// True if token is still the active probe for its PID and its Office process epoch has not advanced.
    public bool IsProbeCurrent(OfficeProbeToken token) =>
        token.Gen != 0
        && _activeByPid.TryGetValue(token.Pid, out var active)
        && active.Gen == token.Gen
        && ProcessEpoch(token.Process) == token.ProcessEpoch;

    /// Marks token finished if it is still the active probe for its PID.
    public void FinishProbe(OfficeProbeToken token)
    {
        if (_activeByPid.TryGetValue(token.Pid, out var active) && active.Gen == token.Gen)
            _activeByPid.Remove(token.Pid);
    }

    /// Cancels/supersedes any pending probe for pid and removes any multi-workbook COM close entries for pid.
    public OfficeProbeToken? CancelPid(uint pid)
    {
        ClearMultiWorkbookClosesForPid(pid);
        return _activeByPid.Remove(pid, out var removed) ? removed : null;
    }

    /// Bumps the probe epoch for an Office process (e.g. explicit Office protocol launch clearing suppression),
    /// cancelling all active probes for that process and — for EXCEL — clearing multi-workbook close entries.
    public List<OfficeProbeToken> CancelProcess(string? process)
    {
        var cancelled = new List<OfficeProbeToken>();
        var norm = OfficeCrashRule.NormalizeProcess(process);
        if (norm == null) return cancelled;
        _processEpoch.AddOrUpdate(norm, 1, (_, current) => current + 1);
        if (norm == "EXCEL") _excelMultiWorkbookClose.Clear();
        foreach (var kv in _activeByPid.Where(e => e.Value.Process.Equals(norm, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _activeByPid.Remove(kv.Key);
            cancelled.Add(kv.Value);
        }
        return cancelled;
    }

    /// Cancels all pending probes and clears all multi-workbook close entries (used on shutdown/ReleaseAll).
    public List<OfficeProbeToken> CancelAll()
    {
        var cancelled = _activeByPid.Values.ToList();
        _activeByPid.Clear();
        _excelMultiWorkbookClose.Clear();
        foreach (var proc in new[] { "EXCEL", "WINWORD", "POWERPNT" })
            _processEpoch.AddOrUpdate(proc, 1, (_, current) => current + 1);
        return cancelled;
    }
}

/// Constants and helpers for detecting an Office crash (Excel/Word/PowerPoint) so Focus does not vacuum
/// AutoRecover windows back into the active view after an unexpected exit.
public static class OfficeCrashRule
{
    /// Window for detecting multi-window death of the same Office process (e.g., closing one workbook crashed
    /// EXCEL.EXE and took down its hidden workbooks too).
    public const long CrashWindowMs = 2_000;

    /// How long after an Office crash Focus suppresses auto-joining new windows of that Office process while
    /// Office AutoRecover reopens workbooks/documents.
    public const long SuppressionMs = 30_000;

    /// Normalized Office process name ("EXCEL", "WINWORD", "POWERPNT"), or null for non-Office processes.
    public static string? NormalizeProcess(string? process)
    {
        if (!NewWindowRule.IsOfficeProcess(process)) return null;
        var name = process!.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.ToUpperInvariant();
    }

    /// Maps an Office protocol URI (ms-excel:, ms-word:, ms-powerpoint:) to its normalized Office process name
    /// ("EXCEL", "WINWORD", "POWERPNT"), or null for anything else.
    public static string? ProcessForProtocolUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        var trimmed = uri.TrimStart();
        if (trimmed.StartsWith("ms-excel:", StringComparison.OrdinalIgnoreCase)) return "EXCEL";
        if (trimmed.StartsWith("ms-word:", StringComparison.OrdinalIgnoreCase)) return "WINWORD";
        if (trimmed.StartsWith("ms-powerpoint:", StringComparison.OrdinalIgnoreCase)) return "POWERPNT";
        return null;
    }
}

/// Tracks Office process exits and suppresses auto-joining during Office AutoRecover.
/// Pure, so it is unit-tested in tests/Focus.Tests; ViewManager holds one instance on the UI thread.
public sealed class OfficeCrashGuard
{
    public const long CrashWindowMs = OfficeCrashRule.CrashWindowMs;
    public const long SuppressionMs = OfficeCrashRule.SuppressionMs;

    readonly Dictionary<string, long> _suppressedAt = new(StringComparer.OrdinalIgnoreCase);

    /// Records the observed exit status of an Office process after an attached tab was closed/destroyed or a
    /// multi-workbook Excel COM close ran. Arms/extends 30 s suppression when the process exited abnormally
    /// (non-zero crash code) OR disappeared completely (Gone) while Focus knew it was expected to stay alive
    /// (e.g. Excel had >1 real workbook open, or another attached tab of the same PID remained).
    /// Returns true when suppression was triggered or extended.
    public bool NoteProcessExit(string? process, uint pid, ProcessExitKind exit, bool expectedAlive, long nowMs)
    {
        var norm = OfficeCrashRule.NormalizeProcess(process);
        if (norm == null) return false;

        if (exit == ProcessExitKind.AbnormalExit || (exit == ProcessExitKind.Gone && expectedAlive))
        {
            _suppressedAt[norm] = nowMs;
            return true;
        }
        return false;
    }

    /// True while auto-joining is suppressed for this Office process after a recent crash.
    public bool IsSuppressed(string? process, long nowMs)
    {
        var norm = OfficeCrashRule.NormalizeProcess(process);
        if (norm == null || !_suppressedAt.TryGetValue(norm, out var at)) return false;
        if (nowMs - at < SuppressionMs) return true;
        _suppressedAt.Remove(norm);
        return false;
    }

    /// Clears crash suppression for a single Office process.
    public void Clear(string? process)
    {
        var norm = OfficeCrashRule.NormalizeProcess(process);
        if (norm == null) return;
        _suppressedAt.Remove(norm);
    }

    /// Clears crash suppression for all Office processes.
    public void ClearAll() => _suppressedAt.Clear();
}
