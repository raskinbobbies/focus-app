using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using static FocusHelper.Native;

namespace FocusHelper;

/// The held record (docs/ELEVATED_APPS.md, "Held record"): every window a helper holds, as {hwnd, pid,
/// process start}, in held\held-<Focus's user SID>-<session id>.txt next to the exe: one per user and session, so
/// two signed-in users' helpers never overwrite each other's. FocusHelper-6 and older kept one held\held.txt for
/// all; a helper with no record of its own yet takes its session's entries from that one (Migrate). It outlives a
/// killed helper and a Focus crash, so the next helper can tell a window an earlier one held (ShowOrphan) from one
/// its app hid on purpose. The folder gets an Administrators + SYSTEM-only DACL and must be owned by one of them, so no Medium process can write
/// the record (Program Files\Focus is admin-only already; this doesn't rely on it). The file must be owned by
/// them too, one link, at most MaxBytes, and parse exactly, or it counts as empty.
///
/// Ops sends a new list under Gate (Save); a thread of its own writes it, so no op and no hook waits on the
/// disk. Stop writes it once more (Final under Gate, then WriteNow off it), with what is still held, still being
/// given back, or left from an earlier helper and not shown: an exit never drops an orphan's entry. Entries prune
/// themselves at the next load.
///
/// One helper at a time per record: each holds held-<sid>-<session>.lock open, shared with nobody, for its whole
/// life (Windows closes it when the process ends, killed or not). A helper started while an earlier one still
/// gives windows back and saves (Focus's restart doesn't wait for it) reads nothing and writes nothing until it gets
/// the lock: the record counts as unread (Writer), so the earlier helper's last save always lands first. Temp
/// files carry the process id too.
///
/// Locking: StateLock guards the lists only and is never held over a disk call, so Save (under Gate) never waits
/// on the disk. WriteLock is held around taking a list, writing it and marking it written, by the writer thread or
/// by WriteNow (never under Gate), so lists land in the order they were taken. Nothing is logged
/// under either (a log line waits on Focus).
///
/// The files are opened by path after the folder check. That is safe only because Focus refuses to start a helper
/// whose install folder isn't admin-only (HelperInstall: Plain, Hold adminOnly), so Medium can't swap the folder
/// before it is opened and held.
static unsafe class Records
{
    public readonly record struct Entry(IntPtr Hwnd, uint Pid, long Start);

    const string Header = "FocusHelper held 1";
    public const int MaxEntries = 64;
    const int MaxBytes = 4096;
    static IntPtr _dir; // held open without FILE_SHARE_DELETE: the folder can't be renamed or swapped while we run
    static IntPtr _lock; // the record's lock file, never closed (writer thread, or Open before it starts)
    static string _file = "", _tmp = "", _lockFile = "", _folder = "", _name = "";
    static readonly object StateLock = new(), WriteLock = new();
    static readonly AutoResetEvent Wake = new(false);
    // Under StateLock: the list waiting to be written, the one being written now, the last one on disk (null if
    // unknown: a write failed). Save skips a list equal to the newest of them.
    static Entry[]? _pending, _writing, _written;
    static bool _final; // Stop: only WriteNow writes from here on
    // The record couldn't be read at start: nothing is written until the writer has read it (it may hold an
    // earlier helper's orphans, which a write without them would drop). Set once in Open, cleared by the writer.
    static volatile bool _unread;
    public static bool Unread => _unread;
    static int _failures; // writes (or late reads) failed in a row: the writer backs off, and logs once; writer thread only
    static int _lockWaits; // tries for the lock an earlier helper held: the same; writer thread only

    /// After the client check: the folder, its DACL, and what an earlier helper left. Null and a reason if the
    /// record can't be used now (then ShowOrphan shows nothing). If only the read failed, the writer reads it
    /// again before its first write and hands what it finds to Ops.Carry.
    public static List<Entry>? Open(out string? why)
    {
        why = null;
        try
        {
            var exeDir = Path.GetDirectoryName(ImagePath(GetCurrentProcess()));
            if (string.IsNullOrEmpty(exeDir)) { why = "no exe folder"; return null; }
            var dir = Path.Combine(exeDir, "held");
            if (!MakeFolder(dir, out why)) return null;
            if (Program.FocusSid is not { } sid || !ProcessIdToSessionId(GetCurrentProcessId(), out var session)) { why = "no user or session"; return null; }
            var name = $"held-{sid}-{session}";
            (_folder, _name) = (dir, name);
            _file = Path.Combine(dir, name + ".txt");
            _tmp = Path.Combine(dir, $"{name}.{GetCurrentProcessId()}.tmp");
            _lockFile = Path.Combine(dir, name + ".lock");
            if (!TryLock())
            {
                // An earlier helper still runs (it may be saving its last list): the writer reads the record once it has
                // exited, and writes nothing before that.
                _unread = true;
                why = "an earlier helper still has it; read once that one has exited";
                new Thread(Writer) { IsBackground = true }.Start();
                Wake.Set();
                return null;
            }
            var list = Read(out why);
            if (list is { Count: 0 } && why == null) list = Migrate(Path.Combine(dir, "held.txt"), session);
            _unread = list == null; // left as it is until read: an earlier helper's orphans may be in it
            new Thread(Writer) { IsBackground = true }.Start();
            if (_unread) Wake.Set(); // read it again soon, held windows or not (an orphan-mode start needs it)
            return list;
        }
        catch (Exception e) { why = e.GetType().Name; return null; }
    }

    static bool MakeFolder(string dir, out string? why)
    {
        why = null;
#if HELPER_TEST
        var sddl = $"D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;{UserSid()})"; // non-elevated: the user stands in for Administrators
#else
        var sddl = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
#endif
        IntPtr sd;
        fixed (char* s = sddl)
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(s, 1, out sd, IntPtr.Zero)) { why = "security descriptor"; return false; }
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = sizeof(SECURITY_ATTRIBUTES), lpSecurityDescriptor = sd };
            bool made;
            fixed (char* p = dir) made = CreateDirectoryW(p, &sa);
            if (!made && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != ERROR_ALREADY_EXISTS) { why = "can't create the folder"; return false; }
            var h = OpenPlain(dir, READ_CONTROL | WRITE_DAC, FILE_SHARE_READ | FILE_SHARE_WRITE, directory: true, out _);
            if (h == IntPtr.Zero) { why = "the folder is a link or can't be opened"; return false; }
            if (!Test && !OwnedByAdmins(h)) { CloseHandle(h); why = "the folder isn't owned by Administrators"; return false; }
            // Made earlier, perhaps under a weaker parent: the DACL is set again every time, protected from inheritance.
            if (!GetSecurityDescriptorDacl(sd, out var present, out var dacl, out _) || present == 0
                || SetSecurityInfo(h, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero) != 0)
            { CloseHandle(h); why = "can't set the folder's DACL"; return false; }
            _dir = h;
            return true;
        }
        finally { LocalFree(sd); }
    }

    /// Before the writer starts: the one record FocusHelper-6 and older shared, read with the same checks. Only the
    /// entries whose process runs in this session move to this helper's own record: another session's stay in the
    /// old file for that session's helper (this one couldn't show them). Those of ended processes are dropped. The old
    /// file is rewritten with what is left (through a temp name of this helper's own), and deleted once nothing is;
    /// if it can't be read now, or this helper's entries can't be written, it is left as it is for a later start.
    static List<Entry> Migrate(string legacy, uint session)
    {
        var old = ReadOnce(legacy, out _, out _);
        if (old == null) return [];
        List<Entry> mine = [], rest = [];
        foreach (var e in old)
            if (ProcessIdToSessionId(e.Pid, out var s)) (s == session ? mine : rest).Add(e);
        if (mine.Count > 0 && Write([.. mine]) != 0) return mine; // held in memory; the writer tries again
        Write([.. rest], legacy, Path.ChangeExtension(_tmp, ".legacy.tmp")); // none left: deletes it
        return mine;
    }

    /// The record's lock, taken once and kept: false while another helper holds it (or it can't be made now).
    static bool TryLock()
    {
        if (_lock != IntPtr.Zero) return true;
#if HELPER_TEST
        var sddl = $"D:P(A;;FA;;;SY)(A;;FA;;;{UserSid()})";
#else
        var sddl = "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
#endif
        IntPtr sd, h;
        fixed (char* s = sddl)
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(s, 1, out sd, IntPtr.Zero)) return false;
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = sizeof(SECURITY_ATTRIBUTES), lpSecurityDescriptor = sd };
            fixed (char* f = _lockFile)
                h = CreateFileW(f, GENERIC_READ | GENERIC_WRITE, 0, (IntPtr)(&sa), OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        }
        finally { LocalFree(sd); }
        if (h == InvalidHandle || h == IntPtr.Zero) return false;
        _lock = h;
        // Temp files a killed helper of this record left: no helper of it writes now.
        try
        {
            foreach (var t in Directory.EnumerateFiles(_folder, _name + ".*.tmp"))
                fixed (char* p = t) DeleteFileW(p);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return true;
    }

#if HELPER_TEST
    const bool Test = true;
#else
    const bool Test = false;
#endif

    /// The record as an earlier helper left it. No file: nothing held. A file that can't be opened or read (an
    /// earlier helper still renaming its last list in, a scanner, a delete pending) is tried again for about a
    /// second, then null: nothing is written until the writer reads it (Writer), so no write replaces entries it
    /// never saw. One that isn't trusted or doesn't parse counts as empty, and the next write replaces it.
    static List<Entry>? Read(out string? why)
    {
        for (var i = 0; ; i++)
        {
            var list = ReadOnce(_file, out why, out var error);
            if (list != null) return list;
            if (i == 19) { why = $"can't read it (error {error}), left as it is until a later read succeeds"; return null; }
            Thread.Sleep(50);
        }
    }

    static List<Entry>? ReadOnce(string file, out string? why, out int error)
    {
        why = null;
        var h = OpenPlain(file, GENERIC_READ, FILE_SHARE_READ, directory: false, out var info, out error);
        if (h == IntPtr.Zero)
        {
            if (error is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND) return []; // none: nothing held
            if (error == NotPlain) { why = "not trusted, ignored"; return []; } // a link or a folder: the rename replaces it
            return null; // in use, delete pending, denied: maybe for a moment
        }
        var bytes = new byte[MaxBytes + 1];
        uint n;
        try
        {
            if ((!Test && !OwnedByAdmins(h)) || info.Links != 1 || info.SizeHigh != 0 || info.SizeLow > MaxBytes) { why = "not trusted, ignored"; return []; }
            fixed (byte* b = bytes)
                if (!ReadFile(h, b, (uint)bytes.Length, out n, IntPtr.Zero)) { error = Failed(); return null; }
        }
        finally { CloseHandle(h); }
        var list = Parse(bytes.AsSpan(0, (int)n));
        if (list == null) why = "malformed, ignored";
        return list ?? [];
    }

    /// Exactly the header, then at most MaxEntries lines "HWND pid start" (upper-case hex, decimal, decimal),
    /// each ending in \n, no HWND twice. Anything else: null.
    static List<Entry>? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxBytes) return null;
        foreach (var c in data) if (c is not ((byte)'\n' or (byte)' ' or >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z')) return null;
        var text = Encoding.ASCII.GetString(data);
        if (!text.EndsWith('\n')) return null;
        var lines = text[..^1].Split('\n');
        if (lines[0] != Header || lines.Length - 1 > MaxEntries) return null;
        var list = new List<Entry>();
        var seen = new HashSet<IntPtr>();
        for (var i = 1; i < lines.Length; i++)
        {
            var f = lines[i].Split(' ');
            if (f.Length != 3 || f[0].Length is 0 or > 16 || f[1].Length is 0 or > 10 || f[2].Length is 0 or > 19) return null;
            foreach (var c in f[0]) if (c is not (>= '0' and <= '9' or >= 'A' and <= 'F')) return null;
            if (!ulong.TryParse(f[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hwnd) || hwnd == 0
                || !uint.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0
                || !long.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out var start) || start <= 0)
                return null;
            var e = new Entry((IntPtr)(long)hwnd, pid, start);
            if (!seen.Add(e.Hwnd)) return null;
            list.Add(e);
        }
        return list;
    }

    static byte[] Format(Entry[] list)
    {
        var sb = new StringBuilder(Header).Append('\n');
        foreach (var e in list)
            sb.Append(((ulong)(long)e.Hwnd).ToString("X", CultureInfo.InvariantCulture)).Append(' ')
              .Append(e.Pid.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(e.Start.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// Under Ops' Gate: the list to record now (at most MaxEntries). Written soon, off this thread: only StateLock
    /// is taken here, never the disk. After Final it is WriteNow's to write.
    public static void Save(List<Entry> list)
    {
        if (_dir == IntPtr.Zero) return;
        var now = list.ToArray();
        lock (StateLock)
        {
            var last = _pending ?? _writing ?? _written;
            if (last != null && last.AsSpan().SequenceEqual(now)) return;
            _pending = now;
            if (_final) return;
        }
        Wake.Set();
    }

    /// A write that fails (the file open elsewhere, say a scanner) is tried again until it lands or a newer list
    /// replaces it: every 200 ms for the first 10 tries, then every 5 s. The 10th failure in a row is logged.
    /// A record unread at start is read first, on the same schedule; its entries go to Ops.Carry, whose Save
    /// brings the list this writes up to date, and only then is anything written.
    static void Writer()
    {
        var retry = false;
        while (true)
        {
            Wake.WaitOne(!retry ? Timeout.Infinite : _failures < 10 && _lockWaits < 150 ? 200 : 5000);
            retry = false;
            if (_unread)
            {
                lock (StateLock) if (_final) continue; // Stop: WriteNow writes nothing over an unread record
                if (!TryLock())
                {
                    // An earlier helper is still giving back and saving (Stop: about 5.5 s at most): every 200 ms for 30 s.
                    retry = true;
                    if (++_lockWaits == 150)
                    {
                        Program.Log("held record: an earlier helper still has it, so nothing is recorded; retrying every 5 s");
                        Program.Send(Protocol.Evt(Event.RecordBusy, IntPtr.Zero)); // Focus tells the user once
                    }
                    continue;
                }
                var found = ReadOnce(_file, out var why, out var readError);
                if (found == null)
                {
                    retry = true;
                    if (++_failures == 10) Program.Log($"held record: still can't read it (error {readError}), so nothing is recorded; retrying every 5 s");
                    continue;
                }
                _failures = 0;
                // Carry clears _unread (MarkRead) under Gate, with the entries merged: a Final under Gate before it
                // still sees the record unread (no write), one after it lists them.
                Ops.Carry(found); // its Save replaces _pending with a list that keeps the earlier helper's entries
                Program.Log(why == null ? "held record: read it, recording again" : $"held record: read it ({why}), recording again");
                Wake.Set(); // and write it (Save skips the wake when the list didn't change)
                continue;
            }
            Entry[] list;
            int error;
            // Taken, written and marked under WriteLock, as in WriteNow: lists land in the order they were taken, so
            // WriteNow (Adopt's, FocusHelper-9) never has its newer list overwritten by an older one taken before it.
            lock (WriteLock)
            {
                lock (StateLock)
                {
                    if (_final || _pending is null) continue;
                    list = _pending;
                    _pending = null;
                    _writing = list;
                }
                // Final came meanwhile: WriteNow has a newer list, and this one must not land after it.
                bool stale;
                lock (StateLock) stale = _final;
                error = stale ? 0 : Write(list);
                lock (StateLock)
                {
                    // After Final the list is WriteNow's: this one is dropped (never queued again behind it), and
                    // _writing is left alone unless it is still this list.
                    if (_final) { if (ReferenceEquals(_writing, list)) _writing = null; continue; }
                    _writing = null;
                    _written = error == 0 ? list : null;
                    if (error != 0) _pending ??= list;
                }
            }
            if (error == 0) { _failures = 0; continue; }
            retry = true;
            if (++_failures == 10) Program.Log($"held record: can't write it (error {error}), retrying every 5 s");
        }
    }

    /// Under Ops' Gate, once an unread record's entries are in Ops' Carried: writes may go ahead.
    public static void MarkRead() => _unread = false;

    /// Stop, under Gate: the last list. From here on only WriteNow writes, and a Save after this (a give-back
    /// that ends meanwhile) replaces the list it writes.
    public static void Final(List<Entry> list)
    {
        if (_dir == IntPtr.Zero) return;
        lock (StateLock) { _final = true; _pending = list.ToArray(); }
    }

    /// Off Gate: the list written now, up to `tries` tries. Stop, after Final: the last list (the process ends next).
    /// Adopt (FocusHelper-9), one try: a fresh hold is on disk before Focus hears of it, so a helper killed right
    /// after still leaves it in the record (ShowOrphan). A list the writer has taken is on disk once WriteLock is
    /// free; one that fails here goes back to the writer, which retries on its own schedule.
    public static void WriteNow(int tries = 10)
    {
        if (_dir == IntPtr.Zero || _unread) return; // never over a record it couldn't read
        for (var failed = 0; failed < tries;)
        {
            int error;
            lock (WriteLock)
            {
                Entry[] now;
                lock (StateLock)
                {
                    if (_pending is null) return;
                    now = _pending;
                    _pending = null;
                    _writing = now;
                }
                error = Write(now);
                lock (StateLock)
                {
                    _writing = null;
                    _written = error == 0 ? now : null;
                    if (error != 0) _pending ??= now;
                }
            }
            if (error != 0 && ++failed < tries) Thread.Sleep(50);
        }
        Wake.Set(); // tries used up: the writer takes it from here (after Final it writes nothing)
    }

    static int LastError => System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
    static int Failed() => LastError is var e && e != 0 ? e : -1; // never 0 (success) for a failure

    /// Under WriteLock: 0, or the Win32 error that stopped it. A fresh temp file (CREATE_NEW: never through an
    /// existing file or link), then a rename over the record. An empty list deletes the record.
    static int Write(Entry[] list) => Write(list, _file, _tmp);

    static int Write(Entry[] list, string file, string tmp)
    {
        if (list.Length == 0)
        {
            fixed (char* f = file)
                return DeleteFileW(f) || LastError == ERROR_FILE_NOT_FOUND ? 0 : Failed();
        }
        var bytes = Format(list);
        fixed (char* t = tmp)
        {
            DeleteFileW(t);
            // Owned by Administrators explicitly: under the "object creator" default-owner policy the file would be
            // the user's, and Read would refuse it.
#if HELPER_TEST
            var sddl = $"D:P(A;;FA;;;SY)(A;;FA;;;{UserSid()})";
#else
            var sddl = "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
#endif
            IntPtr sd, h;
            fixed (char* s = sddl)
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(s, 1, out sd, IntPtr.Zero)) return Failed();
            int error;
            try
            {
                var sa = new SECURITY_ATTRIBUTES { nLength = sizeof(SECURITY_ATTRIBUTES), lpSecurityDescriptor = sd };
                h = CreateFileW(t, GENERIC_WRITE, 0, (IntPtr)(&sa), CREATE_NEW, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH, IntPtr.Zero);
                error = Failed();
            }
            finally { LocalFree(sd); }
            if (h == InvalidHandle || h == IntPtr.Zero) return error;
            bool ok;
            fixed (byte* b = bytes) ok = WriteFile(h, b, (uint)bytes.Length, out var n, IntPtr.Zero) && n == bytes.Length;
            error = Failed();
            CloseHandle(h);
            fixed (char* f = file)
                if (!ok || !MoveFileExW(t, f, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
                {
                    if (ok) error = Failed();
                    DeleteFileW(t);
                    return error;
                }
        }
        return 0;
    }
}
