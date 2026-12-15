using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Media;

namespace FocusApp.Outlook;

/// Late-bound COM plumbing for classic Outlook: attach to the running instance, release objects,
/// sink events by IID/DISPID, read window handles. No interop assembly or PIA.
static class OutlookCom
{
    [DllImport("ole32.dll", PreserveSig = false)]
    static extern void CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);

    [DllImport("oleaut32.dll", PreserveSig = false)]
    static extern void GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("ole32.dll")]
    static extern int CoRegisterMessageFilter(IOleMessageFilter? filter, out IOleMessageFilter? old);

    /// Retries calls Outlook rejects while a modal dialog is open or it is busy (RPC_E_CALL_REJECTED /
    /// SERVERCALL_RETRYLATER) for up to ~5 s instead of failing at once. Call on the COM thread.
    public static void RegisterMessageFilter() => CoRegisterMessageFilter(new RetryFilter(), out _);

    /// Only these mean Outlook is gone; anything else (busy, rejected, bad argument) leaves us connected.
    public static bool IsDead(Exception ex) => ex is InvalidComObjectException
        || (ex is COMException && (uint)ex.HResult is 0x80010108 /* RPC_E_DISCONNECTED */
            or 0x800706BA /* RPC_S_SERVER_UNAVAILABLE */ or 0x800706BE /* RPC_S_CALL_FAILED */);

    static readonly HashSet<int> LoggedPids = []; // Outlook processes whose failed attach is already logged
    static readonly int CurrentSessionId = GetCurrentSessionId();

    static int GetCurrentSessionId()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.SessionId;
    }

    static int FindOutlookPid()
    {
        var procs = System.Diagnostics.Process.GetProcessesByName("OUTLOOK");
        try
        {
            foreach (var p in procs)
            {
                try { if (p.SessionId == CurrentSessionId) return p.Id; }
                catch { } // exited or inaccessible
            }
            return 0;
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// True if pid owns a live top-level Outlook window (shown or hidden to tray; session-scoped via EnumWindows).
    static bool HasOutlookWindow(int pid)
    {
        if (pid <= 0) return false;
        var target = (uint)pid;
        var found = false;
        Native.EnumWindows((h, _) =>
        {
            if (Native.GetPid(h) == target && Native.GetClass(h) == OutlookMainWindow.ExplorerClass)
            {
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// The running Outlook.Application, or null. Never starts Outlook. denied: Outlook runs at a higher
    /// level (elevated) and refused us, which won't change until it restarts, so the caller can poll less.
    /// A failure is logged once per Outlook process, not on every poll. pid: the Outlook process found, 0 if
    /// none. starting: it runs but isn't ready for COM yet. deniedPid: a PID already refused by COM, for
    /// which CoCreateInstance is skipped to avoid repeating ~120 s STA hangs. Call on the COM thread.
    public static object? TryAttach(out bool denied, out int pid, out bool starting, uint deniedPid = 0)
    {
        denied = starting = false;
        pid = FindOutlookPid();
        if (pid == 0) { LoggedPids.Clear(); return null; }
        try
        {
            try
            {
                CLSIDFromProgID("Outlook.Application", out var clsid);
                GetActiveObject(ref clsid, IntPtr.Zero, out var app);
                return app;
            }
            catch (COMException ex) when (ex.HResult == OutlookAttachRule.MK_E_UNAVAILABLE)
            {
                // KB 238610: classic Outlook may not be registered in the ROT while running. Re-verify
                // OUTLOOK.EXE is still running in this session with a live rctrl_renwnd32 window before
                // CoCreateInstance so we attach rather than launch (skipping already-denied elevated PIDs).
                var rechecked = FindOutlookPid();
                if (rechecked == 0) { LoggedPids.Clear(); pid = 0; return null; }
                pid = rechecked;
                if (deniedPid != 0 && (uint)pid == deniedPid) { denied = true; return null; }
                if (!HasOutlookWindow(pid)) { starting = true; return null; }
                var type = Type.GetTypeFromProgID("Outlook.Application");
                if (type == null) return null;
                return Activator.CreateInstance(type);
            }
        }
        catch (COMException ex) when (OutlookAttachRule.IsStartingHResult(ex.HResult))
        {
            starting = true;
            return null;
        }
        catch (Exception ex) // not registered; E_ACCESSDENIED / CO_E_SERVER_EXEC_FAILURE when Outlook runs elevated
        {
            var err = OutlookAttachRule.Unwrap(ex);
            if (OutlookAttachRule.IsStartingHResult(err.HResult)) { starting = true; return null; }
            denied = OutlookAttachRule.IsDeniedHResult(err.HResult);
            if (LoggedPids.Add(pid)) Store.Log($"[outlook] attach failed (pid {pid}): {err.GetType().Name} (0x{err.HResult:X8}): {err.Message}");
            return null;
        }
    }

    public static void Release(object? o)
    {
        if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
    }

    public static void FinalRelease(object? o)
    {
        if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o);
    }

    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IOleWindow
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(bool enter);
    }

    /// Inspector and Explorer both implement IOleWindow.
    public static IntPtr WindowOf(object inspector)
    {
        try { return inspector is IOleWindow w && w.GetWindow(out var h) == 0 ? h : IntPtr.Zero; }
        catch (COMException) { return IntPtr.Zero; }
    }

    /// Connects `sink` to `source`'s connection point for `iid`. Dispose to unadvise.
    public static IDisposable? Advise(object source, Guid iid, object sink)
    {
        IConnectionPoint? cp = null;
        try
        {
            var cpc = (IConnectionPointContainer)source;
            cpc.FindConnectionPoint(ref iid, out cp);
            cp!.Advise(sink, out var cookie);
            return new Connection(cp, cookie);
        }
        catch (Exception ex)
        {
            Release(cp); // found but not advised: nothing else holds it
            Store.Log($"[outlook] advise {iid} failed: {ex.Message}");
            return null;
        }
    }

    sealed class Connection(IConnectionPoint cp, int cookie) : IDisposable
    {
        bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            try { cp.Unadvise(cookie); } catch { } // Outlook already gone
            Release(cp);
        }
    }

    // OlCategoryColor 1..25 with approximate colours from Outlook's palette.
    static readonly (int Ol, byte R, byte G, byte B)[] Palette =
    [
        (1, 0xE7, 0x48, 0x56), (2, 0xF7, 0x63, 0x0C), (3, 0xC1, 0x9C, 0x00), (4, 0xFF, 0xF1, 0x00), (5, 0x4C, 0xBB, 0x17),
        (6, 0x00, 0xB7, 0xC3), (7, 0x49, 0x82, 0x05), (8, 0x00, 0x78, 0xD4), (9, 0x88, 0x6C, 0xE4), (10, 0xE3, 0x00, 0x8C),
        (11, 0x8E, 0x9A, 0xAF), (12, 0x52, 0x60, 0x7A), (13, 0xA0, 0xA0, 0xA0), (14, 0x69, 0x69, 0x69), (15, 0x00, 0x00, 0x00),
        (16, 0xA4, 0x26, 0x2C), (17, 0xCA, 0x50, 0x10), (18, 0x8E, 0x56, 0x2E), (19, 0xC2, 0xB0, 0x00), (20, 0x0B, 0x6A, 0x0B),
        (21, 0x03, 0x83, 0x87), (22, 0x5B, 0x5F, 0x16), (23, 0x00, 0x4E, 0x8C), (24, 0x5C, 0x2E, 0x91), (25, 0x99, 0x00, 0x55),
    ];

    /// Nearest OlCategoryColor by squared RGB distance.
    public static int NearestCategoryColor(Color c)
    {
        int best = 8, bestD = int.MaxValue;
        foreach (var p in Palette)
        {
            int dr = c.R - p.R, dg = c.G - p.G, db = c.B - p.B, d = dr * dr + dg * dg + db * db;
            if (d < bestD) (best, bestD) = (p.Ol, d);
        }
        return best;
    }

    public const string UnnamedView = "Untitled view";

    /// A view name made safe for a category: commas and semicolons are Outlook's list separators.
    /// A name with nothing left (for example ",") gets a fallback built from the view id, so two such
    /// views never share a category and the name stays the same across runs.
    public static string CategoryName(string viewName, string viewId)
    {
        var name = string.Join(" ", (viewName ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();
        return OutlookService.Prefix + (name == "" ? $"{UnnamedView} {StableHash(viewId):x8}" : name);
    }

    /// The category with the view id's hash appended: for a view whose name another view already uses.
    public static string Suffixed(string category, string viewId) => $"{category} {StableHash(viewId):x8}";

    /// FNV-1a: string.GetHashCode changes from run to run.
    static uint StableHash(string s)
    {
        uint h = 2166136261;
        foreach (var ch in s) { h ^= ch; h *= 16777619; }
        return h;
    }

    public static List<string> SplitCategories(string? s) => CategoryWriteRule.Split(s);
}

[ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOleMessageFilter
{
    [PreserveSig] int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo);
    [PreserveSig] int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType);
    [PreserveSig] int MessagePending(IntPtr callee, int tickCount, int pendingType);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class RetryFilter : IOleMessageFilter
{
    const int SERVERCALL_ISHANDLED = 0, SERVERCALL_RETRYLATER = 2, PENDINGMSG_WAITDEFPROCESS = 2;
    public int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo) => SERVERCALL_ISHANDLED;
    // Retry after 250 ms while Outlook says "busy", give up after 5 s (-1 cancels the call).
    public int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType) =>
        rejectType == SERVERCALL_RETRYLATER && tickCount < 5000 ? 250 : -1;
    public int MessagePending(IntPtr callee, int tickCount, int pendingType) => PENDINGMSG_WAITDEFPROCESS;
}

// Outlook event interfaces, declared only with the members Focus handles. Outlook calls them through
// IDispatch::Invoke by DISPID, so missing members are simply ignored.

[ComVisible(true), Guid("0006302C-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IApplicationEvents { [DispId(0xF007)] void Quit(); }

[ComVisible(true), Guid("00063079-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IInspectorsEvents { [DispId(0xF001)] void NewInspector([MarshalAs(UnmanagedType.IDispatch)] object inspector); }

[ComVisible(true), Guid("0006302A-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IInspectorEvents { [DispId(0xF001)] void Activate(); [DispId(0xF008)] void Close(); }

[ComVisible(true), Guid("00063078-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IExplorersEvents { [DispId(0xF001)] void NewExplorer([MarshalAs(UnmanagedType.IDispatch)] object explorer); }

/// ExplorerEvents_10; GUID and DISPIDs read from the Outlook 15 interop assembly.
[ComVisible(true), Guid("0006300F-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IExplorerEvents
{
    [DispId(0xF008)] void Close();
    [DispId(0xFC92)] void InlineResponse([MarshalAs(UnmanagedType.IDispatch)] object item);
}

[ComVisible(true), Guid("00063077-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IItemsEvents { [DispId(0xF001)] void ItemAdd([MarshalAs(UnmanagedType.IDispatch)] object item); }

[ComVisible(true), Guid("0006302B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IItemEvents
{
    [DispId(0xF466)] void Reply([MarshalAs(UnmanagedType.IDispatch)] object response, ref bool cancel);
    [DispId(0xF467)] void ReplyAll([MarshalAs(UnmanagedType.IDispatch)] object response, ref bool cancel);
    [DispId(0xF468)] void Forward([MarshalAs(UnmanagedType.IDispatch)] object forward, ref bool cancel);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ApplicationSink(Action quit) : IApplicationEvents { public void Quit() => quit(); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class InspectorsSink(Action<object> onNew) : IInspectorsEvents { public void NewInspector(object i) => onNew(i); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class InspectorSink(Action activate, Action close) : IInspectorEvents
{ public void Activate() => activate(); public void Close() => close(); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ExplorersSink(Action<object> onNew) : IExplorersEvents { public void NewExplorer(object e) => onNew(e); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ExplorerSink(Action<object> inline, Action close) : IExplorerEvents
{ public void Close() => close(); public void InlineResponse(object item) => inline(item); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ItemsSink(Action<object> onAdd) : IItemsEvents { public void ItemAdd(object item) => onAdd(item); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ItemSink(Action<InspectorKind> onResponse) : IItemEvents
{
    // The response item arrives again through NewInspector, so release this reference now.
    public void Reply(object response, ref bool cancel) { OutlookCom.Release(response); onResponse(InspectorKind.Reply); }
    public void ReplyAll(object response, ref bool cancel) { OutlookCom.Release(response); onResponse(InspectorKind.ReplyAll); }
    public void Forward(object forward, ref bool cancel) { OutlookCom.Release(forward); onResponse(InspectorKind.Forward); }
}
