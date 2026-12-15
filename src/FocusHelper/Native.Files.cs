using System;
using System.Runtime.InteropServices;

namespace FocusHelper;

/// The held record's folder and file (Records.cs).
static unsafe partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct BY_HANDLE_FILE_INFORMATION
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, READ_CONTROL = 0x20000, WRITE_DAC = 0x40000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    public const uint CREATE_NEW = 1, OPEN_EXISTING = 3, OPEN_ALWAYS = 4;
    public const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80, FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000, FILE_FLAG_WRITE_THROUGH = 0x80000000;
    public const uint MOVEFILE_REPLACE_EXISTING = 1, MOVEFILE_WRITE_THROUGH = 8;
    public const int ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3, ERROR_ALREADY_EXISTS = 183, SE_FILE_OBJECT = 1;
    public const uint OWNER_SECURITY_INFORMATION = 1, DACL_SECURITY_INFORMATION = 4, PROTECTED_DACL_SECURITY_INFORMATION = 0x80000000;
    public const int WinLocalSystemSid = 22, WinBuiltinAdministratorsSid = 26;

    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateDirectoryW(char* path, SECURITY_ATTRIBUTES* sa);
    [LibraryImport("kernel32", SetLastError = true)]
    public static partial IntPtr CreateFileW(char* name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandle(IntPtr h, BY_HANDLE_FILE_INFORMATION* info);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(IntPtr h, byte* buf, uint n, out uint read, IntPtr overlapped);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WriteFile(IntPtr h, byte* buf, uint n, out uint written, IntPtr overlapped);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteFileW(char* path);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MoveFileExW(char* from, char* to, uint flags);

    [LibraryImport("advapi32")]
    public static partial uint GetSecurityInfo(IntPtr h, int type, uint info, IntPtr* owner, IntPtr* group, IntPtr* dacl, IntPtr* sacl, IntPtr* sd);
    [LibraryImport("advapi32")]
    public static partial uint SetSecurityInfo(IntPtr h, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
    [LibraryImport("advapi32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSecurityDescriptorDacl(IntPtr sd, out int present, out IntPtr dacl, out int defaulted);
    [LibraryImport("advapi32")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWellKnownSid(IntPtr sid, int type);

    public static readonly IntPtr InvalidHandle = new(-1);

    public const int NotPlain = -2; // OpenPlain's error for a reparse point, or a file where a folder should be (or back)

    /// Opens path without following a reparse point; null if it can't, or if it is one.
    public static IntPtr OpenPlain(string path, uint access, uint share, bool directory, out BY_HANDLE_FILE_INFORMATION info) =>
        OpenPlain(path, access, share, directory, out info, out _);

    /// The same, with why not: the Win32 error, or NotPlain.
    public static IntPtr OpenPlain(string path, uint access, uint share, bool directory, out BY_HANDLE_FILE_INFORMATION info, out int error)
    {
        info = default;
        error = 0;
        IntPtr h;
        fixed (char* p = path)
            h = CreateFileW(p, access, share, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT | (directory ? FILE_FLAG_BACKUP_SEMANTICS : 0), IntPtr.Zero);
        if (h == InvalidHandle || h == IntPtr.Zero) { error = Marshal.GetLastPInvokeError(); if (error == 0) error = -1; return IntPtr.Zero; }
        BY_HANDLE_FILE_INFORMATION i;
        if (!GetFileInformationByHandle(h, &i)) { error = Marshal.GetLastPInvokeError(); if (error == 0) error = -1; CloseHandle(h); return IntPtr.Zero; }
        if ((i.Attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || ((i.Attributes & FILE_ATTRIBUTE_DIRECTORY) != 0) != directory)
        { error = NotPlain; CloseHandle(h); return IntPtr.Zero; }
        info = i;
        return h;
    }

    /// Is the object's owner Administrators or SYSTEM (so no Medium process made it)?
    public static bool OwnedByAdmins(IntPtr h)
    {
        IntPtr owner, sd;
        if (GetSecurityInfo(h, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION, &owner, null, null, null, &sd) != 0) return false;
        try { return IsWellKnownSid(owner, WinBuiltinAdministratorsSid) || IsWellKnownSid(owner, WinLocalSystemSid); }
        finally { LocalFree(sd); }
    }
}
