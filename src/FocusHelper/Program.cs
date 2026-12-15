using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using static FocusHelper.Native;

namespace FocusHelper;

/// FocusHelper.exe &lt;pipe: 32 hex digits&gt; &lt;Focus pid&gt; &lt;Focus start time: FILETIME&gt; [orphans]
///
/// Started by Focus (step 2: verb runas, from Program Files). It serves one client, Focus, over one
/// pipe, and only after that client passes the check in Verify. Its one window is its own drop strip
/// (Strip.cs), shown only while the user drags an admin window. `orphans`: started from Focus's offer to
/// show admin windows the last session left hidden, the only mode in which ShowOrphan works. The one file
/// it reads and writes is the held record (Records.cs), in an admin-only folder next to the exe. It reads
/// no registry key or environment variable: log lines go to Focus over the pipe.
static unsafe class Program
{
    /// Exit codes: they say which check failed, since the helper has no log of its own before Focus
    /// is verified. Step 2 logs them.
    public enum Exit
    {
        Ok = 0, Setup = 10, BadArgs = 11, FocusGone = 12, PipeCreate = 13, Connect = 14,
        ClientPid = 20, ClientStart = 21, NotParent = 22, NotFocusExe = 23, Protocol = 30, Disconnected = 31,
    }

    /// Focus connects right after starting the helper; one that doesn't within this isn't coming.
    const int ConnectTimeoutMs = 30_000;
    /// A write Focus doesn't take within this is dropped, and so is everything for StallMs after it:
    /// a hung Focus must never hold up giving windows back.
    const int WriteTimeoutMs = 500, StallMs = 5000;

    /// The creating-parent check. With CreateProcess the parent Windows records is the caller (checked
    /// by the non-elevated smoke test, PR notes). With ShellExecute runas the parent should be the
    /// process that asked for the prompt; that is still unverified, and step 2's owner test settles it.
    /// If it doesn't hold there, set this to false: the pid + start-time pair remains.
    const bool RequireParent = true;

    public static uint FocusPid { get; private set; }
    /// The user Focus runs as: the one the pipe lets in and the held record is kept for. Usually the helper's own
    /// user; not when another admin's credentials elevated it (over-the-shoulder).
    public static string? FocusSid { get; private set; }
    public static bool Orphans { get; private set; }
    static long _focusStart;
    static IntPtr _focus; // SYNCHRONIZE handle: pins the pid while we run and tells us when Focus ends
    static NamedPipeServerStream? _pipe;
    static readonly object WriteLock = new();
    static uint _pumpThread;
    static int _stopping;
    static Exit _exitCode;
    static long _stalledUntil;

    static int Main(string[] args)
    {
        // First thing: any DLL loaded from here on comes from System32 only.
        if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) return (int)Exit.Setup;
        if (args.Length is not (3 or 4) || (args.Length == 4 && args[3] != "orphans") || args[0].Length != 32 || !IsHex(args[0])
            || !uint.TryParse(args[1], out var pid) || !long.TryParse(args[2], out var start) || pid == 0 || start <= 0)
            return (int)Exit.BadArgs;
        FocusPid = pid;
        Orphans = args.Length == 4;
        Ops.NoteStart();
        _focusStart = start;

        // Hold Focus by handle, checked against its start time: from here on its pid can't be reused.
        _focus = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if (_focus == IntPtr.Zero || !GetProcessTimes(_focus, out var created, out _, out _, out _) || created != start)
            return (int)Exit.FocusGone;
        var image = ImagePath(_focus); // captured once; a sanity check only (Focus runs from a user-writable folder)
        // From Focus's own token (the handle above is enough to open it). Our own user only if that can't be read:
        // then an over-the-shoulder elevation can't connect, as before.
        FocusSid = UserSid(_focus) ?? UserSid();
        var parentOk = IsParent(pid, start);

        // A bug must never leave windows hidden or owned: give them back before the process dies.
        AppDomain.CurrentDomain.UnhandledException += (_, _) => { Ops.ReleaseAll(null); Ops.WaitForSlowReleases(2000); Ops.SaveRecordsNow(); };
        var pipe = CreatePipe(args[0]);
        if (pipe == null) return (int)Exit.PipeCreate;
        _pipe = pipe;

        // The pump thread's queue, before the server thread can post to it (HooksAfterVerify, ListArrived).
        _pumpThread = GetCurrentThreadId();
        Strip.Create();
        var server = new Thread(() => ServeSafely(pipe, parentOk, image)) { IsBackground = true };
        server.Start();
        new Thread(Watch) { IsBackground = true }.Start();
        Pump();
        return (int)_exitCode; // Stop set it before ending the pump
    }

    static bool IsHex(string s)
    {
        foreach (var c in s) if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    /// Is the process Windows records as our creator the Focus instance on the command line?
    static bool IsParent(uint pid, long start)
    {
        PROCESS_BASIC_INFORMATION pbi;
        if (NtQueryInformationProcess(GetCurrentProcess(), 0, &pbi, sizeof(PROCESS_BASIC_INFORMATION), out _) != 0) return false;
        // The parent pid is only a number; its start time proves it is the same process instance.
        return (uint)pbi.InheritedFromUniqueProcessId == pid && StartTime(pid) == start;
    }

    /// One instance, first instance only (a squatter that made the name first makes this fail), local
    /// clients only, and a DACL of Focus's user (FocusSid) plus SYSTEM, read/write only, with an explicit Medium label
    /// (High re-run: the DACL is what lets Focus in). 0x12019b is FILE_GENERIC_READ | FILE_GENERIC_WRITE
    /// without FILE_APPEND_DATA, which on a pipe is the right to create another instance.
    static NamedPipeServerStream? CreatePipe(string hex)
    {
        if (FocusSid is not { } sid) return null;
        var sddl = $"D:P(A;;0x12019b;;;{sid})(A;;0x12019b;;;SY)S:(ML;;NW;;;ME)";
        IntPtr sd;
        fixed (char* p = sddl)
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(p, 1, out sd, IntPtr.Zero)) return null;
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = sizeof(SECURITY_ATTRIBUTES), lpSecurityDescriptor = sd };
            const uint FILE_FLAG_OVERLAPPED = 0x40000000;
            IntPtr h;
            fixed (char* n = @"\\.\pipe\FocusHelper-" + hex)
                h = CreateNamedPipeW(n, PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE | FILE_FLAG_OVERLAPPED,
                    PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_REJECT_REMOTE_CLIENTS, 1, 4096, 4096, 0, &sa);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return null;
            var stream = new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, new SafePipeHandle(h, true));
            stream.ReadMode = PipeTransmissionMode.Message; // a stream made from a handle doesn't know it
            return stream;
        }
        finally { LocalFree(sd); }
    }

    static void Serve(NamedPipeServerStream pipe, bool parentOk, string image)
    {
        try
        {
            using var cts = new CancellationTokenSource(ConnectTimeoutMs);
            pipe.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { Stop(Exit.Connect, null); return; }
        // Until this passes, nothing from the client is read: no op, no HWND.
        var failed = Verify(pipe, parentOk, image);
        if (failed != Exit.Ok) { Stop(failed, null); return; }
        Send(Protocol.Log($"FocusHelper: client verified (Focus pid {FocusPid}, {image}){(Orphans ? ", orphan mode" : "")}"));
        PostThreadMessageW(_pumpThread, WmDestroyHook, IntPtr.Zero, IntPtr.Zero); // no hook before the client passed
        Ops.LoadRecords(); // before any op is read

        var buf = new byte[Request.MaxMessage];
        while (true)
        {
            int n;
            try { n = pipe.Read(buf, 0, buf.Length); }
            catch (IOException) { Stop(Exit.Disconnected, "pipe broke"); return; }
            if (n == 0) { Stop(Exit.Disconnected, "Focus disconnected"); return; }
            // One record per message, exactly Request.Size bytes (StripSetup: plus its payload, at most
            // MaxMessage): anything else is not Focus's client.
            if (!pipe.IsMessageComplete || !Request.TryParse(buf.AsSpan(0, n), out var r))
            { Stop(Exit.Protocol, "malformed message"); return; }
            var reply = Ops.Run(r, buf.AsSpan(0, n));
            if (reply != null) Send(reply, reply: true);
        }
    }

    static void ServeSafely(NamedPipeServerStream pipe, bool parentOk, string image)
    {
        try { Serve(pipe, parentOk, image); }
        catch (Exception e) { Stop(Exit.Protocol, $"server failed: {e.GetType().Name}"); }
    }

    static Exit Verify(NamedPipeServerStream pipe, bool parentOk, string image)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var cpid) || cpid != FocusPid)
            return Exit.ClientPid;
        if (StartTime(cpid) != _focusStart) return Exit.ClientStart;
        if (RequireParent && !parentOk) return Exit.NotParent;
        if (!string.Equals(Path.GetFileName(image), "Focus.exe", StringComparison.OrdinalIgnoreCase)) return Exit.NotFocusExe;
        return Exit.Ok;
    }

    /// reply: a reply to an op, tried even while stalled (still bounded by WriteTimeoutMs): Focus's caller waits on
    /// it, and one dropped unseen leaves Focus unsure whether the op ran. The Dropped and Gone events too (FocusHelper-9):
    /// a lost Dropped is a drop that does nothing, a lost Gone a dead tab. Log lines and other events are dropped then
    /// (Protocol.TriedWhileStalled).
    public static void Send(byte[] message, bool reply = false)
    {
        var p = _pipe;
        if (p == null || !p.IsConnected || (!Protocol.TriedWhileStalled(message, reply) && Environment.TickCount64 < Interlocked.Read(ref _stalledUntil))) return;
        if (!Monitor.TryEnter(WriteLock, WriteTimeoutMs)) return;
        try
        {
            using var cts = new CancellationTokenSource(WriteTimeoutMs);
            p.WriteAsync(message, 0, message.Length, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { Interlocked.Exchange(ref _stalledUntil, Environment.TickCount64 + StallMs); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { Monitor.Exit(WriteLock); }
    }

    public static void Log(string text) => Send(Protocol.Log("FocusHelper: " + text));

    const uint WmDestroyHook = 0x8001, WmDragHook = 0x8002; // WM_APP + n, thread messages to the pump
    static int _listArrived;

    /// The first StripSetup with targets brought the Hands off list: only now does the drag hook go in, so no drag
    /// of a listed app is ever followed (or its process opened) for want of a list.
    public static void ListArrived()
    {
        if (Interlocked.Exchange(ref _listArrived, 1) == 0) PostThreadMessageW(_pumpThread, WmDragHook, IntPtr.Zero, IntPtr.Zero);
    }

    /// The WinEvent hooks need a message-pumping thread: this one, the main thread. They go in when the server
    /// thread asks (destroy: client verified; drag: Hands off list arrived). Only this process can post to it:
    /// UIPI keeps a Medium process's thread messages out of an elevated thread.
    static void Pump()
    {
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.hwnd == IntPtr.Zero && msg.message == WmDestroyHook) Hooks.InstallDestroy();
            else if (msg.hwnd == IntPtr.Zero && msg.message == WmDragHook) Hooks.InstallDrag();
            else DispatchMessageW(in msg);
        }
    }

    /// Lifetime: exits when Focus's process ends; gives the windows back if Focus's host windows stay
    /// hung for 10 s (Focus must re-adopt them by drag when it recovers).
    static void Watch()
    {
        long hungSince = 0;
        while (true)
        {
            if (WaitForSingleObject(_focus, 2000) == WAIT_OBJECT_0) { Stop(Exit.Ok, "Focus exited"); return; }
            if (!Ops.AnyHostHung()) { hungSince = 0; continue; }
            var now = Environment.TickCount64;
            if (hungSince == 0) hungSince = now;
            else if (now - hungSince >= 10_000)
            {
                Ops.ReleaseAll(Event.ReleasedHungHost); // windows first, then the log line
                Log("Focus was hung for 10 s: gave the admin windows back");
                hungSince = 0;
            }
        }
    }

    /// Give every window back, then exit. Safe to call from any thread, more than once.
    public static void Stop(Exit code, string? why)
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        _exitCode = code;
        Ops.Close(); // no new op from here on
        Ops.ReleaseAll(null); // windows first: a log write may wait on Focus
        // An op still running (a Crop or owner change waiting on an app) may adopt or start an undo
        // thread when it ends: let it end (bounded), give back anything it added, then count threads.
        Ops.WaitForOps(2000);
        Ops.ReleaseAll(null);
        if (why != null) Log($"stopping: {why}");
        Ops.WaitForSlowReleases(3000);
        Ops.SaveRecordsNow(); // less what was given back: an in-flight give-back or an orphan keeps its entry
        PostThreadMessageW(_pumpThread, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        Environment.Exit((int)code);
    }
}
