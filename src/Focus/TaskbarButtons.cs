using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace FocusApp;

/// Taskbar buttons for windows Focus gives back. Explorer drops a window's button while Focus owns it,
/// and only adds it again when it notices the window is unowned again (usually when it is shown or its
/// owner changes). A window given back while visible gets no show, so Focus asks for the button
/// explicitly with ITaskbarList::AddTab: Explorer ignores a request for a window that already has one,
/// and a hidden window gets no button (it gets one when it is shown).
///
/// AddTab talks to Explorer, which can hang, so every call runs on a worker thread of its own (an STA,
/// which owns the COM object, made once at startup: Warm) and the caller waits a bounded time. No request
/// is ever dropped: one the caller stopped waiting for stays queued and runs as soon as Explorer answers.
/// A window queued twice gets one AddTab.
///
/// Known limit: an app that removed its own button with ITaskbarList::DeleteTab gets one back. Whether
/// a window really has a button can't be read cheaply when it joins (only through UI Automation).
public static class TaskbarButtons
{
    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);
    }

    static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");

    /// Add's note for a window still hidden: Explorer adds the button when it shows.
    public const string WhenShown = "taskbar: added when it shows";
    const string Added = "taskbar: button re-added";
    /// AddMany's note when its wait ran out: the request stays queued and runs when Explorer answers.
    public const string Queued = "taskbar: queued (Explorer slow), re-added when it answers";

    /// How long one give-back waits for Explorer (grey ✕, drag-out, each window at Quit or logoff).
    public const int WaitMs = 250;

    /// The taskbar's own rule: WS_EX_APPWINDOW always gets a button, even on an owned window (apps that
    /// keep their main window under a hidden owner); otherwise a top-level window with no owner that
    /// isn't a tool window. Used when a window joins (did it have one?) and when it goes back (should it
    /// have one now, with its original owner restored?).
    public static bool Qualifies(IntPtr h, bool mustBeVisible = true)
    {
        if (!Native.IsWindow(h) || (mustBeVisible && !Native.IsWindowVisible(h))) return false;
        var ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
        if ((ex & Native.WS_EX_APPWINDOW) != 0) return true;
        if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return false;
        return (ex & Native.WS_EX_TOOLWINDOW) == 0;
    }

    /// Ask Explorer for h's button, waiting at most WaitMs. Only for a window that had one when it joined
    /// (hadButton) and qualifies now. Returns what happened, for debug.log. Never throws.
    public static string Add(IntPtr h, bool hadButton) => AddMany([(h, hadButton)], WaitMs)[0];

    /// Add for several windows at once, waiting at most ms in all. One note per window.
    /// waitBehind: wait even when an earlier request is still running (Quit's last pass, which covers them).
    public static string[] AddMany(IReadOnlyList<(IntPtr Hwnd, bool HadButton)> windows, int ms, bool waitBehind = false)
    {
        var notes = new string[windows.Count];
        var ask = new List<int>();
        for (var i = 0; i < windows.Count; i++)
        {
            try
            {
                var (h, had) = windows[i];
                if (!had) notes[i] = "taskbar: none (had no button before Focus)";
                else if (!Native.IsWindow(h)) notes[i] = "taskbar: window gone";
                else if (!Qualifies(h, mustBeVisible: false)) notes[i] = "taskbar: none (owned or a tool window now)";
                else if (!Native.IsWindowVisible(h)) notes[i] = WhenShown;
                else ask.Add(i);
            }
            catch (Exception ex) { notes[i] = $"taskbar: check failed: {ex.Message}"; }
        }
        if (ask.Count == 0) return notes;
        try
        {
            // An earlier request still running means Explorer is slow: queue without waiting, so a hung
            // Explorer costs Quit or logoff one wait, not one per window. The last pass waits for them all.
            var busy = Volatile.Read(ref _lastJob) is { } last && !last.Done.IsSet;
            var job = Post([.. ask.Select(i => windows[i].Hwnd)]);
            var done = job.Done.Wait(busy && !waitBehind ? 0 : ms);
            for (var k = 0; k < ask.Count; k++) notes[ask[k]] = done ? job.Notes[k] : Queued;
        }
        catch (Exception ex) { foreach (var i in ask) notes[i] = $"taskbar: re-add failed: {ex.Message}"; }
        return notes;
    }

    /// The crash path: no logging there (no file IO), and none of Focus's locks (only the queue's own
    /// brief internal one).
    public static void AddAll(IReadOnlyList<(IntPtr Hwnd, bool HadButton)> windows, int ms)
    {
        try { AddMany(windows, ms, waitBehind: true); } catch { /* given back already; only their buttons may be missing */ }
    }

    sealed class Job(IntPtr[] windows, long seq)
    {
        public readonly IntPtr[] Windows = windows;
        /// Its place in posting order (_posted when it was queued).
        public readonly long Seq = seq;
        public readonly string[] Notes = new string[windows.Length];
        public readonly ManualResetEventSlim Done = new();
    }

    static readonly BlockingCollection<Job> Jobs = new();
    static Thread? _worker;
    static long _posted;
    static Job? _lastJob;
    static ITaskbarList? _list; // the worker's only
    static int _resetList;
    /// The worker's only: per window, _posted when its last AddTab that added a button started, and its note. A job
    /// posted before that AddTab started is covered by it (the same window queued twice).
    static readonly Dictionary<IntPtr, (long At, string Note)> _lastAdd = [];

    /// Explorer restarted (TaskbarCreated): drop the cached ITaskbarList on the worker so the next AddTab binds to the new taskbar.
    public static void Reset() => Interlocked.Exchange(ref _resetList, 1);

    /// At startup: start the worker and make the COM object there, so the first give-back doesn't pay
    /// for CoCreateInstance and HrInit.
    public static void Warm()
    {
        try { StartWorker(); } catch { /* the first give-back tries again */ }
    }

    static void StartWorker()
    {
        if (Volatile.Read(ref _worker) != null) return;
        var t = new Thread(Work) { IsBackground = true, Name = "Focus taskbar buttons" };
        t.SetApartmentState(ApartmentState.STA);
        if (Interlocked.CompareExchange(ref _worker, t, null) == null) t.Start();
    }

    /// Queue these windows for the worker (started on first use). Never refused.
    static Job Post(IntPtr[] windows)
    {
        StartWorker();
        var job = new Job(windows, Interlocked.Increment(ref _posted));
        Jobs.Add(job);
        Volatile.Write(ref _lastJob, job);
        return job;
    }

    static void Work()
    {
        EnsureList(); // Warm
        foreach (var job in Jobs.GetConsumingEnumerable())
        {
            for (var k = 0; k < job.Windows.Length; k++)
            {
                var h = job.Windows[k];
                if (PlacementRules.Covered(_lastAdd, h, job.Seq, out var note)) { job.Notes[k] = note; continue; }
                var at = Interlocked.Read(ref _posted);
                job.Notes[k] = AddNow(h);
                // Only a button really added covers the jobs queued meanwhile: one hidden (WhenShown) or
                // a failure leaves them to run, as the recheck that adds it.
                PlacementRules.Record(_lastAdd, h, at, job.Notes[k], added: job.Notes[k] == Added);
                // Forget windows that are gone, now and then: the map only needs the queued ones.
                if (_lastAdd.Count > 256)
                    foreach (var dead in _lastAdd.Keys.Where(x => !Native.IsWindow(x)).ToList()) _lastAdd.Remove(dead);
            }
            job.Done.Set();
        }
    }

    /// The COM object, made on the worker. Null (with the failure as note) if it couldn't be.
    static ITaskbarList? EnsureList(Action<string>? fail = null)
    {
        if (_list != null) return _list;
        try
        {
            var list = (ITaskbarList)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidTaskbarList, throwOnError: true)!)!;
            var init = list.HrInit();
            if (init < 0) { Marshal.ReleaseComObject(list); fail?.Invoke($"taskbar: HrInit failed 0x{init:X8}"); return null; }
            return _list = list;
        }
        catch (Exception ex) { fail?.Invoke($"taskbar: re-add failed: {ex.Message}"); return null; }
    }

    static readonly uint OurPid = (uint)Environment.ProcessId;

    /// On the worker, just before AddTab: the window may have changed while the request was queued (given
    /// back, then dragged into Focus again, say), so the checks run again and a window Focus owns is skipped.
    static string AddNow(IntPtr h)
    {
        try
        {
            if (!Native.IsWindow(h)) return "taskbar: window gone";
            var owner = Native.GetWindow(h, Native.GW_OWNER);
            if (owner != IntPtr.Zero && Native.GetPid(owner) == OurPid) return "taskbar: none (Focus holds it again)";
            if (!Qualifies(h, mustBeVisible: false)) return "taskbar: none (owned or a tool window now)";
            if (!Native.IsWindowVisible(h)) return WhenShown;
            if (Interlocked.Exchange(ref _resetList, 0) != 0) Drop();
            string? why = null;
            if (EnsureList(note => why = note) is not { } list) return why ?? "taskbar: re-add failed";
            var hr = list.AddTab(h);
            if (hr < 0) { Drop(); return $"taskbar: AddTab failed 0x{hr:X8}"; }
            return Added;
        }
        catch (Exception ex)
        {
            Drop(); // Explorer restarted, say: the next call makes a new one
            return $"taskbar: re-add failed: {ex.Message}";
        }
    }

    static void Drop()
    {
        try { if (_list != null) Marshal.ReleaseComObject(_list); } catch { }
        _list = null;
    }
}
