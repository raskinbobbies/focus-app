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
    const int DISP_E_MEMBERNOTFOUND = unchecked((int)0x80020003);
    const int DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);
    static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");
    static readonly Guid CLSID_PowerPointApplication = new("91493441-5A91-11CF-8700-00AA0060263B");

    /// Raised on the Office COM thread when TryCloseWorkbookOnCom saw >1 real workbook and claimed COM close
    /// for that Excel (pid, hwnd), so ViewManager knows Excel is expected to stay alive for that window's close.
    public static event Action<uint, IntPtr>? MultiWorkbookClosing;

    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid,
        [MarshalAs(UnmanagedType.IDispatch)] out object? obj);

    [DllImport("oleaut32.dll")]
    static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, Native.EnumWindowsProc cb, IntPtr lParam);

    public static bool IsExcel(string process) => process.Equals("EXCEL", StringComparison.OrdinalIgnoreCase);
    public static bool IsWord(string process) => process.Equals("WINWORD", StringComparison.OrdinalIgnoreCase);
    public static bool IsPowerPoint(string process) => process.Equals("POWERPNT", StringComparison.OrdinalIgnoreCase);
    public static bool Handles(string process) => IsExcel(process) || IsWord(process);
    /// Office processes inspected by "Reply with files…" (Excel, Word, PowerPoint).
    public static bool SupportsReplyFiles(string process) => IsExcel(process) || IsWord(process) || IsPowerPoint(process);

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

    /// Reads (Saved, Path) for "Reply with files…": Excel, Word, or PowerPoint.
    /// Path is "" for a document never saved, or null when the app couldn't be queried.
    public static async Task<(bool? Saved, string? Path)> SavedForReplyAsync(IntPtr hwnd, string process)
    {
        if (IsExcel(process) || IsWord(process))
            return await SavedAsync(hwnd, process).ConfigureAwait(false);
        if (IsPowerPoint(process))
        {
            var (r, _) = await OnCom<(bool?, string?)?>(hwnd, "ppt-saved", () => ReadPowerPointSaved(hwnd)).ConfigureAwait(false);
            return r ?? (null, null);
        }
        return (null, null);
    }

    /// Closes only the Excel window shown by hwnd when the Excel process has more than one real user workbook
    /// open (ignoring add-ins and PERSONAL.XLS* macro workbooks), so closing a visible tab doesn't quit Excel
    /// and close hidden workbooks in other views (Focus hides other views' windows with SW_HIDE, so app.Windows
    /// Visible cannot be used).
    /// Returns true whenever CloseRule must NOT fall back to posting a window close (COM closed the workbook/window,
    /// user cancelled a Save prompt, authorization via mayStillClose was revoked, call timed out in any state, COM
    /// threw mid-inspection, or Excel is on hang cooldown). Returns false only when COM positively determined
    /// <= 1 real user workbook or could not attach to an Excel workbook window.
    public static async Task<bool> TryCloseWorkbookAsync(IntPtr hwnd, Func<bool> mayStillClose)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        lock (Gate)
            if (!Hang.MayAsk(pid, Environment.TickCount64))
            {
                Store.Log($"[office] close of {hwnd} (pid {pid}): Excel on hang cooldown; skipping window-close fallback");
                return true;
            }
        var com = Com;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var claim = new ExcelCloseClaim();
        _ = com.BeginInvoke(() =>
        {
            if (!claim.TryStart()) { tcs.TrySetResult(true); return; }
            try { tcs.TrySetResult(TryCloseWorkbookOnCom(hwnd, pid, mayStillClose, claim)); }
            catch (Exception ex)
            {
                Store.Log($"[office] close of {hwnd}: {ex.GetType().Name}: {ex.Message}");
                tcs.TrySetResult(true);
            }
        });
        try { return await tcs.Task.WaitAsync(CallLimit).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            var outcome = claim.TryTimeout();
            var hung = outcome == ExcelTimeoutOutcome.RunningTimeout;
            Abandon(com);
            if (hung) lock (Gate) Hang.Hung(pid, Environment.TickCount64);
            Store.Log($"[office] close of {hwnd} (pid {pid}): no answer in {CallLimit.TotalSeconds:0} s, COM thread replaced"
                + (outcome == ExcelTimeoutOutcome.ComClaimed ? " (workbook Close already invoked; save prompt likely open)"
                    : hung ? $", not asked again for {OfficeHangRule.CooldownMs / 1000} s (skipping window-close fallback)"
                    : " (queued behind another call; skipping window-close fallback)"));
            return true;
        }
    }

    static void ReleaseCom(ref object? o)
    {
        if (o == null) return;
        var target = o;
        o = null;
        if (Marshal.IsComObject(target)) Marshal.ReleaseComObject(target);
    }

    static bool TryCloseWorkbookOnCom(IntPtr hwnd, uint pid, Func<bool> mayStillClose, ExcelCloseClaim claim)
    {
        if (!mayStillClose()) return true;
        if (!Native.IsWindow(hwnd)) return false;
        var pane = FindChild(hwnd, "EXCEL7");
        if (pane == IntPtr.Zero) return false;
        var iid = IID_IDispatch;
        if (AccessibleObjectFromWindow(pane, OBJID_NATIVEOM, ref iid, out var win) != 0 || win == null) return false;
        object? appObj = null, workbooksObj = null, wbObj = null, wbWindowsObj = null;
        try
        {
            dynamic w = win;
            appObj = w.Application;
            if (appObj == null) return false;
            dynamic app = appObj;
            workbooksObj = app.Workbooks;
            if (workbooksObj == null) return false;
            dynamic workbooks = workbooksObj;
            int total = (int)workbooks.Count;
            int realCount = 0;
            for (var i = 1; i <= total; i++)
            {
                object? itemObj = null;
                try
                {
                    itemObj = workbooks.Item(i);
                    if (itemObj == null) continue;
                    dynamic wb = itemObj;
                    var isAddin = (bool)wb.IsAddin;
                    var name = (string?)wb.Name;
                    if (!CloseRule.IsRealExcelWorkbook(isAddin, name)) continue;
                    realCount++;
                    if (realCount > 1) break;
                }
                finally
                {
                    ReleaseCom(ref itemObj);
                }
            }
            if (realCount <= 1) return false;

            bool closeWindowDirectly = false;
            int wbWindowsCount = 0;
            try
            {
                wbObj = w.Parent;
                if (wbObj != null && !ReferenceEquals(wbObj, appObj))
                {
                    dynamic wb = wbObj;
                    wbWindowsObj = wb.Windows;
                    if (wbWindowsObj != null)
                    {
                        wbWindowsCount = (int)((dynamic)wbWindowsObj).Count;
                        if (wbWindowsCount > 1) closeWindowDirectly = true;
                    }
                    else
                    {
                        ReleaseCom(ref wbObj);
                        closeWindowDirectly = true;
                    }
                }
                else
                {
                    // Protected View or application-parented window: no distinct Workbook parent.
                    ReleaseCom(ref wbObj);
                    closeWindowDirectly = true;
                }
            }
            catch (Exception ex) when (ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
                or MissingMemberException
                || (ex is COMException comEx && comEx.HResult is DISP_E_MEMBERNOTFOUND or DISP_E_UNKNOWNNAME))
            {
                // Protected View or non-workbook parent does not expose Workbook.Windows: fall back to win.Close().
                ReleaseCom(ref wbObj);
                closeWindowDirectly = true;
            }
            catch (Exception ex)
            {
                // Unexpected COM/RPC error while inspecting parent/windows: abort safely without win.Close() or posting a window close.
                Store.Log($"[office] close of {hwnd}: inspecting workbook parent failed ({ex.GetType().Name}: {ex.Message}); aborting safely");
                return true;
            }
            finally
            {
                ReleaseCom(ref wbWindowsObj);
            }

            var closeWorkbook = !closeWindowDirectly && wbObj != null && wbWindowsCount <= 1;

            // Release all COM proxies not needed for Close() BEFORE the final mayStillClose() check and
            // TryClaimComClose(), so once COM close is claimed the very next COM call is Close() with zero
            // intervening releases that could stall or hold cross-process references during SDI teardown.
            ReleaseCom(ref workbooksObj);
            ReleaseCom(ref appObj);
            if (closeWorkbook)
                ReleaseCom(ref win);
            else
                ReleaseCom(ref wbObj);

            if (!mayStillClose()) return true;
            if (!claim.TryClaimComClose()) return true;
            try { MultiWorkbookClosing?.Invoke(pid, hwnd); } catch { }
            try
            {
                if (closeWorkbook)
                    ((dynamic)wbObj!).Close();
                else
                    ((dynamic)win!).Close();
            }
            catch (COMException ex)
            {
                // User cancelled Save prompt (e.g. RPC_E_CALL_REJECTED / 0x800A03EC):
                // window close was already requested, so do not fall back to posting a window close.
                Store.Log($"[office] close of {hwnd}: COMException (0x{ex.HResult:X8}): {ex.Message}");
            }
            return true;
        }
        finally
        {
            ReleaseCom(ref wbWindowsObj);
            ReleaseCom(ref wbObj);
            ReleaseCom(ref workbooksObj);
            ReleaseCom(ref appObj);
            ReleaseCom(ref win);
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
            ReleaseCom(ref doc);
            ReleaseCom(ref win);
        }
    }

    /// Reads a PowerPoint window's active Presentation.Saved (MsoTriState: -1 = true, 0 = false) and FullName.
    /// Tries fast AccessibleObjectFromWindow first, then falls back to the Running Object Table (GetActiveObject
    /// on PowerPoint.Application's CLSID — never launches PowerPoint), matching DocumentWindow.HWND == hwnd.
    static (bool? Saved, string? Path)? ReadPowerPointSaved(IntPtr hwnd)
    {
        if (!Native.IsWindow(hwnd)) return null;
        IntPtr[] candidates = [FindChild(hwnd, "mdiClass"), FindChild(hwnd, "paneClassDC"), hwnd];
        for (var i = 0; i < candidates.Length; i++)
        {
            var target = candidates[i];
            if (target == IntPtr.Zero) continue;
            var dup = false;
            for (var j = 0; j < i; j++)
                if (candidates[j] == target) { dup = true; break; }
            if (dup) continue;

            var iid = IID_IDispatch;
            if (AccessibleObjectFromWindow(target, OBJID_NATIVEOM, ref iid, out var obj) != 0 || obj == null)
                continue;

            object? parentObj = null;
            object? presObj = null;
            try
            {
                presObj = TryGetComProperty(obj, "Presentation");
                if (presObj == null)
                {
                    parentObj = TryGetComProperty(obj, "Parent");
                    if (parentObj != null)
                        presObj = TryGetComProperty(parentObj, "Presentation");
                }
                dynamic pres = presObj ?? obj;
                string? folder;
                string? fullName;
                object? rawSaved;
                try
                {
                    folder = (string?)pres.Path;
                    fullName = (string?)pres.FullName;
                    rawSaved = pres.Saved;
                }
                catch (Exception ex) when (IsMissingComMember(ex))
                {
                    continue;
                }
                var saved = Tasks.TaskReplyFilesRules.ParseOfficeSavedFlag(rawSaved);
                var path = folder is { Length: > 0 } ? (fullName ?? "") : "";
                return (saved, path);
            }
            finally
            {
                ReleaseCom(ref presObj);
                ReleaseCom(ref parentObj);
                ReleaseCom(ref obj);
            }
        }
        return ReadPowerPointSavedViaRot(hwnd);
    }

    /// Queries an already-running PowerPoint.Application via ROT (GetActiveObject; never launches PowerPoint),
    /// matches DocumentWindow.HWND to hwnd, and reads Presentation.Path, FullName, and Saved.
    static (bool? Saved, string? Path)? ReadPowerPointSavedViaRot(IntPtr hwnd)
    {
        var clsid = CLSID_PowerPointApplication;
        if (GetActiveObject(ref clsid, IntPtr.Zero, out var appObj) != 0 || appObj == null)
            return null;
        object? windowsObj = null;
        try
        {
            dynamic app = appObj;
            windowsObj = app.Windows;
            if (windowsObj == null) return null;
            dynamic windows = windowsObj;
            int count = (int)windows.Count;
            for (var i = 1; i <= count; i++)
            {
                object? winObj = null;
                object? presObj = null;
                try
                {
                    winObj = windows.Item(i);
                    if (winObj == null) continue;
                    dynamic win = winObj;
                    if (!ComHwndMatches((object?)win.HWND, hwnd)) continue;

                    presObj = win.Presentation;
                    if (presObj == null) return null;
                    dynamic pres = presObj;
                    var folder = (string?)pres.Path;
                    var fullName = (string?)pres.FullName;
                    var saved = Tasks.TaskReplyFilesRules.ParseOfficeSavedFlag((object?)pres.Saved);
                    var path = folder is { Length: > 0 } ? (fullName ?? "") : "";
                    return (saved, path);
                }
                catch (Exception ex) when (IsMissingComMember(ex))
                {
                    continue;
                }
                finally
                {
                    ReleaseCom(ref presObj);
                    ReleaseCom(ref winObj);
                }
            }
            return null;
        }
        finally
        {
            ReleaseCom(ref windowsObj);
            ReleaseCom(ref appObj);
        }
    }

    static bool ComHwndMatches(object? rawHwnd, IntPtr target) => rawHwnd switch
    {
        int i => new IntPtr(i) == target || new IntPtr(unchecked((uint)i)) == target,
        long l => new IntPtr(l) == target,
        uint u => new IntPtr(u) == target,
        IntPtr p => p == target,
        _ => false,
    };

    static object? TryGetComProperty(object target, string propertyName)
    {
        try
        {
            dynamic d = target;
            return propertyName switch
            {
                "Presentation" => (object?)d.Presentation,
                "Parent" => (object?)d.Parent,
                _ => null,
            };
        }
        catch (Exception ex) when (IsMissingComMember(ex))
        {
            return null;
        }
    }

    static bool IsMissingComMember(Exception ex) =>
        ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
            or MissingMemberException
        || (ex is COMException comEx && comEx.HResult is DISP_E_MEMBERNOTFOUND or DISP_E_UNKNOWNNAME);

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
