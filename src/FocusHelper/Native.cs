using System;
using System.Runtime.InteropServices;

// Any DLL loaded lazily comes from System32 only, never from the exe's folder.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]

namespace FocusHelper;

static unsafe partial class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_BASIC_INFORMATION { public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }
    [StructLayout(LayoutKind.Sequential)]
    public struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }

    public const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800;
    public const int TokenUser = 1;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, SYNCHRONIZE = 0x100000;
    public const uint TOKEN_QUERY = 0x8;
    public const uint PIPE_ACCESS_DUPLEX = 3, FILE_FLAG_FIRST_PIPE_INSTANCE = 0x80000;
    public const uint PIPE_TYPE_MESSAGE = 4, PIPE_READMODE_MESSAGE = 2, PIPE_REJECT_REMOTE_CLIENTS = 8;
    public const uint WAIT_OBJECT_0 = 0;
    public const uint WM_QUIT = 0x12;

    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetDefaultDllDirectories(uint flags);
    [LibraryImport("kernel32", SetLastError = true)] public static partial IntPtr OpenProcess(uint access, int inherit, uint pid);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseHandle(IntPtr h);
    [LibraryImport("kernel32")] public static partial IntPtr GetCurrentProcess();
    [LibraryImport("kernel32")] public static partial uint GetCurrentProcessId();
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryFullProcessImageNameW(IntPtr h, uint flags, char* buf, ref uint size);
    [LibraryImport("kernel32", SetLastError = true)]
    public static partial IntPtr CreateNamedPipeW(char* name, uint openMode, uint pipeMode, uint maxInstances, uint outSize, uint inSize, uint timeout, SECURITY_ATTRIBUTES* sa);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);
    [LibraryImport("kernel32")] public static partial uint WaitForSingleObject(IntPtr h, uint ms);
    [LibraryImport("kernel32")] public static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ProcessIdToSessionId(uint pid, out uint session);
    [LibraryImport("kernel32")] public static partial IntPtr LocalFree(IntPtr p);
    [LibraryImport("ntdll")]
    public static partial int NtQueryInformationProcess(IntPtr h, int cls, PROCESS_BASIC_INFORMATION* info, int size, out int len);

    [LibraryImport("advapi32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [LibraryImport("advapi32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetTokenInformation(IntPtr token, int cls, byte* buf, int size, out int needed);
    [LibraryImport("advapi32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ConvertSidToStringSidW(IntPtr sid, out char* str);
    [LibraryImport("advapi32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(char* sddl, uint revision, out IntPtr sd, IntPtr size);
    [LibraryImport("advapi32")] public static partial byte* GetSidSubAuthorityCount(IntPtr sid);
    [LibraryImport("advapi32")] public static partial uint* GetSidSubAuthority(IntPtr sid, uint index);

    [LibraryImport("user32")] public static partial int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [LibraryImport("user32")] public static partial IntPtr DispatchMessageW(in MSG msg);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostThreadMessageW(uint tid, uint msg, IntPtr w, IntPtr l);

    /// Creation time (FILETIME) of a process, or 0 if it can't be opened.
    public static long StartTime(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if (h == IntPtr.Zero) return 0;
        try { return GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0; }
        finally { CloseHandle(h); }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    public const uint TH32CS_SNAPPROCESS = 0x2;
    [LibraryImport("kernel32", SetLastError = true)] public static partial IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool Process32FirstW(IntPtr snap, PROCESSENTRY32W* e);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool Process32NextW(IntPtr snap, PROCESSENTRY32W* e);

    /// The exe file name of a running process ("MapleStory.exe"), from a Toolhelp32 snapshot of the process list:
    /// no process is opened (the Hands off check, HandsOff). Null if it isn't in the list or no snapshot was taken.
    public static string? ExeName(uint pid)
    {
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return null;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };
            for (var ok = Process32FirstW(snap, &e); ok; ok = Process32NextW(snap, &e))
                if (e.th32ProcessID == pid) return new string(e.szExeFile);
            return null;
        }
        finally { CloseHandle(snap); }
    }

    public static string ImagePath(IntPtr process)
    {
        for (var cap = 512u; cap <= 32768; cap *= 4) // paths can be longer than MAX_PATH
        {
            var buf = new char[cap];
            var n = cap;
            fixed (char* b = buf)
                if (QueryFullProcessImageNameW(process, 0, b, ref n)) return new string(b, 0, (int)n);
        }
        return "";
    }

    /// The SID of this process's user, as a string ("S-1-5-21-...").
    public static string? UserSid() => UserSid(GetCurrentProcess());

    /// The SID of a process's user (its token's TokenUser), or null if its token can't be opened.
    public static string? UserSid(IntPtr process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out var t)) return null;
        try
        {
            var buf = stackalloc byte[256];
            if (!GetTokenInformation(t, TokenUser, buf, 256, out _)) return null;
            if (!ConvertSidToStringSidW(*(IntPtr*)buf, out var s)) return null; // TOKEN_USER.User.Sid
            try { return new string(s); } finally { LocalFree((IntPtr)s); }
        }
        finally { CloseHandle(t); }
    }
}
