using System.Runtime.InteropServices;
using System.Windows.Threading;
using FocusApp.Outlook;

namespace FocusApp;

/// Build plan 5: the file behind an Excel workbook or Word document window, asked of the app that already
/// shows it. Never starts Excel or Word: the window's own object model comes from AccessibleObjectFromWindow
/// on its document pane (EXCEL7 / _WwG), so the right instance answers even when several run. Every COM
/// reference is released before the call returns, so Focus never keeps the app alive. Calls run on one STA
/// thread with Outlook's retry filter: a busy app (editing a cell, a dialog open) can't stall the UI.
public static class OfficeDocs
{
    const uint OBJID_NATIVEOM = 0xFFFFFFF0;
    static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");

    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid,
        [MarshalAs(UnmanagedType.IDispatch)] out object? obj);

    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, Native.EnumWindowsProc cb, IntPtr lParam);

    public static bool IsExcel(string process) => process.Equals("EXCEL", StringComparison.OrdinalIgnoreCase);
    public static bool IsWord(string process) => process.Equals("WINWORD", StringComparison.OrdinalIgnoreCase);
    public static bool Handles(string process) => IsExcel(process) || IsWord(process);

    static Dispatcher? _com;
    static readonly object Gate = new();
    static readonly OfficeHangRule Hang = new(); // under Gate

    static Dispatcher Com
    {
        get
        {
            lock (Gate)
            {
                if (_com != null) return _com;
                using var ready = new ManualResetEventSlim();
                var t = new Thread(() =>
                {
                    OutlookCom.RegisterMessageFilter(); // retries calls a busy Excel or Word rejects, for ~5 s
                    _com = Dispatcher.CurrentDispatcher;
                    _com.UnhandledException += (_, e) => { Store.Log($"[office] unhandled: {e.Exception}"); e.Handled = true; };
                    ready.Set();
                    Dispatcher.Run();
                    // Run only ends after Abandon: this given-up thread got its answer at last.
                    lock (Gate) Hang.AbandonedEnded();
                })
                { IsBackground = true, Name = "Focus Office COM" };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                ready.Wait();
                return _com!;
            }
        }
    }

    /// How long one call may take. A hung app ("Not Responding") blocks the thread until it answers, so
    /// after this the thread is given up and later calls get a fresh one.
    static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(5);

    /// The window's full path (a URL for OneDrive/SharePoint files), "" for a document never saved, or null
    /// when the app couldn't be asked in time (busy, hung, elevated, not a document window).
    public static async Task<string?> PathAsync(IntPtr hwnd, string process) =>
        (await ReadAsync(hwnd, process).ConfigureAwait(false)).Path;

    /// PathAsync, and whether the call timed out (the app hung): such a window isn't worth asking again soon.
    /// A call skipped because the app is cooling down from an earlier hang (or too many threads are stuck)
    /// isn't a timeout: Path is null and TimedOut false, so the caller may ask again later.
    public static Task<(string? Path, bool TimedOut)> ReadAsync(IntPtr hwnd, string process) =>
        OnCom(hwnd, "path", () => Read(hwnd, process));

    /// Park (Decision 17): the window's document has no unsaved changes, and its full path (as PathAsync).
    /// Saved is null when the app couldn't be asked in time, or it isn't a document window.
    public static async Task<(bool? Saved, string? Path)> SavedAsync(IntPtr hwnd, string process)
    {
        var (r, _) = await OnCom<(bool?, string?)?>(hwnd, "saved", () =>
            WithDoc(hwnd, process, d => ((bool?)(bool)d.Saved, (string?)((string?)d.Path is { Length: > 0 } ? (string)d.FullName : ""))));
        return r ?? (null, null);
    }

    /// Closes only the Excel workbook shown by hwnd when the Excel process has more than one workbook open,
    /// so closing a visible tab doesn't quit Excel and close hidden workbooks in other views.
    /// Returns true if COM handled the close (including when the user cancels a "Save changes?" prompt or
    /// the prompt stays open past CallLimit), or false when CloseAsk should fall back to posting a window
    /// close (only one workbook open, COM resolution failed, Excel hung before Close, or cooldown active).
    public static async Task<bool> TryCloseWorkbookAsync(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        lock (Gate)
            if (!Hang.MayAsk(pid, Environment.TickCount64)) return false;
        var com = Com;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var closeInvoked = 0;
        _ = com.BeginInvoke(() =>
        {
            Volatile.Write(ref started, 1);
            try { tcs.SetResult(TryCloseWorkbookOnCom(hwnd, () => Volatile.Write(ref closeInvoked, 1))); }
            catch (Exception ex)
            {
                Store.Log($"[office] close of {hwnd}: {ex.GetType().Name}: {ex.Message}");
                tcs.SetResult(Volatile.Read(ref closeInvoked) == 1);
            }
        });
        try { return await tcs.Task.WaitAsync(CallLimit).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            var invoked = Volatile.Read(ref closeInvoked) == 1;
            var hung = Volatile.Read(ref started) == 1 && !invoked;
            Abandon(com);
            if (hung) lock (Gate) Hang.Hung(pid, Environment.TickCount64);
            Store.Log($"[office] close of {hwnd} (pid {pid}): no answer in {CallLimit.TotalSeconds:0} s, COM thread replaced"
                + (invoked ? " (workbook Close already invoked; save prompt likely open)"
                    : hung ? $", not asked again for {OfficeHangRule.CooldownMs / 1000} s"
                    : " (queued behind another call)"));
            return invoked;
        }
    }

    static bool TryCloseWorkbookOnCom(IntPtr hwnd, Action onCloseInvoked)
    {
        if (!Native.IsWindow(hwnd)) return false;
        var pane = FindChild(hwnd, "EXCEL7");
        if (pane == IntPtr.Zero) return false;
        var iid = IID_IDispatch;
        if (AccessibleObjectFromWindow(pane, OBJID_NATIVEOM, ref iid, out var win) != 0 || win == null) return false;
        object? wbObj = null, appObj = null, booksObj = null;
        try
        {
            dynamic w = win;
            wbObj = w.Parent; // Excel's Window.Parent is its Workbook
            if (wbObj == null) return false;
            dynamic wb = wbObj;
            appObj = wb.Application;
            if (appObj == null) return false;
            dynamic app = appObj;
            booksObj = app.Workbooks;
            if (booksObj == null) return false;
            dynamic books = booksObj;
            int count = (int)books.Count;
            if (count <= 1) return false;
            onCloseInvoked();
            try
            {
                wb.Close();
            }
            catch (COMException ex)
            {
                // User cancelled Save prompt (e.g. RPC_E_CALL_REJECTED / 0x800A03EC):
                // workbook close was already requested, so do not fall back to posting a window close.
                Store.Log($"[office] close of {hwnd}: COMException (0x{ex.HResult:X8}): {ex.Message}");
            }
            return true;
        }
        finally
        {
            OutlookCom.FinalRelease(booksObj);
            OutlookCom.FinalRelease(appObj);
            OutlookCom.FinalRelease(wbObj);
            OutlookCom.FinalRelease(win);
        }
    }

    /// Runs read on the Office COM thread, for at most CallLimit (then the thread is given up: TimedOut, for
    /// the call that was running; one queued behind it just gets no answer). An app that timed out isn't
    /// asked again for a while (OfficeHangRule), and neither is any app while too many given-up threads are
    /// still stuck: such a call returns at once with no answer, not TimedOut (nothing new hung).
    static async Task<(T? Value, bool TimedOut)> OnCom<T>(IntPtr hwnd, string what, Func<T?> read)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        lock (Gate)
            if (!Hang.MayAsk(pid, Environment.TickCount64)) return (default, false);
        var com = Com;
        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        _ = com.BeginInvoke(() =>
        {
            Volatile.Write(ref started, 1);
            try { tcs.SetResult(read()); }
            catch (Exception ex)
            {
                Store.Log($"[office] {what} of {hwnd}: {ex.GetType().Name}: {ex.Message}");
                tcs.SetResult(default);
            }
        });
        // ConfigureAwait(false): RefreshNow waits for these on the UI thread.
        try { return (await tcs.Task.WaitAsync(CallLimit).ConfigureAwait(false), false); }
        catch (TimeoutException)
        {
            // Only the call that was running is the hung app's; one queued behind it isn't.
            var hung = Volatile.Read(ref started) == 1;
            Abandon(com);
            if (hung) lock (Gate) Hang.Hung(pid, Environment.TickCount64);
            Store.Log($"[office] {what} of {hwnd} (pid {pid}): no answer in {CallLimit.TotalSeconds:0} s, COM thread replaced"
                + (hung ? $", not asked again for {OfficeHangRule.CooldownMs / 1000} s" : " (queued behind another call)"));
            return (default, hung);
        }
    }

    /// Stop using a stuck thread: the next call starts a new one. The stuck one ends once the app answers
    /// (anything still queued on it is dropped), releasing what it holds. Outlook's thread is separate.
    /// Counted (GaveUpThread) under the same lock as the swap and before the shutdown, so the thread's own
    /// AbandonedEnded can never come first. Nothing when another call gave it up already.
    static void Abandon(Dispatcher com)
    {
        lock (Gate)
        {
            if (_com != com) return;
            _com = null;
            Hang.GaveUpThread();
        }
        com.BeginInvokeShutdown(DispatcherPriority.Send);
    }

    static string? Read(IntPtr hwnd, string process) =>
        WithDoc(hwnd, process, d => { var folder = (string?)d.Path ?? ""; return folder.Length == 0 ? "" : (string)d.FullName; });

    /// f on the workbook or document the window shows (on the COM thread); default when it has none.
    static T? WithDoc<T>(IntPtr hwnd, string process, Func<dynamic, T> f)
    {
        if (!Native.IsWindow(hwnd)) return default;
        var excel = IsExcel(process);
        var pane = FindChild(hwnd, excel ? "EXCEL7" : "_WwG");
        if (pane == IntPtr.Zero) return default;
        var iid = IID_IDispatch;
        if (AccessibleObjectFromWindow(pane, OBJID_NATIVEOM, ref iid, out var win) != 0 || win == null) return default;
        object? doc = null;
        try
        {
            dynamic w = win;
            doc = excel ? w.Parent : w.Document; // Excel's Window.Parent is its Workbook
            return f(doc!);
        }
        finally
        {
            OutlookCom.FinalRelease(doc);
            OutlookCom.FinalRelease(win);
        }
    }

    static IntPtr FindChild(IntPtr parent, string cls)
    {
        var found = IntPtr.Zero;
        EnumChildWindows(parent, (h, _) =>
        {
            if (Native.GetClass(h) != cls) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// A workbook or document tab: read its path now, and again whenever its title changes (Save As
    /// renames the window).
    public static void Track(WindowTab tab)
    {
        if (!Handles(tab.Process)) return;
        Refresh(tab);
        var title = tab.Title;
        tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TabBase.Title) || tab.Title == title || tab.Released) return;
            title = tab.Title;
            Refresh(tab);
        };
    }

    static async void Refresh(WindowTab tab)
    {
        // An async void: anything that escapes would end Focus.
        try { if (await PathAsync(tab.Hwnd, tab.Process) is { } p) tab.FilePath = p.Length == 0 ? null : p; }
        catch (Exception ex) { Store.Log($"[office] path of a tab: {ex}"); }
    }

    /// Before the last save (Quit): every workbook and document tab's path again, waiting at most ms in all.
    /// A tab whose app doesn't answer in time keeps the path it had.
    public static void RefreshNow(IEnumerable<WindowTab> tabs, int ms)
    {
        var jobs = tabs.Where(t => !t.Released && Handles(t.Process))
            .Select(t => (Tab: t, Job: PathAsync(t.Hwnd, t.Process))).ToList();
        if (jobs.Count == 0) return;
        try { Task.WaitAll(jobs.Select(j => (Task)j.Job).ToArray(), ms); } catch (AggregateException) { }
        foreach (var (t, job) in jobs)
            if (job.IsCompletedSuccessfully && job.Result is { } p) t.FilePath = p.Length == 0 ? null : p;
    }

    static readonly HashSet<string> ExcelTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xls", ".xlsx", ".xlsm", ".xlsb", ".xlt", ".xltx", ".xltm", ".csv", ".ods",
        ".txt", ".tsv", ".prn", ".xml", ".htm", ".html", ".mht", ".mhtml",
    };
    static readonly HashSet<string> WordTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".dotm", ".rtf", ".odt",
        ".pdf", ".txt", ".xml", ".htm", ".html", ".mht", ".mhtml",
    };

    /// Only these are ever handed to Excel or Word: a file type that app opens (by extension), or an https
    /// link. Never anything with a quote, which could break out of the quoted argument, and never a network
    /// (UNC) path: opening one on restore would send the user's NTLM credentials to that host.
    public static bool CanOpen(string path, string process)
    {
        if (path.Contains('"') || SafeLinks.IsUncPath(path)) return false;
        if (path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return Uri.TryCreate(path, UriKind.Absolute, out _);
        try
        {
            return System.IO.Path.IsPathFullyQualified(path)
                && (IsWord(process) ? WordTypes : ExcelTypes).Contains(System.IO.Path.GetExtension(path));
        }
        catch (ArgumentException) { return false; }
    }

    /// Ask Excel or Word (the app the tab was in) to open the file, by its App Paths name, so a file type the
    /// user opens elsewhere (a .csv in Notepad) still opens there. Never the file's default app. False when it
    /// couldn't be started. Callers check CanOpen first.
    public static bool Launch(string path, string process)
    {
        if (!CanOpen(path, process)) return false;
        var app = IsWord(process) ? "winword.exe" : "excel.exe";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(app, $"\"{path}\"") { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Store.Log($"[office] open {path} with {app}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public static bool IsUrl(string path) =>
        path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// The file's name as a tab shows it: the last part of a path or URL.
    public static string NameOf(string path)
    {
        try { return IsUrl(path) ? Uri.UnescapeDataString(new Uri(path).Segments[^1]) : System.IO.Path.GetFileName(path); }
        catch (Exception) { return path; }
    }
}
