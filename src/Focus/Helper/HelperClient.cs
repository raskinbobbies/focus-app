using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace FocusApp;

/// FocusHelper's Op numbers (src/FocusHelper/Protocol.cs).
enum HelperOp : ushort { Hello = 1, Adopt = 3, Rehost = 4, Place = 5, Show = 6, Release = 10, ReleaseHidden = 11, ReleaseAll = 12, StripSetup = 13, Reclaim = 14, ShowOrphan = 15 }

/// FocusHelper's Status, plus Dead (the pipe closed, or no reply in time) and Unsent (Focus didn't send it).
enum HelperStatus { Ok = 0, Refused = 1, NotAdopted = 2, Gone = 3, Failed = 4, Dead = -1, Unsent = -2 }

/// FocusHelper's Event numbers.
enum HelperEvent { Gone = 1, ReleasedHungHost = 2, StripShown = 3, Dropped = 4, RecordBusy = 5 }

/// Focus's end of the admin helper's pipe (docs/ELEVATED_APPS.md, "IPC"): connect, check that the helper Focus
/// just started serves the pipe, Hello, the helper's log lines into debug.log (the helper writes no file), and
/// step 3's ops and events. Every write goes through one bounded queue to an async writer, and every reply has
/// a timeout, so no caller ever waits on a stalled helper. No WPF here, so a smoke test can build this file alone.
///
/// Focus names an HWND only for a window the helper adopted for it (Held), or, for Adopt, one the helper
/// itself reported Dropped in the last 5 s. Anything else is refused here, before the pipe.
sealed class HelperClient : IDisposable
{
    public const int Version = 4; // FocusHelper's Protocol.Version (tests/Focus.Tests, HelperProtocolTests, checks they match)
    const byte KindReply = 1, KindLog = 2, KindEvent = 3;
    const int DropValidMs = 5000; // FocusHelper's Ops.DropValidMs

    readonly NamedPipeClientStream _pipe;
    readonly SafeProcessHandle _process;
    readonly ConcurrentDictionary<uint, TaskCompletionSource<(HelperStatus, int)>> _pending = new();
    // Bounded: a helper that stops reading can't make Focus queue without end. Full: TryWrite is false (Wait
    // mode; DropWrite would report the dropped op as written), so the op isn't sent and the caller knows.
    readonly Channel<byte[]> _out = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    readonly HashSet<IntPtr> _held = []; // adopted by the helper for Focus (lock _held)
    readonly Dictionary<IntPtr, long> _dropped = []; // reported Dropped, no Adopt sent yet (lock _held)
    uint _seq;
    int _closed;

    readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// Done once the pipe closed and the helper exited (or was given 2 s to).
    public Task Ended => _ended.Task;
    public bool Alive => Volatile.Read(ref _closed) == 0;

    /// A helper event, raised on the pipe's thread.
    public event Action<HelperEvent, IntPtr, int>? Event;

    HelperClient(NamedPipeClientStream pipe, SafeProcessHandle process) => (_pipe, _process) = (pipe, process);

    static void Log(string s) => HelperInstall.Log(s);

    /// Blocking: call it off the UI thread. Takes over process. Null: no helper (why is logged).
    public static HelperClient? Connect(string pipe, SafeProcessHandle process, int timeoutMs = 10_000)
    {
        var pid = GetProcessId(process);
        var deadline = Environment.TickCount64 + timeoutMs;
        SafePipeHandle h;
        while (true)
        {
            // Read/write data and attributes only (the helper's DACL grants no more); identification only, so
            // whatever serves the pipe can't act as Focus.
            h = CreatePipe(@"\\.\pipe\FocusHelper-" + pipe, 0x1 | 0x2 | 0x80 | 0x100 | 0x100000, 0, IntPtr.Zero, 3,
                0x40000000 | 0x00100000 | 0x00010000, IntPtr.Zero); // OVERLAPPED | SQOS_PRESENT | SECURITY_IDENTIFICATION
            if (!h.IsInvalid) break;
            var e = Marshal.GetLastPInvokeError();
            h.Dispose();
            if (HelperInstall.WaitForSingleObject(process, 0) == 0) return Fail($"exited before its pipe opened ({ExitText(process, 0)})");
            if (e != 2) return Fail(e == 231 ? "another program connected to its pipe first" : $"pipe: error {e}"); // 231 ERROR_PIPE_BUSY
            if (Environment.TickCount64 > deadline) return Fail("its pipe didn't open in time");
            Thread.Sleep(50);
        }
        // A program running as this user could have made the pipe first: only the helper itself may serve it.
        if (!GetNamedPipeServerProcessId(h, out var server) || server != pid) { h.Dispose(); return Fail($"the pipe is served by pid {server}, not the helper"); }
        NamedPipeClientStream stream;
        try
        {
            stream = new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, h);
            stream.ReadMode = PipeTransmissionMode.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { h.Dispose(); return Fail($"pipe: {ex.Message}"); }
        var c = new HelperClient(stream, process);
        _ = c.ReadLoop();
        _ = c.WriteLoop();
        // Any other version is refused: its op list isn't the one Focus was reviewed against.
        var hello = c.Call(HelperOp.Hello, timeoutMs: 5000);
        var (hs, hv) = hello.Wait(6000) ? hello.Result : (HelperStatus.Dead, 0);
        if (hs != HelperStatus.Ok || hv != Version)
        {
            Log($"admin helper: no Hello v{Version} (got {hs} {hv})");
            c.Dispose();
            c.Ended.Wait(3000); // so LastExit says why (exit 22: the runas parent check)
            return null;
        }
        Log($"admin helper: connected (pid {pid})");
        return c;

        HelperClient? Fail(string why)
        {
            Log($"admin helper: not connected: {why}");
            using (process) TerminateIfRunning(process);
            return null;
        }
    }

    /// Is hwnd adopted by the helper for Focus?
    public bool Held(IntPtr hwnd) { lock (_held) return _held.Contains(hwnd); }

    /// A Dropped Focus won't Adopt (ignored, refused, or its target gone): it can't be used later.
    public void ForgetDrop(IntPtr hwnd) { lock (_held) _dropped.Remove(hwnd); }

    /// A request with a reply. Never waits beyond timeoutMs (Dead then), and never throws. Ok from Adopt or Reclaim makes
    /// hwnd Held; Ok from Release, ReleaseHidden or ReleaseAll, and a Gone or NotAdopted reply end that (EndsHeld). A
    /// give-back with no reply (a stalled helper) leaves it Held, so it can be sent again.
    public async Task<(HelperStatus Status, int Value)> Call(HelperOp op, IntPtr hwnd = default, long arg = 0,
        int a = 0, int b = 0, int c = 0, int d = 0, byte[]? payload = null, int timeoutMs = 2000)
    {
        if (op is HelperOp.Place or HelperOp.Show || !MayName(op, hwnd)) return (HelperStatus.Unsent, 0);
        var seq = NextSeq();
        var tcs = new TaskCompletionSource<(HelperStatus, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;
        if (!Alive || !_out.Writer.TryWrite(Record(op, seq, hwnd, arg, a, b, c, d, payload)))
        {
            _pending.TryRemove(seq, out _);
            Log($"admin helper: {op} 0x{hwnd.ToInt64():X} not sent ({(Alive ? "queue full" : "pipe closed")})");
            return (HelperStatus.Unsent, 0);
        }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        _pending.TryRemove(seq, out _);
        var r = done == tcs.Task ? tcs.Task.Result : (HelperStatus.Dead, 0);
        // An Adopt that timed out may still take: held, so the caller can give it back (Release).
        if (op == HelperOp.Adopt && (r.Item1 == HelperStatus.Ok || done != tcs.Task && Alive)) lock (_held) _held.Add(hwnd);
        // So may a Reclaim: held, so a later Release can still give it back.
        if (op == HelperOp.Reclaim && (r.Item1 == HelperStatus.Ok || done != tcs.Task && Alive)) lock (_held) _held.Add(hwnd);
        if (EndsHeld(op, r.Item1))
            lock (_held) { if (op == HelperOp.ReleaseAll) _held.Clear(); else if (hwnd != IntPtr.Zero) _held.Remove(hwnd); }
        if (r.Item1 != HelperStatus.Ok) Log($"admin helper: {op} 0x{hwnd.ToInt64():X}: {(done == tcs.Task ? r.Item1.ToString() : $"no reply in {timeoutMs} ms")}");
        return r;
    }

    /// Does this reply end Focus's hold of the window? Only one the helper really sent: a give-back it ran (Ok), or a
    /// window it doesn't hold (NotAdopted, Gone). A timeout (Dead) or an unsent op never does.
    internal static bool EndsHeld(HelperOp op, HelperStatus s) =>
        s is HelperStatus.NotAdopted or HelperStatus.Gone
        || s == HelperStatus.Ok && op is HelperOp.Release or HelperOp.ReleaseHidden or HelperOp.ReleaseAll;

    /// Fire and forget: Place and Show (the helper sends no reply), for a held window. False if not sent.
    public bool Post(HelperOp op, IntPtr hwnd, long arg = 0, int a = 0, int b = 0, int c = 0, int d = 0) =>
        op is HelperOp.Place or HelperOp.Show && MayName(op, hwnd) && Alive && _out.Writer.TryWrite(Record(op, NextSeq(), hwnd, arg, a, b, c, d, null));

    uint NextSeq()
    {
        var s = Interlocked.Increment(ref _seq);
        return s != 0 ? s : Interlocked.Increment(ref _seq);
    }

    /// Never an HWND Focus doesn't hold: Adopt only for a fresh Dropped (used up by it), every other window
    /// op only for a held window, and the rest with none.
    /// A window on the Hands off list (Decision 18; set by ViewManager, so this file needs nothing else): never
    /// named to the helper, except to give back one it held before the app was put on the list (Release,
    /// ReleaseHidden, and after a crash ShowOrphan and Reclaim).
    public static Func<IntPtr, bool>? Barred;

    bool MayName(HelperOp op, IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && op is not (HelperOp.Release or HelperOp.ReleaseHidden or HelperOp.ShowOrphan or HelperOp.Reclaim) && Barred?.Invoke(hwnd) == true)
        {
            Log($"admin helper: {op} 0x{hwnd.ToInt64():X} not sent: on the Hands off list");
            return false;
        }
        if (op is HelperOp.Hello or HelperOp.StripSetup or HelperOp.ReleaseAll) return hwnd == IntPtr.Zero;
        // The helper checks these itself: Reclaim a window a Focus window owns, ShowOrphan a hidden unowned one.
        if (op is HelperOp.Reclaim or HelperOp.ShowOrphan) return hwnd != IntPtr.Zero;
        lock (_held)
        {
            if (op != HelperOp.Adopt)
            {
                if (_held.Contains(hwnd)) return true;
                Log($"admin helper: {op} 0x{hwnd.ToInt64():X} not sent: not a window the helper holds");
                return false;
            }
            var fresh = _dropped.Remove(hwnd, out var at) && Environment.TickCount64 - at <= DropValidMs;
            if (!fresh) Log($"admin helper: Adopt 0x{hwnd.ToInt64():X} not sent: no drop on its strip in the last 5 s");
            return fresh;
        }
    }

    /// One 40-byte request (FocusHelper's Request), then StripSetup's payload:
    /// 0 u16 op | 2 u16 0 | 4 u32 seq | 8 i64 hwnd | 16 i64 arg | 24 i32 a | 28 b | 32 c | 36 d
    static byte[] Record(HelperOp op, uint seq, IntPtr hwnd, long arg, int a, int b, int c, int d, byte[]? payload)
    {
        var m = new byte[40 + (payload?.Length ?? 0)];
        BinaryPrimitives.WriteUInt16LittleEndian(m, (ushort)op);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(4), seq);
        BinaryPrimitives.WriteInt64LittleEndian(m.AsSpan(8), hwnd.ToInt64());
        BinaryPrimitives.WriteInt64LittleEndian(m.AsSpan(16), arg);
        BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(24), a);
        BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(28), b);
        BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(32), c);
        BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(36), d);
        payload?.CopyTo(m, 40);
        return m;
    }

    /// The one writer: overlapped writes in order, never on a caller's thread.
    async Task WriteLoop()
    {
        try
        {
            await foreach (var m in _out.Reader.ReadAllAsync().ConfigureAwait(false))
                await _pipe.WriteAsync(m).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { Dispose(); }
    }

    async Task ReadLoop()
    {
        var buf = new byte[1 + 1024]; // the largest message: a log line (FocusHelper's Protocol.MaxLog)
        string why;
        try
        {
            while (true)
            {
                var n = await _pipe.ReadAsync(buf).ConfigureAwait(false);
                if (n == 0) { why = Alive ? "the helper closed the pipe" : "Focus closed the pipe"; break; }
                if (!_pipe.IsMessageComplete || !Handle(buf.AsSpan(0, n))) { why = "malformed message"; break; }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { why = Alive ? "the pipe broke" : "Focus closed the pipe"; }
        Interlocked.Exchange(ref _closed, 1);
        _out.Writer.TryComplete();
        foreach (var p in _pending.Values) p.TrySetResult((HelperStatus.Dead, 0));
        lock (_held) { _held.Clear(); _dropped.Clear(); }
        _pipe.Dispose();
        Log($"admin helper stopped: {why}; {ExitText(_process, 2000)}");
        _process.Dispose();
        _ended.TrySetResult();
    }

    bool Handle(ReadOnlySpan<byte> m)
    {
        switch (m[0])
        {
            case KindReply when m.Length == 16:
                // A reply nobody waits for any more (timed out) is dropped.
                if (_pending.TryRemove(BinaryPrimitives.ReadUInt32LittleEndian(m[4..]), out var p))
                {
                    // A status this build doesn't know is a failure, never a neighbouring one (Gone, say).
                    var st = BinaryPrimitives.ReadInt32LittleEndian(m[8..]);
                    p.TrySetResult((st is >= 0 and <= 4 ? (HelperStatus)st : HelperStatus.Failed, BinaryPrimitives.ReadInt32LittleEndian(m[12..])));
                }
                return true;
            case KindLog:
                // One line in debug.log per message, whatever it holds: no control characters (so no new lines).
                var text = Encoding.UTF8.GetString(m[1..]);
                Log(OneLine(text));
                return true;
            case KindEvent when m.Length == 24:
                var e = (HelperEvent)BinaryPrimitives.ReadInt32LittleEndian(m[4..]);
                var h = (IntPtr)BinaryPrimitives.ReadInt64LittleEndian(m[8..]);
                var v = BinaryPrimitives.ReadInt32LittleEndian(m[16..]);
                if (e is < HelperEvent.Gone or > HelperEvent.RecordBusy) return false;
                if (e != HelperEvent.StripShown) Log($"admin helper: {e} 0x{h.ToInt64():X} {v}");
                lock (_held)
                {
                    if (e is HelperEvent.Gone or HelperEvent.ReleasedHungHost) _held.Remove(h);
                    if (e == HelperEvent.Dropped) _dropped[h] = Environment.TickCount64;
                }
                try { Event?.Invoke(e, h, v); }
                catch (Exception ex) { Log($"admin helper: {e} failed: {ex.Message}"); }
                return true;
            default:
                return false;
        }
    }

    /// A log line as one plain line: control, format (bidi, zero-width) and line/paragraph separator characters
    /// become spaces, and it is cut at MaxLine characters.
    public static string OneLine(string text)
    {
        const int MaxLine = 512;
        var b = new StringBuilder(Math.Min(text.Length, MaxLine + 1));
        foreach (var ch in text)
        {
            if (b.Length == MaxLine) { b.Append('…'); break; }
            b.Append(char.IsControl(ch) || char.GetUnicodeCategory(ch) is System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator ? ' ' : ch);
        }
        return b.ToString();
    }

    /// A label the helper accepts (its StripSetup.PlainText): no control, format, separator, private-use,
    /// unassigned or Hangul filler characters, no unpaired surrogates, not blank, at most max UTF-16 units
    /// (cut between characters, with "…").
    public static string Label(string name, int max)
    {
        var b = new StringBuilder();
        foreach (var r in name.EnumerateRunes()) // an unpaired surrogate comes out as U+FFFD
        {
            if (r.Value is 0x115F or 0x1160 or 0x3164 or 0xFFA0) continue;
            var cat = System.Text.Rune.GetUnicodeCategory(r);
            if (cat is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned) continue;
            if (cat is System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.SpaceSeparator) { b.Append(' '); continue; }
            if (b.Length + r.Utf16SequenceLength > max - 1) { b.Append('…'); break; }
            b.Append(r.ToString());
        }
        var s = b.ToString().Trim();
        return s.Length == 0 || s == "…" ? "View" : s;
    }

    /// The Hands off list as the end of StripSetup's payload (FocusHelper's StripSetup): u16 count | u16 0, then per
    /// name u16 length (1..63) | 63 u16 chars, unused ones 0. At most 64 names; a name the helper would refuse (too
    /// long, a path, not plain text) is left out, in unsent, so one odd entry can't make it refuse every setup.
    public static byte[] HandsOffPayload(IReadOnlyList<string> names, out List<string> unsent)
    {
        const int ListHead = 4, NameSize = 128, MaxNames = 64, MaxName = 63;
        unsent = [];
        var ok = new List<string>();
        foreach (var n in names)
        {
            if (ok.Count < MaxNames && n.Length is >= 1 and <= MaxName && n.IndexOfAny(['\\', '/', ':']) < 0 && PlainName(n)) ok.Add(n);
            else unsent.Add(n);
        }
        var p = new byte[ListHead + ok.Count * NameSize];
        BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)ok.Count);
        for (var i = 0; i < ok.Count; i++)
        {
            var e = p.AsSpan(ListHead + i * NameSize, NameSize);
            BinaryPrimitives.WriteUInt16LittleEndian(e, (ushort)ok[i].Length);
            for (var k = 0; k < ok[i].Length; k++) BinaryPrimitives.WriteUInt16LittleEndian(e[(2 + k * 2)..], ok[i][k]);
        }
        return p;
    }

    /// The Hands off list as Focus sends it: all of it, or, when any entry can't be sent (unsent), "*" alone, which
    /// matches every app. The helper then follows no drag and opens no app's process, rather than miss the app that
    /// entry names. ViewManager tells the user which entry to fix.
    public static byte[] HandsOffSetup(IReadOnlyList<string> names, out List<string> unsent)
    {
        var p = HandsOffPayload(names, out unsent);
        return unsent.Count == 0 ? p : HandsOffPayload(["*"], out _);
    }

    /// The helper's StripSetup.PlainText: no control, format, separator, private-use, unassigned or Hangul filler
    /// characters, no unpaired surrogates, not blank.
    static bool PlainName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        for (var i = 0; i < s.Length;)
        {
            if (Rune.DecodeFromUtf16(s.AsSpan(i), out var r, out var n) != System.Buffers.OperationStatus.Done) return false;
            i += n;
            if (r.Value is 0x115F or 0x1160 or 0x3164 or 0xFFA0) return false;
            if (Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.PrivateUse
                or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.OtherNotAssigned) return false;
        }
        return true;
    }

    /// The exit code of the last helper whose end Focus saw, or -1.
    public static int LastExit = -1;

    /// Closes the pipe: the helper gives every window back and exits (it also exits when Focus does).
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _out.Writer.TryComplete();
        _pipe.Dispose();
    }

    static readonly string[] ExitNames = ["Ok", "Setup", "BadArgs", "FocusGone", "PipeCreate", "Connect", "ClientPid", "ClientStart", "NotParent", "NotFocusExe", "Protocol", "Disconnected"];
    static readonly int[] ExitCodes = [0, 10, 11, 12, 13, 14, 20, 21, 22, 23, 30, 31];

    /// The helper's exit code by name (FocusHelper's Program.Exit): it says which check failed.
    static string ExitText(SafeProcessHandle p, uint waitMs)
    {
        if (HelperInstall.WaitForSingleObject(p, waitMs) != 0 || !HelperInstall.GetExitCodeProcess(p, out var code)) return "still running";
        LastExit = (int)code;
        var i = Array.IndexOf(ExitCodes, (int)code);
        return $"exit {code}{(i >= 0 ? $" ({ExitNames[i]})" : "")}";
    }

    /// A helper Focus won't talk to must not linger.
    static void TerminateIfRunning(SafeProcessHandle p)
    {
        if (HelperInstall.WaitForSingleObject(p, 0) != 0) TerminateProcess(p, 1);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafePipeHandle CreatePipe(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(SafePipeHandle h, out uint pid);
    [DllImport("kernel32.dll")] static extern uint GetProcessId(SafeProcessHandle h);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(SafeProcessHandle h, uint code);
}
