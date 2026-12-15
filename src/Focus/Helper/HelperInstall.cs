using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FocusApp;

/// Admin helper step 2 (docs/ELEVATED_APPS.md, route b): where FocusHelper.exe is installed, the hash this
/// build pins, and the three elevated starts, one UAC prompt each: a cmd /D copy chain (install or update), cmd /D rmdir
/// (remove) and the helper itself. Nothing from a folder this user can change ever runs elevated: the helper
/// starts only from an admin-only folder, held open and hashed first. Blocking calls: run them off the UI
/// thread, on an STA thread (ShellExecuteEx). No WPF here, so the smoke test can build this file alone.
static class HelperInstall
{
    public const string ExeName = "FocusHelper.exe";
    public enum State { NotInstalled, Installed, Mismatch, Unsafe, NoPin }
    public enum Outcome { Ok, Declined, Failed }

    public static Action<string> Log = _ => { };

    /// Every helper bump leaves the installed copy on the old hash (Mismatch) until the user updates it: Install
    /// overwrites it, so Focus offers Update, never Remove (Remove then Install takes two prompts and two drops).
    public const string MismatchText = "The admin helper doesn't match this build. Update it in Settings.";

    /// The button an admin window's drop offers for a state (AdminHelper.OnAdminDrop), or null for none.
    public static string? DropAction(State s) => s switch
    {
        State.NotInstalled => "Install",
        State.Mismatch => "Update",
        State.Installed => "Start",
        _ => null,
    };

    /// The hidden-admin-windows offer's button when the helper can't start as it is (ViewManager.OfferHiddenAdminOrphans):
    /// install or update it, then show them. Null: Focus can't fix it from here (Unsafe, NoPin), so it says where to look.
    public static string? OrphanInstallAction(State s) => s switch
    {
        State.NotInstalled => "Install helper",
        State.Mismatch => "Update helper",
        _ => null,
    };

#if FOCUS_HELPER_TEST
    public static string InstallDir = DefaultInstallDir();
    public static string? Pin = ReadPin();
    public static Func<string, string, (Outcome, SafeProcessHandle?)>? TestElevate; // stands in for the UAC start
    public static bool TestTrustFolder; // a scratch folder stands in for Program Files
#else
    public static readonly string InstallDir = DefaultInstallDir();
    /// The SHA-256 of tools/helper/FocusHelper-<v>.exe, embedded at build (Focus.csproj, PinFocusHelper).
    public static readonly string? Pin = ReadPin();
#endif

    public static string InstalledExe => Path.Combine(InstallDir, ExeName);
    /// Where this build's FocusHelper.exe sits (next to Focus.exe): what an install copies.
    public static string BuildDir => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    static string System32 => Environment.SystemDirectory; // GetSystemDirectory, not %windir%

    /// Program Files from its known folder (machine-wide), never the %ProgramFiles% variable.
    static string DefaultInstallDir() =>
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) is { Length: > 3 } pf ? Path.Combine(pf, "Focus") : "";

    static string? ReadPin()
    {
        foreach (var a in typeof(HelperInstall).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            if (a.Key == "FocusHelperSha256" && a.Value is { Length: 64 } v && v.All(Uri.IsHexDigit)) return v.ToUpperInvariant();
        return null;
    }

    /// An absolute local path of plain characters only: nothing cmd or robocopy could read as syntax.
    static bool Plain(string p) => p.Length > 3 && Path.IsPathFullyQualified(p) && !p.StartsWith(@"\\")
        && p.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '\\' or ':' or '(' or ')' or '.' or '-' or '_');

    /// A file opened for reading with writes and deletes shut out, so it can't be changed, replaced or renamed
    /// while held; its folder is held the same way, so the folder can't be renamed or swapped either.
    public sealed class Held(SafeFileHandle dir, SafeFileHandle file) : IDisposable
    {
        public string Hash = "";
        /// An alternate data stream on the file (robocopy would copy it), or null.
        public string? Stream;
        /// The pinned bytes, and nothing else attached.
        public bool Matches => Hash == Pin && Stream == null;
        public SafeFileHandle File => file;
        public void Dispose() { file.Dispose(); dir.Dispose(); }
    }

    /// Holds path open (Held), refused if the path has a link or junction in it. adminOnly: also refused unless
    /// neither the file nor its folder can be changed from this non-elevated process. Both null: no such file.
    public static (Held? held, string? why) Hold(string path, bool adminOnly)
    {
        var folder = Path.GetDirectoryName(path)!;
        var dir = CreateFileW(folder, FILE_LIST_DIRECTORY | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (dir.IsInvalid) return Fail(dir, "folder");
        var file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (file.IsInvalid) { dir.Dispose(); return Fail(file, "file"); }
        var held = new Held(dir, file);
        string? why = null;
        try
        {
#if FOCUS_HELPER_TEST
            adminOnly &= !TestTrustFolder;
#endif
            why = !SamePath(dir, folder) ? $"{folder} is a link or junction"
                : !SamePath(file, path) ? $"{path} is a link"
                : !adminOnly ? null
                : Changeable(folder, isDir: true) is { } d ? $"{folder} grants {d}"
                : Changeable(path, isDir: false) is { } f ? $"{path} grants {f}" : null;
            if (why == null) (held.Hash, held.Stream) = (Sha256(file), ExtraStream(file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = e.Message; }
        if (why == null) return (held, null);
        held.Dispose();
        return (null, why);

        static (Held?, string?) Fail(SafeFileHandle h, string what)
        {
            var e = Marshal.GetLastPInvokeError();
            h.Dispose();
            return (null, e is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND ? null : $"{what}: error {e}");
        }
    }

    static bool SamePath(SafeFileHandle h, string path) =>
        FinalPath(h) is { } p && string.Equals(p, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);

    /// The drive-letter path the handle resolves to (any link or junction followed), or null for anything else
    /// (a UNC path, or a volume without a drive letter).
    static string? FinalPath(SafeFileHandle h)
    {
        var buf = new char[1024];
        var n = GetFinalPathNameByHandleW(h, buf, buf.Length, 0);
        if (n == 0 || n >= buf.Length) return null;
        var p = new string(buf, 0, (int)n);
        return p.StartsWith(@"\\?\") && !p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? p[4..] : null;
    }

    /// Which write right this process has on path, or null if none. Each is tried on its own; only "access
    /// denied" counts as no. Anything else (granted, or granted but in use by our own hold) counts as yes.
    static string? Changeable(string path, bool isDir)
    {
        (uint right, string name)[] rights = isDir
            ? [(FILE_ADD_FILE, "add file"), (FILE_ADD_SUBDIRECTORY, "add folder"), (FILE_DELETE_CHILD, "delete child"), (DELETE, "delete"), (WRITE_DAC, "change permissions"), (WRITE_OWNER, "take ownership")]
            : [(FILE_WRITE_DATA, "write"), (FILE_APPEND_DATA, "append"), (DELETE, "delete"), (WRITE_DAC, "change permissions"), (WRITE_OWNER, "take ownership")];
        foreach (var (right, name) in rights)
        {
            using var h = CreateFileW(path, right, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, isDir ? FILE_FLAG_BACKUP_SEMANTICS : 0, IntPtr.Zero);
            var e = Marshal.GetLastPInvokeError();
            if (!h.IsInvalid || e != ERROR_ACCESS_DENIED) return name;
        }
        return null;
    }

    /// The first alternate data stream on the file (FileStreamInfo through the handle), or null.
    static string? ExtraStream(SafeFileHandle h)
    {
        var buf = new byte[65536];
        if (!GetFileInformationByHandleEx(h, 7, buf, buf.Length)) return "(streams unreadable)"; // 7 = FileStreamInfo
        for (var at = 0; ;)
        {
            var next = BitConverter.ToInt32(buf, at);
            var name = System.Text.Encoding.Unicode.GetString(buf, at + 24, BitConverter.ToInt32(buf, at + 4));
            if (name != "::$DATA") return name;
            if (next == 0) return null;
            at += next;
        }
    }

    static string Sha256(SafeFileHandle h)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[81920];
        long at = 0;
        for (int n; (n = RandomAccess.Read(h, buf, at)) > 0; at += n) sha.AppendData(buf, 0, n);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// What is installed now (hashes it: a few ms). why: what made it Unsafe, for the log. With no FocusHelper.exe
    /// the folder is still checked (or, if it doesn't exist, the one it would be made in): a link there, or one this
    /// user can change, is Unsafe, not NotInstalled.
    public static State Check(out string? why)
    {
        why = null;
        if (Pin == null) return State.NoPin;
        if (!Plain(InstallDir)) { why = $"install folder \"{InstallDir}\""; return State.Unsafe; }
        var (held, w) = Hold(InstalledExe, adminOnly: true);
        why = w;
        using (held)
            if (held != null)
            {
                if (held.Stream != null) why = $"extra stream {held.Stream}";
                if (!held.Matches) return State.Mismatch;
                if (StrayInInstallDir() is { } stray) { why = stray; return State.Unsafe; }
                return State.Installed;
            }
        if (w != null) return State.Unsafe;
        var (dir, dw) = HoldInstallDir();
        using (dir) { why = dw; return dir == null ? State.Unsafe : State.NotInstalled; }
    }

    /// The install folder, or the folder it would be made in if it doesn't exist yet, held open with renames and
    /// deletes shut out: refused if its path has a link or junction in it, or if this process can change it. The
    /// handle, or null and why.
    static (SafeFileHandle? dir, string? why) HoldInstallDir()
    {
        var path = Directory.Exists(InstallDir) ? InstallDir : Path.GetDirectoryName(InstallDir)!;
        var h = CreateFileW(path, FILE_LIST_DIRECTORY | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid) { var e = Marshal.GetLastPInvokeError(); h.Dispose(); return (null, $"{path}: error {e}"); }
        var check = true;
#if FOCUS_HELPER_TEST
        check = !TestTrustFolder;
#endif
        string? why;
        try { why = !SamePath(h, path) ? $"{path} is a link or junction" : check && Changeable(path, isDir: true) is { } right ? $"{path} grants {right}" : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = e.Message; }
        if (why == null) return (h, null);
        h.Dispose();
        return (null, why);
    }

    /// The names that may sit in the install folder: the helper, its held records' folder, and the install chain's
    /// staging files (left only by a chain that was stopped midway; none is ever loaded).
    static readonly string[] InstallFiles = [ExeName, "FocusHelper.exe.new", "FocusHelper.sha256.new", "FocusHelper.streams.new"];

    /// Anything else in the install folder, or null. FocusHelper.exe imports DLLs that aren't KnownDLLs (bcrypt.dll,
    /// the CRT's api-ms-win-crt-*), and Windows looks for those in the exe's folder first, before the helper's
    /// first line can stop it: a DLL planted there would run elevated.
    internal static string? Stray(IEnumerable<(string Name, bool IsDir)> entries)
    {
        foreach (var (name, isDir) in entries)
            if (isDir ? !name.Equals("held", StringComparison.OrdinalIgnoreCase) : !InstallFiles.Contains(name, StringComparer.OrdinalIgnoreCase))
                return name;
        return null;
    }

    static string? StrayInInstallDir()
    {
        try
        {
            var entries = new DirectoryInfo(InstallDir).EnumerateFileSystemInfos().Select(i => (i.Name, (i.Attributes & FileAttributes.Directory) != 0));
            return Stray(entries) is { } name ? $"{Path.Combine(InstallDir, name)} isn't the helper's" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"{InstallDir}: {e.Message}"; }
    }

    /// Copies this build's FocusHelper.exe into Program Files with one elevated cmd /D chain (one prompt), then
    /// checks the installed file. The build's copy is held unchangeable and hashed before the prompt and until
    /// the chain ends. Focus's view of a path isn't the elevated one, though (a per-session drive remap, or code
    /// injected into Focus, can make the two read different bytes), so the elevated side checks too: it copies
    /// to a staging name in the admin-only folder, hashes that copy with certutil and renames it into place
    /// only if it has the pinned hash; otherwise it deletes it. Null why: installed.
    public static (Outcome, string? why) Install(IntPtr owner)
    {
        if (Pin is not { Length: 64 } pin || !pin.All(Uri.IsHexDigit)) return (Outcome.Failed, "This build has no admin helper.");
        if (!Plain(InstallDir) || !Plain(BuildDir))
            return (Outcome.Failed, "Focus can't install the admin helper from this folder.");
        // As for Remove: an elevated copy and rename into a folder this user can change could be steered elsewhere.
        // Held until the chain ends, so it can't be renamed or swapped meanwhile.
        var (dir, refused) = GuardInstallDir("installed");
        if (dir == null) return (Outcome.Failed, refused);
        var (held, _) = Hold(Path.Combine(BuildDir, ExeName), adminOnly: false);
        using (dir)
        using (held)
        {
            if (held == null || held.Hash != pin) return (Outcome.Failed, "The admin helper next to Focus.exe doesn't match this build, so Focus won't install it.");
            if (held.Stream is { } stream) { Log($"admin helper: not installed: extra stream {stream}"); return (Outcome.Failed, StreamWhy(stream)); }
            // The path the held handle resolves to, not BuildDir (Hold checked that the two agree).
            if (FinalPath(held.File) is not { } src || !Plain(src))
                return (Outcome.Failed, "Focus can't install the admin helper from this folder.");
            var (o, p) = Elevate(Path.Combine(System32, "cmd.exe"), InstallChain(src, pin), owner);
            if (o != Outcome.Ok) return (o, o == Outcome.Declined ? "Focus didn't install the admin helper." : "Couldn't install the admin helper.");
            var code = WaitExit(p!, 60_000);
            Log($"admin helper: install exit {code}");
            switch (code)
            {
                case 0: break;
                case InstallBadHash: return (Outcome.Failed, "The copied admin helper didn't match this build, so it was deleted again. Nothing was installed.");
                case InstallExtraStream: return (Outcome.Failed, "The copied admin helper had extra data attached, so it was deleted again. Nothing was installed.");
                // move fails for more than a running helper (a locked or read-only file, say): say what happened.
                case InstallMoveFailed: return (Outcome.Failed, "Couldn't put the admin helper in place, so nothing was changed. Restart Focus and try again.");
                default: return (Outcome.Failed, "Couldn't install the admin helper.");
            }
        }
        return Check(out var why) switch
        {
            State.Installed => (Outcome.Ok, null),
            State.Mismatch => (Outcome.Failed, MismatchText),
            _ => (Outcome.Failed, $"Couldn't install the admin helper{(why != null ? $" ({why})" : "")}."),
        };
    }

    internal const int InstallCopyFailed = 2, InstallBadHash = 3, InstallMoveFailed = 4, InstallExtraStream = 5;

    /// Why the build's FocusHelper.exe, with the pinned bytes, isn't installed: an alternate data stream on it. A
    /// zip extracted by Explorer marks every file it extracts with Zone.Identifier (the "downloaded" mark).
    /// Any other stream (antivirus or sync software tags files) is named, with the PowerShell line that removes it,
    /// when its name is plain enough to show and quote; else how to list it.
    internal static string StreamWhy(string stream, string? file = null)
    {
        if (stream.Equals(":Zone.Identifier:$DATA", StringComparison.OrdinalIgnoreCase))
            return $"Windows blocked {ExeName} because it came from the internet, so Focus won't install it. Right-click {ExeName} in Focus's folder, choose Properties, tick Unblock, then try again.";
        file ??= Path.Combine(BuildDir, ExeName);
        var name = stream.StartsWith(':') && stream.EndsWith(":$DATA", StringComparison.Ordinal) ? stream[1..^6] : "";
        var head = $"{ExeName} next to Focus.exe has extra data attached";
        return name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ' ') && Plain(file)
            ? $"{head} (the \"{name}\" stream, often added by antivirus or sync software), so Focus won't install it. Remove it in PowerShell with: Remove-Item -LiteralPath \"{file}\" -Stream \"{name}\" and try again."
            : $"{head}, so Focus won't install it. In PowerShell, Get-Item -LiteralPath \"{file}\" -Stream * lists it; remove it with Remove-Item -Stream, then try again.";
    }

    /// The elevated install, for cmd /D /V:OFF /C. Every path is Plain and quoted and the pin is hex, so nothing
    /// in them reads as cmd syntax. Only cmd built-ins and full System32 paths run, and there is no pipe: cmd
    /// starts a pipe's sides through %COMSPEC%, which the user's environment sets. Exit 0: copied, hashed by
    /// the elevated side and renamed into place. copy takes every stream of the file and certutil hashes only the
    /// main one, so the staged copy must also have no other stream: dir /R lists each as "name:stream:$DATA".
    /// InstallCopyFailed, InstallBadHash, InstallMoveFailed, InstallExtraStream: not, and the staging files are deleted.
    internal static string InstallChain(string src, string pin)
    {
        static string Q(string p) => $"\"{p}\"";
        var (dst, staged, sums) = (Q(InstalledExe), Q(InstalledExe + ".new"), Q(Path.Combine(InstallDir, "FocusHelper.sha256.new")));
        var streams = Q(Path.Combine(InstallDir, "FocusHelper.streams.new"));
        var (certutil, findstr) = (Q(Path.Combine(System32, "certutil.exe")), Q(Path.Combine(System32, "findstr.exe")));
        return $"/D /V:OFF /C mkdir {Q(InstallDir)} 2>nul"
            + $" & (copy /B /Y {Q(src)} {staged} >nul || (del /F /Q {staged} 2>nul & exit {InstallCopyFailed}))"
            + $" & ({certutil} -hashfile {staged} SHA256 >{sums} && {findstr} /X /I /C:{pin} {sums} >nul"
            + $" || (del /F /Q {staged} 2>nul & del /F /Q {sums} 2>nul & exit {InstallBadHash}))"
            + $" & del /F /Q {sums}"
            + $" & dir /R {staged} >{streams}"
            + $" & ({findstr} /L /C::$DATA {streams} >nul && (del /F /Q {staged} 2>nul & del /F /Q {streams} 2>nul & exit {InstallExtraStream}))"
            + $" & del /F /Q {streams}"
            + $" & (move /Y {staged} {dst} >nul || (del /F /Q {staged} 2>nul & exit {InstallMoveFailed}))";
    }

    /// Removes C:\Program Files\Focus with elevated cmd /D (no AutoRun) and its built-in rmdir (one prompt).
    public static (Outcome, string? why) Remove(IntPtr owner)
    {
        if (!Plain(InstallDir) || !InstallDir.EndsWith(@"\Focus", StringComparison.OrdinalIgnoreCase))
            return (Outcome.Failed, "Focus can't remove the admin helper from here.");
        // An elevated rmdir /S of a folder this user can change could be steered elsewhere (links planted inside).
        // Not held over the prompt: rmdir must delete it.
        var (dir, refused) = GuardInstallDir("removed");
        if (dir == null) return (Outcome.Failed, refused);
        dir.Dispose();
        var (o, p) = Elevate(Path.Combine(System32, "cmd.exe"), $"/D /V:OFF /C rmdir /S /Q \"{InstallDir}\"", owner);
        if (o != Outcome.Ok) return (o, o == Outcome.Declined ? "Focus didn't remove the admin helper." : "Couldn't remove the admin helper.");
        Log($"admin helper: rmdir exit {WaitExit(p!, 60_000)}");
        return Directory.Exists(InstallDir) ? (Outcome.Failed, "Couldn't remove the admin helper.") : (Outcome.Ok, null);
    }

    /// The install folder held (HoldInstallDir), or null and what to tell the user.
    static (SafeFileHandle?, string?) GuardInstallDir(string verb)
    {
        var (dir, why) = HoldInstallDir();
        if (dir != null) return (dir, null);
        Log($"admin helper: not {verb}: {why}");
        return (null, "The admin helper's folder isn't safe to use (a link, or it can be changed without admin rights). Remove it by hand.");
    }

    /// Starts the installed helper elevated (the per-session prompt) with the pipe name, Focus's pid and its
    /// process start time. The file is held unchangeable from before its hash check until Windows has
    /// created the process, so the bytes checked are the bytes that run. orphans: the helper's orphan mode
    /// (ShowOrphan), only from the offer to show admin windows the last session left hidden.
    public static (Outcome, SafeProcessHandle?, string? why) Start(string pipe, IntPtr owner, bool orphans = false)
    {
        if (Pin == null) return (Outcome.Failed, null, "This build has no admin helper.");
        if (!Plain(InstallDir)) return (Outcome.Failed, null, "The admin helper's folder isn't safe to use.");
        var (held, why) = Hold(InstalledExe, adminOnly: true);
        if (held == null)
        {
            if (why != null) Log($"admin helper: not started: {why}");
            return (Outcome.Failed, null, why == null ? "The admin helper isn't installed." : "The admin helper's folder isn't safe to use.");
        }
        using (held)
        {
            if (!held.Matches) return (Outcome.Failed, null, MismatchText);
            if (StrayInInstallDir() is { } stray) { Log($"admin helper: not started: {stray}"); return (Outcome.Failed, null, "The admin helper's folder isn't safe to use."); }
            if (!GetProcessTimes(GetCurrentProcess(), out var started, out _, out _, out _)) return (Outcome.Failed, null, "Couldn't start the admin helper.");
            var (o, p) = Elevate(InstalledExe, $"{pipe} {Environment.ProcessId} {started}{(orphans ? " orphans" : "")}", owner);
            return (o, p, o == Outcome.Ok ? null : "Couldn't start the admin helper.");
        }
    }

    /// ShellExecuteEx verb runas with a full path, System32 as the working folder and the window hidden.
    /// The verb is looked up in HKLM's exefile class: the merged HKCR would let a per-user
    /// HKCU\Software\Classes\exefile\shell\runas decide what this prompt runs.
    static (Outcome, SafeProcessHandle?) Elevate(string file, string args, IntPtr owner)
    {
#if FOCUS_HELPER_TEST
        if (TestElevate != null) return TestElevate(file, args);
#endif
        using var cls = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\exefile");
        if (cls == null) return (Outcome.Failed, null);
        var info = new SHELLEXECUTEINFOW
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFOW>(), fMask = SEE_MASK_CLASSKEY | SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI,
            hwnd = owner, lpVerb = "runas", lpFile = file, lpParameters = args, lpDirectory = System32, nShow = 0, // SW_HIDE
            hkeyClass = cls.Handle.DangerousGetHandle(),
        };
        var ok = ShellExecuteExW(ref info);
        var e = Marshal.GetLastPInvokeError();
        GC.KeepAlive(cls);
        if (ok && info.hProcess != IntPtr.Zero) return (Outcome.Ok, new SafeProcessHandle(info.hProcess, true));
        Log($"admin helper: {Path.GetFileName(file)} not started: {(ok ? "no process" : $"error {e}")}");
        return (ok || e != ERROR_CANCELLED ? Outcome.Failed : Outcome.Declined, null);
    }

    /// The exit code, or -1 if it didn't end within ms.
    public static int WaitExit(SafeProcessHandle p, int ms)
    {
        using (p) return WaitForSingleObject(p, (uint)ms) == 0 && GetExitCodeProcess(p, out var code) ? (int)code : -1;
    }

    const uint GENERIC_READ = 0x80000000, SYNCHRONIZE = 0x100000, DELETE = 0x10000, WRITE_DAC = 0x40000, WRITE_OWNER = 0x80000;
    const uint FILE_LIST_DIRECTORY = 1, FILE_WRITE_DATA = 2, FILE_ADD_FILE = 2, FILE_APPEND_DATA = 4, FILE_ADD_SUBDIRECTORY = 4, FILE_DELETE_CHILD = 0x40;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4, OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    const int ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3, ERROR_ACCESS_DENIED = 5, ERROR_CANCELLED = 1223;
    const uint SEE_MASK_CLASSKEY = 3, SEE_MASK_NOCLOSEPROCESS = 0x40, SEE_MASK_NOASYNC = 0x100, SEE_MASK_FLAG_NO_UI = 0x400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHELLEXECUTEINFOW
    {
        public int cbSize; public uint fMask; public IntPtr hwnd;
        public string? lpVerb, lpFile, lpParameters, lpDirectory;
        public int nShow; public IntPtr hInstApp, lpIDList; public string? lpClass;
        public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon, hProcess;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, char[] buf, int len, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, byte[] buf, int len);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW info);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(SafeProcessHandle h, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(SafeProcessHandle h, out uint code);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);
}
