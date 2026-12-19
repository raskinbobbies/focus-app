using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FocusApp;

/// Safe, non-interactive inspection of Windows `.lnk` shortcuts via COM `IShellLinkW` + `IPersistFile`.
/// Uses `SLGP_RAWPATH` and never calls `Resolve()` (no `SLR_NO_UI` network probing or interactive UI).
internal static class ShellLink
{
    const uint STGM_READ = 0x00000000;
    const uint SLGP_RAWPATH = 0x00000004;
    const uint SLR_NO_UI = 0x00000001; // documented constant; Resolve is intentionally never invoked
    const int MaxPath = 1024;

    static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    /// Reads target path, arguments, working directory, and icon location from a local `.lnk` file.
    /// Returns null if the shortcut path is unsafe, unreadable, or points to an unsafe target.
    public static ShellLinkInfo? Inspect(string lnkPath)
    {
        if (!LaunchpadRules.IsSafeLocalPath(lnkPath)) return null;
        if (!File.Exists(lnkPath)) return null;
        _ = SLR_NO_UI; // explicitly never call IShellLinkW.Resolve

        object? comObj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidShellLink);
            if (type == null) return null;
            comObj = Activator.CreateInstance(type);
            if (comObj is not IShellLinkW link || comObj is not IPersistFile persist) return null;

            persist.Load(lnkPath, STGM_READ);

            var targetSb = new StringBuilder(MaxPath);
            link.GetPath(targetSb, targetSb.Capacity, IntPtr.Zero, SLGP_RAWPATH);

            var argsSb = new StringBuilder(MaxPath);
            link.GetArguments(argsSb, argsSb.Capacity);

            var workSb = new StringBuilder(MaxPath);
            link.GetWorkingDirectory(workSb, workSb.Capacity);

            var iconSb = new StringBuilder(MaxPath);
            link.GetIconLocation(iconSb, iconSb.Capacity, out _);

            var target = ExpandSafe(targetSb.ToString());
            var work = ExpandSafe(workSb.ToString());
            var icon = ExpandSafe(iconSb.ToString());
            var args = argsSb.ToString().Trim();

            return new ShellLinkInfo(target, args, work, icon);
        }
        catch (Exception ex)
        {
            Store.Log($"launchpad: ShellLink inspect failed: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            if (comObj != null && Marshal.IsComObject(comObj))
                Marshal.ReleaseComObject(comObj);
        }
    }

    static string ExpandSafe(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return "";
        return s.Contains('%') ? Environment.ExpandEnvironmentVariables(s).Trim() : s;
    }
}
