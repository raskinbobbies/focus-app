using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace FocusApp;

/// What Focus changed on one process to put it in efficiency mode, and what it was before. Written to
/// disk before anything is changed, so the next start can put it back after a crash or a kill.
public sealed class ThrottledProcess
{
    public uint Pid { get; set; }
    public long ProcessStart { get; set; }
    public string Name { get; set; } = "";
    /// PROCESS_POWER_THROTTLING_STATE before. Only its EXECUTION_SPEED bits are ever put back (never set
    /// in ControlMask: Focus leaves processes that choose their own throttling alone).
    public uint ControlMask { get; set; }
    public uint StateMask { get; set; }
    /// Failed restores so far (the process couldn't be opened or set): retried on the next check.
    [System.Text.Json.Serialization.JsonIgnore] public int Retries { get; set; }
    /// Kept open from when it was slowed down until it's put back, so it's put back without opening it again
    /// (it may be on the Hands off list by then), and its pid can't be reused meanwhile. Null for a record of
    /// the last run. A SafeHandle: a crash handler on another thread can't use one that was closed.
    [System.Text.Json.Serialization.JsonIgnore] public SafeProcessHandle? Handle { get; set; }
}

/// Build plan item 6: a process whose every top-level window Focus holds sits in views that aren't on
/// screen (and that shows no other window) runs with EcoQoS (power throttling of execution speed), which
/// Task Manager shows as "Efficiency mode". Unlike Task Manager, the priority class is left alone: idle
/// priority would be inherited by every child the process starts, and nothing would put those back.
/// It's lifted as soon as one of its windows shows, and on every way Focus lets go (give back, Quit,
/// logoff, exit, crash; after a kill, the next start). Only processes in their default state are
/// touched, and a process is put back only while it's still in the state Focus left it in, so a change
/// the user made meanwhile (in Task Manager, say) is kept. UI thread only, except EmergencyRestore.
/// Each held window is checked against the Hands off list (Decision 18) just before it's asked anything, and a
/// process before it's slowed down, or put back without a kept handle (EfficiencyRule). Between the calls that
/// slow it down, it isn't checked again. An app that's listed, or that Focus can't tell about, counts as in use.
public static class Efficiency
{
    // The delays are in EfficiencyRule.
    const int MaxRetries = 10;
    static readonly string FilePath = Path.Combine(Store.Dir, "efficiency.json");
    static readonly Dictionary<uint, ThrottledProcess> Throttled = new();
    // For the crash handlers (any thread): what's throttled, without touching the dictionary.
    static volatile ThrottledProcess[] _snapshot = [];
    // The last run's records, until Focus has a handle: listed or nameless (EfficiencyRule.MayReopen, looked at every
    // 5 s), or couldn't be opened (up to MaxRetries). In the file too. A pid is never both here and in Throttled.
    static readonly Dictionary<uint, ThrottledProcess> Waiting = new();
    static long _waitingCheckedAt;
    // Candidates: when each process was first seen with none of its windows on screen, its start time
    // (read once, for the Refused key; 0 if it may not be opened), and how many checks in a row found it still in use (the next check waits longer).
    static readonly Dictionary<uint, Hidden> HiddenSince = new();
    record struct Hidden(long Since, long Start, int Busy);
    // Processes already refused (elevated, system, excluded...): checked and logged once.
    static readonly HashSet<(uint Pid, long Start)> Refused = new();
    // When each process was last lifted.
    static readonly Dictionary<uint, long> LiftedAt = new();
    static long _throttledCheckedAt;

    // Core Audio is asked on a pool thread (sweep-perf 4: each ask is a cross-process call per endpoint, every 5 s
    // while anything is throttled), and its answer is used back on the UI thread. AudioSessions skips Hands off pids.
    static HashSet<uint>? _audio; // the last answer
    static long _audioAskedAt;
    static bool _audioAsking, _audioTimedOut;
    static long _audioRetryAt = long.MinValue; // after a failed or timed-out ask, none until then (PerfRules.AudioRetryMs)
    static long _audioAskedAtStart; // when the ask on its way began (PerfRules.AudioAskTimeoutMs)

    /// The pids playing or recording sound, if an answer asked within PerfRules.AudioFreshMs is in; else null, and
    /// one is asked unless one is on its way or a failed one's retry wait runs. Every answer lifts the throttled
    /// processes in it as it lands. An ask out past PerfRules.AudioAskTimeoutMs (a hung Core Audio call) counts as
    /// failed; no second one starts until it returns, so hung pool threads never pile up.
    static HashSet<uint>? Audio(Dictionary<uint, List<IntPtr>> held, long now)
    {
        if (_audio != null && PerfRules.AudioFresh(_audioAskedAt, now)) return _audio;
        if (_audioAsking)
        {
            if (!_audioTimedOut && PerfRules.AudioAskTimedOut(_audioAskedAtStart, now))
            {
                _audioTimedOut = true;
                AudioFailed("no answer in time", now, liftAll: true);
            }
            return null;
        }
        if (now < _audioRetryAt || System.Windows.Application.Current?.Dispatcher is not { } ui || !ui.CheckAccess()) return null;
        (_audioAsking, _audioTimedOut, _audioAskedAtStart) = (true, false, now);
        var heldPids = held.Keys.ToHashSet(); // a copy: held is the UI thread's
        Task.Run(() =>
        {
            var pids = AudioSessions.ActivePids(heldPids.Contains, out var failed);
            return (Pids: pids, Failed: failed);
        }).ContinueWith(t => ui.BeginInvoke(() =>
        {
            (_audioAsking, _audioTimedOut) = (false, false); // a late answer still counts
            if (!t.IsCompletedSuccessfully)
            {
                AudioFailed(t.Exception?.GetBaseException().Message, Environment.TickCount64, liftAll: true);
                return;
            }
            var (pids, failed) = t.Result;
            LiftPlaying(pids);
            // Some endpoint missing: what it shows playing is let go, the rest stay as they are, and nothing new is
            // throttled until a whole answer comes in (review-296 S1): no answer is kept to throttle on.
            if (!PerfRules.AudioMayThrottle(failed))
            {
                AudioFailed($"{failed} audio endpoint(s) couldn't be asked, nothing new put in efficiency mode",
                    Environment.TickCount64, liftAll: false);
                return;
            }
            (_audio, _audioAskedAt, _audioRetryAt) = (pids, now, long.MinValue); // answering again: no wait (review-296 N1)
        }), TaskScheduler.Default);
        return null;
    }

    /// Unknown, not "nothing plays" (review-291 S4): the last answer is kept but goes stale, so no process is put in
    /// efficiency mode until an ask works, and the next ask waits PerfRules.AudioRetryMs (sweep 3, 2). liftAll: the
    /// whole ask failed or timed out, so every throttled process is let go; a partial answer lifted its own already.
    static void AudioFailed(string? why, long now, bool liftAll)
    {
        _audioRetryAt = now + PerfRules.AudioRetryMs;
        if (PerfRules.SnapshotLogDue(_audioFailLoggedAt, now))
        {
            _audioFailLoggedAt = now;
            Store.Log($"efficiency: sound sessions ask failed: {why}");
        }
        // One throttled before the asks began failing may be playing now (review-293 S2): all are let go.
        if (liftAll) foreach (var pid in Throttled.Keys.ToList()) InUse(pid, "its sound can't be checked");
    }

    /// The asks are failing (a retry wait, or one hung past its time): a process waiting for an answer backs off.
    static bool AudioFailing(long now) => now < _audioRetryAt || _audioTimedOut;

    static long _audioFailLoggedAt = long.MinValue / 2; // a failed ask is logged at most once per 10 minutes

    static void LiftPlaying(HashSet<uint> audio)
    {
        foreach (var pid in Throttled.Keys.Where(audio.Contains).ToList()) InUse(pid, "it plays or records sound");
    }

    /// Processes in efficiency mode now (or whose restore failed and is retried, or waits).
    public static int ThrottledCount => Throttled.Count + Waiting.Count;

    static HandsOffList List => Settings.Current.HandsOffApps;
    static string? Exe(uint pid) => HandsOff.ExeName(pid);
    static bool MaySlow(uint pid, List<IntPtr> windows) => EfficiencyRule.MaySlow(List, pid, windows, Native.GetPid, Exe);

    /// The settings page toggled "Save power for apps in background views": check again now.
    public static Action? SettingChanged;

    /// A setting that decides who's left alone changed (the switch, the ignored apps list): every app
    /// refused before is looked at again, and the check runs now.
    public static void Recheck()
    {
        Refused.Clear();
        // And without the backed-off wait of one found busy before.
        foreach (var pid in HiddenSince.Keys.ToList()) HiddenSince[pid] = HiddenSince[pid] with { Busy = 0 };
        SettingChanged?.Invoke();
    }

    /// One check (ViewManager's timer, once a second). held: pid → the windows Focus holds for it,
    /// given back ones left out. showingAll: Show all windows is on, so every window may be up. slow: the
    /// processes with a window in the view a minimised or tray-hidden view window shows (SlowDelayMs).
    /// Cheap on most ticks: pid, name (usually one process list a second; more for a pid not in it, and one per
    /// waiting record every 5 s) and IsWindowVisible of the held windows. EnumWindows and the audio sessions run only
    /// when some process is due, and every 5 s while one is throttled. With the setting off no window is asked: processes are only put back.
    public static void Tick(Dictionary<uint, List<IntPtr>> held, bool showingAll, HashSet<uint> slow)
    {
        var now = Environment.TickCount64;
        if (EfficiencyRule.ThrottledCheckDue(Waiting.Count, now, _waitingCheckedAt))
        {
            _waitingCheckedAt = now;
            var waited = Waiting.Values.ToList();
            foreach (var rec in waited) TryBack(rec, "left by the last run");
            if (Waiting.Count != waited.Count) Persist();
        }
        if (!Settings.Current.SaveBackgroundPower) { RestoreThrottled("setting off"); return; }
        foreach (var pid in Throttled.Keys.Where(p => !held.ContainsKey(p)).ToList()) Lift(pid, "no window left in Focus");
        foreach (var pid in HiddenSince.Keys.Where(p => !held.ContainsKey(p)).ToList()) HiddenSince.Remove(pid);
        foreach (var pid in LiftedAt.Keys.Where(p => !held.ContainsKey(p)).ToList()) LiftedAt.Remove(pid);
        Refused.RemoveWhere(r => !held.ContainsKey(r.Pid));
        foreach (var rec in Throttled.Values.Where(r => Settings.Current.IsIgnored(r.Name)).ToList()) InUse(rec.Pid, "added to the ignored apps");
        if (held.Count == 0) return;

        // A process with one of its held windows up is busy. The rest wait out the delay; only those then
        // due (and not already refused) are looked at closer.
        var due = new List<uint>();
        foreach (var (pid, windows) in held)
        {
            // A listed process, or one with no held window left, counts as busy too.
            var look = showingAll ? EfficiencyRule.HeldLook.Shown
                : EfficiencyRule.Held(List, pid, windows, Native.GetPid, Exe, Native.IsWindowVisible);
            if (look != EfficiencyRule.HeldLook.Hidden)
            {
                InUse(pid, showingAll ? "show all windows" : look switch
                {
                    EfficiencyRule.HeldLook.HandsOff => "on the Hands off list",
                    EfficiencyRule.HeldLook.Gone => "its windows in Focus are gone",
                    _ => "a window is on screen",
                });
                continue;
            }
            if (Throttled.ContainsKey(pid) || Waiting.ContainsKey(pid)) continue;
            if (!HiddenSince.TryGetValue(pid, out var hidden))
            {
                HiddenSince[pid] = new(now, MaySlow(pid, windows) ? Native.GetProcessStartTime(pid) : 0, 0);
                continue;
            }
            if (!EfficiencyRule.IsDue(now, hidden.Since, slow.Contains(pid), LiftedAt.TryGetValue(pid, out var l) ? l : null, hidden.Busy)) continue;
            if (Refused.Contains((pid, hidden.Start))) continue; // Explorer, Outlook, elevated...
            due.Add(pid);
        }
        var checkThrottled = EfficiencyRule.ThrottledCheckDue(Throttled.Count, now, _throttledCheckedAt);
        if (due.Count == 0 && !checkThrottled) return;

        // Any other window one of these has on screen (not one Focus holds) counts too. Other processes' windows
        // can't change the answer, so they're left out by their pid alone.
        var wanted = due.Concat(checkThrottled ? Throttled.Keys.Where(held.ContainsKey) : []).ToHashSet();
        var visible = EfficiencyRule.InUse(Native.TopDown(), wanted, held, List, Native.GetPid, Exe, Native.IsWindowVisible);
        HashSet<uint>? audio = null; // asked only when needed
        if (checkThrottled)
        {
            _throttledCheckedAt = now;
            // A throttled process that starts playing sound (the next track, a call) is working: let it go (Audio
            // lifts it when an answer lands).
            foreach (var pid in Throttled.Keys.Where(visible.Contains).ToList()) InUse(pid, "a window is on screen");
            if ((audio = Audio(held, now)) != null) LiftPlaying(audio);
        }
        foreach (var pid in due)
        {
            var hidden = HiddenSince[pid];
            // In use (another window on screen, sound): the delay starts over, longer each time. So does one that
            // mustn't be opened, before the sound sessions are asked: they aren't checked against the list yet.
            if (visible.Contains(pid) || !MaySlow(pid, held[pid])) { HiddenSince[pid] = hidden with { Since = now, Busy = hidden.Busy + 1 }; continue; }
            audio ??= Audio(held, now);
            if (audio == null)
            {
                // Being asked: decided at a later tick, with the answer. Failing: backs off like a busy one, so no
                // window walk runs every tick for it (sweep 3, 2).
                if (AudioFailing(now)) HiddenSince[pid] = hidden with { Since = now, Busy = hidden.Busy + 1 };
                continue;
            }
            if (audio.Contains(pid)) { HiddenSince[pid] = hidden with { Since = now, Busy = hidden.Busy + 1 }; continue; }
            // Keyed as TryThrottle keyed Refused, so a refused process is skipped from the next tick on. One it
            // can't try now (listed, no name, no window or in Waiting) backs off like a busy one, and is tried again.
            HiddenSince[pid] = TryThrottle(pid, held[pid]) is { } start ? hidden with { Start = start }
                : hidden with { Since = now, Busy = hidden.Busy + 1 };
        }
    }

    /// A window of pid is being shown (by Focus or by the app): lift its efficiency mode now and start
    /// the delay over.
    public static void InUse(uint pid, string why)
    {
        HiddenSince.Remove(pid);
        Lift(pid, why);
    }

    /// EVENT_OBJECT_SHOW, if EventRules.Decide lets it through (it may be asked, and isn't a child window): a watched
    /// process showing a top-level window is in use. Only its window is asked that, after one more Hands off check.
    public static void WindowShown(IntPtr hwnd)
    {
        if (Throttled.Count == 0 && HiddenSince.Count == 0) return;
        var pid = Native.GetPid(hwnd);
        if (!Throttled.ContainsKey(pid) && !HiddenSince.ContainsKey(pid)) return;
        if (EfficiencyRule.ShownCounts(HandsOff.LookPid(pid, 0), () => GetAncestor(hwnd, GA_PARENT) == GetDesktopWindow()))
            InUse(pid, "it showed a window");
    }

    static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost",
        "dwm", "explorer", "sihost", "ctfmon", "fontdrvhost", "taskhostw", "RuntimeBroker", "dllhost",
        "ApplicationFrameHost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp",
        "TextInputHost", "LockApp", "SystemSettings", "conhost", "audiodg", "consent", "msedgewebview2",
        // Focus talks to Outlook over COM for the email panel; a throttled Outlook would answer slowly.
        "outlook", "olk",
        // Work while nobody looks at them: remote desktops and virtual machines.
        "mstsc", "msrdc", "vmware", "vmware-vmx", "VirtualBoxVM", "vmconnect",
        "AnyDesk", "TeamViewer", "vncviewer", "tvnviewer",
    };

    /// The start time it read (the Refused key), or null if the process mustn't be opened (MaySlow) or is in Waiting (ReadLate may have just added it).
    static long? TryThrottle(uint pid, List<IntPtr> windows)
    {
        if (Waiting.ContainsKey(pid) || Exe(pid) is not { } exe || !MaySlow(pid, windows)) return null;
        var start = Native.GetProcessStartTime(pid);
        if (Refused.Contains((pid, start))) return start;
        var name = EfficiencyRule.AppName(exe);
        var why = WhyNot(pid, name) ?? OpenAndThrottle(pid, start, name);
        if (why == null) return start;
        Refused.Add((pid, start));
        Store.Log($"efficiency: leaving [{name}] {pid} alone: {why}");
        return start;
    }

    static string? WhyNot(uint pid, string name)
    {
        if (pid <= 4 || pid == Environment.ProcessId) return "Focus or the system";
        if (SystemNames.Contains(name)) return "a system or excluded process";
        if (Settings.Current.IsIgnored(name)) return "on the Don't add automatically list";
        if (!ProcessIdToSessionId(pid, out var session) || !ProcessIdToSessionId((uint)Environment.ProcessId, out var mine) || session != mine)
            return "another session";
        if (Native.OutranksFocus(pid) != false) return "higher or unknown integrity level";
        if (Native.IsElevated(pid)) return "elevated";
        return null;
    }

    /// Null on success, and the handle is kept (ThrottledProcess.Handle).
    static string? OpenAndThrottle(uint pid, long start, string name)
    {
        var h = OpenProcess(Rights, false, pid);
        var why = h.IsInvalid ? "can't open it" : start == 0 || StartOf(h) != start ? "its start time changed or can't be read"
            : Throttle(h, pid, start, name);
        if (why != null) h.Dispose();
        return why;
    }

    /// Records, then changes. Null on success, else why nothing was changed.
    static string? Throttle(SafeProcessHandle h, uint pid, long start, string name)
    {
        if (IsProcessCritical(h, out var critical) && critical) return "a critical process";
        var state = new PowerThrottlingState { Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION };
        if (!GetProcessInformation(h, ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottlingState>()))
            return $"can't read its power throttling ({Marshal.GetLastWin32Error()})";
        if ((state.ControlMask & EXECUTION_SPEED) != 0) return "it already sets its own power throttling";

        var rec = new ThrottledProcess
        {
            Pid = pid, ProcessStart = start, Name = name,
            ControlMask = state.ControlMask, StateMask = state.StateMask, Handle = h,
        };
        Throttled[pid] = rec;
        // Never change what can't be put back after a kill.
        if (!Persist()) { Throttled.Remove(pid); return "can't save efficiency.json"; }

        var eco = state;
        eco.ControlMask |= EXECUTION_SPEED;
        eco.StateMask |= EXECUTION_SPEED;
        if (!SetProcessInformation(h, ProcessPowerThrottling, ref eco, Marshal.SizeOf<PowerThrottlingState>()))
        {
            var err = Marshal.GetLastWin32Error();
            Throttled.Remove(pid);
            Persist();
            return $"setting EcoQoS failed ({err})";
        }
        Store.Log($"efficiency on [{name}] {pid}: every window it has is in a view not on screen " +
            $"(was throttling control 0x{state.ControlMask:X} state 0x{state.StateMask:X})");
        return null;
    }

    /// A restore that failed keeps its record (and the file entry), so the next check, Quit or the next
    /// start tries again; after MaxRetries, or once the process has ended, it's dropped.
    static void Lift(uint pid, string why)
    {
        if (!Throttled.TryGetValue(pid, out var rec)) return;
        TryBack(rec, why);
        if (Throttled.ContainsKey(pid)) return;
        LiftedAt[pid] = Environment.TickCount64;
        Persist();
    }

    /// One try at putting rec back. A failure is kept (up to MaxRetries): in Throttled, or in Waiting if it has no
    /// handle. So is one that mustn't be opened now. Otherwise its handle closes. The caller saves the file.
    static void TryBack(ThrottledProcess rec, string why)
    {
        var result = Restored.Failed;
        try { result = Restore(rec, why); }
        catch (Exception ex) { Store.Log($"efficiency off [{rec.Name}] {rec.Pid} failed: {ex.Message}"); }
        Throttled.Remove(rec.Pid);
        var waited = Waiting.Remove(rec.Pid);
        if (result == Restored.Waiting)
        {
            Waiting[rec.Pid] = rec;
            if (!waited) Store.Log($"efficiency off [{rec.Name}] {rec.Pid} waits: it's on the Hands off list or its name can't be read, so it isn't opened");
        }
        else if (result == Restored.Failed && !GiveUp(rec)) (rec.Handle == null ? Waiting : Throttled)[rec.Pid] = rec;
        else rec.Handle?.Dispose();
    }

    /// Put every throttled process back (Quit, logoff, exit), and look at the waiting ones once more. Failures
    /// (up to MaxRetries, as for Lift) and waiting ones stay in the file for the next start.
    public static void RestoreAll(string why)
    {
        var waiting = Waiting.Values.ToList();
        foreach (var rec in waiting) TryBack(rec, why);
        RestoreThrottled(why);
        if (waiting.Count > 0) Persist();
    }

    /// Put every throttled process back (the setting is off, or RestoreAll).
    static void RestoreThrottled(string why)
    {
        HiddenSince.Clear();
        if (Throttled.Count == 0) return;
        foreach (var rec in Throttled.Values.ToList()) TryBack(rec, why);
        Persist();
    }

    enum Restored { Done, Gone, Failed, Waiting }

    /// Counts a failed restore; true (logged) once MaxRetries is reached and the record is dropped.
    static bool GiveUp(ThrottledProcess rec)
    {
        if (++rec.Retries < MaxRetries) return false;
        Store.Log($"efficiency off [{rec.Name}] {rec.Pid}: gave up after {MaxRetries} tries; it stays in efficiency mode until it exits");
        return true;
    }

    /// Crash handlers, any thread: Win32 only, no locks, no file IO. It uses the handles Focus kept; a record
    /// without one gets Restore's checks, with a process list read just then. The file stays, and the next start
    /// skips what's already back (Restore only acts on a process still in the state Focus left).
    public static void EmergencyRestore()
    {
        foreach (var rec in _snapshot)
        {
            try { Restore(rec, "crash", log: false); } catch { /* keep going */ }
        }
    }

    /// Back to the recorded state, but only if the process is the same one and still as Focus left it.
    /// Only the EXECUTION_SPEED bits are put back; any other bit the app changed meanwhile stays.
    static Restored Restore(ThrottledProcess rec, string why, bool log = true)
    {
        // Nothing to put back (sweep3 finding 5): said once, so the log shows the throttle ended.
        Restored Gone()
        {
            if (log) Store.Log($"efficiency off [{rec.Name}] {rec.Pid}: {why} (the process ended or its pid is another app's now)");
            return Restored.Gone;
        }
        var h = rec.Handle;
        if (h == null)
        {
            // The last run's: never opened while listed or without a name, nor if another app has its pid now.
            var go = EfficiencyRule.MayReopen(List, HandsOff.Snapshot(), rec.Pid, rec.Name);
            if (go != EfficiencyRule.Reopen.Open) return go == EfficiencyRule.Reopen.Gone ? Gone() : Restored.Waiting;
            h = OpenProcess(Rights, false, rec.Pid);
            var err = Marshal.GetLastWin32Error();
            var start = h.IsInvalid ? 0 : StartOf(h);
            if (start == 0 || start != rec.ProcessStart)
            {
                h.Dispose();
                if (start != 0) return Gone(); // another process of the same app
                if (log) Store.Log($"efficiency off [{rec.Name}] {rec.Pid} failed: can't open it or read its start time ({err})");
                return Restored.Failed;
            }
            rec.Handle = h; // for the next try, if this one fails
        }
        if (GetExitCodeProcess(h, out var code) && code != STILL_ACTIVE) return Gone();
        var state = new PowerThrottlingState { Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION };
        var size = Marshal.SizeOf<PowerThrottlingState>();
        if (!GetProcessInformation(h, ProcessPowerThrottling, ref state, size))
        {
            if (log) Store.Log($"efficiency off [{rec.Name}] {rec.Pid} failed: can't read it ({Marshal.GetLastWin32Error()})");
            return Restored.Failed;
        }
        if ((state.ControlMask & EXECUTION_SPEED) == 0 || (state.StateMask & EXECUTION_SPEED) == 0)
        {
            if (log) Store.Log($"efficiency off [{rec.Name}] {rec.Pid}: {why} (EcoQoS was changed by someone else: left as it is)");
            return Restored.Done;
        }
        var back = new PowerThrottlingState
        {
            Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = (state.ControlMask & ~EXECUTION_SPEED) | (rec.ControlMask & EXECUTION_SPEED),
            StateMask = (state.StateMask & ~EXECUTION_SPEED) | (rec.StateMask & EXECUTION_SPEED),
        };
        if (!SetProcessInformation(h, ProcessPowerThrottling, ref back, size))
        {
            if (log) Store.Log($"efficiency off [{rec.Name}] {rec.Pid} failed: {why} ({Marshal.GetLastWin32Error()}); try {rec.Retries + 1}");
            return Restored.Failed;
        }
        if (log) Store.Log($"efficiency off [{rec.Name}] {rec.Pid}: {why}");
        return Restored.Done;
    }

    static bool Persist()
    {
        _snapshot = [.. Throttled.Values, .. Waiting.Values];
        // The start couldn't read the file: the last run's throttled processes may be in it. Never written over
        // until a read works; then its records join (ReadLate).
        if (!FileGate.MayWrite(ReadLate)) { Store.Log("save efficiency.json skipped: it still can't be read, so it isn't written over"); return false; }
        _snapshot = [.. Throttled.Values, .. Waiting.Values]; // again: ReadLate may have added the last run's records
        try
        {
            if (_snapshot.Length == 0) { if (File.Exists(FilePath)) File.Delete(FilePath); }
            else SafeFile.WriteAtomic(FilePath, JsonSerializer.Serialize(_snapshot), WindowGuard.SaveTries);
            return true;
        }
        catch (Exception ex) { Store.Log($"save efficiency.json failed: {ex.Message}"); return false; }
    }

    /// At start, before anything is attached: put back every process a crashed or killed Focus left
    /// throttled (the same process, still as it was left).
    static readonly ReadGate FileGate = new();
    static ThrottledProcess[] Parse(string text) => [.. (JsonSerializer.Deserialize<ThrottledProcess?[]>(text) ?? []).OfType<ThrottledProcess>()];

    /// One more try at an efficiency.json the start couldn't read: its records wait, and the next check puts them
    /// back (there's no handle to them, so they can't just stay throttled). Only Persist calls it (from the UI thread, as RestoreOrphans).
    static ReadOutcome ReadLate()
    {
        var r = SafeFile.Read(FilePath, Parse);
        if (r.Outcome == ReadOutcome.Ok)
        {
            foreach (var rec in r.Value!) if (!Throttled.ContainsKey(rec.Pid)) Waiting.TryAdd(rec.Pid, rec);
            Store.Log($"efficiency.json read at last: {r.Value!.Length} records from the last run joined");
        }
        else if (r.Outcome == ReadOutcome.Bad) { Store.Log($"efficiency.json read at last but doesn't parse, kept as .bad: {r.Error}"); Store.KeepBadCopy(FilePath); }
        return r.Outcome;
    }

    public static void RestoreOrphans()
    {
        // An IO error (antivirus, backup) is retried and never counts as bad JSON: the file stays for a later read.
        var r = SafeFile.Read(FilePath, Parse, tries: 4, waitMs: 250);
        FileGate.Started(r.Outcome);
        if (r.Outcome == ReadOutcome.Unreadable) { Store.Log($"efficiency.json couldn't be read after 4 tries, left as it is and not written over until it can be read: {r.Error}"); return; }
        if (r.Outcome == ReadOutcome.Bad)
        {
            Store.Log($"efficiency.json unreadable, kept as .bad: {r.Error}");
            Store.KeepBadCopy(FilePath);
            return;
        }
        if (r.Outcome == ReadOutcome.Missing) return;
        var saved = r.Value;
        // One try each here. One that can't or mustn't be opened waits. Any other failure is retried like any other
        // throttled process (it's lifted once nothing of it is in Focus, at the first check).
        foreach (var rec in saved ?? []) TryBack(rec, "left by the last run");
        Persist();
    }

    // ───────────── Win32 ─────────────

    const uint PROCESS_SET_INFORMATION = 0x0200, PROCESS_QUERY_INFORMATION = 0x0400, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint Rights = PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, STILL_ACTIVE = 259;
    const int ProcessPowerThrottling = 4; // PROCESS_INFORMATION_CLASS
    const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1, EXECUTION_SPEED = 0x1;
    const uint GA_PARENT = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct PowerThrottlingState
    {
        public uint Version, ControlMask, StateMask;
    }

    /// When the process h is open to was created (as Native.GetProcessStartTime), or 0.
    static long StartOf(SafeProcessHandle h) => GetProcessTimes(h, out var created, out _, out _, out _) ? created : 0;

    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(SafeProcessHandle h, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessInformation(SafeProcessHandle h, int cls, ref PowerThrottlingState info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetProcessInformation(SafeProcessHandle h, int cls, ref PowerThrottlingState info, int size);
    [DllImport("kernel32.dll")] static extern bool IsProcessCritical(SafeProcessHandle h, out bool critical);
    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
}

public sealed partial class ViewManager
{
    DispatcherTimer? _efficiencyTimer;

    /// Once a second while Focus holds a window (or a process is still throttled), stopped otherwise:
    /// each held window's pid, name and visibility, plus EnumWindows and the audio sessions only when some process
    /// is due or every 5 s while one is throttled (Efficiency.Tick). Showing a window lifts efficiency mode
    /// at once (Efficiency.InUse). Attaching a window starts it again (EfficiencyWatch).
    void StartEfficiency()
    {
        Efficiency.SettingChanged = EfficiencyTick;
        _efficiencyTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _efficiencyTimer.Tick += (_, _) => EfficiencyTick();
        _efficiencyTimer.Start();
    }

    /// A window was attached: make sure the check runs.
    void EfficiencyWatch()
    {
        if (_efficiencyTimer is { IsEnabled: false } t && !Quitting && Settings.Current.SaveBackgroundPower) t.Start();
    }

    void EfficiencyTick()
    {
        if (Quitting) return; // ReleaseAll put everything back
        try
        {
            var held = new Dictionary<uint, List<IntPtr>>();
            var slow = new HashSet<uint>();
            foreach (var ws in Views)
            {
                // The view its window shows, while that window is minimised or in the tray.
                // A parked one counts as hidden (Decision 17): the usual delay, not the slow one.
                var away = !ws.Parked && HostWindowOf(ws) is { } host && host.View == ws
                    && (!host.IsVisible || host.WindowState == System.Windows.WindowState.Minimized);
                foreach (var t in ws.Tabs.OfType<WindowTab>())
                {
                    if (t.Released || !_attached.Contains(t.Hwnd)) continue;
                    if (!held.TryGetValue(t.Saved.Pid, out var list)) held[t.Saved.Pid] = list = new();
                    list.Add(t.Hwnd);
                    if (away && ShownRules.Shows(ws, t)) slow.Add(t.Saved.Pid);
                }
            }
            Efficiency.Tick(held, ShowingAll, slow);
            // Nothing to look at: stop until a window is attached or the setting is turned on.
            if (_efficiencyTimer is { } timer)
                timer.IsEnabled = EfficiencyRule.KeepChecking(Settings.Current.SaveBackgroundPower, held.Count, Efficiency.ThrottledCount);
        }
        catch (Exception ex) { Store.Log($"efficiency check failed: {ex}"); }
    }
}
