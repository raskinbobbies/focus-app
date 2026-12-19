using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FocusApp;

/// Curated first-run app catalog, cached Start Menu scan for "+ Add → Pick installed app…",
/// and background Shell icon extraction (SHIL_EXTRALARGE 48x48 with SHGFI_LARGEICON fallback).
internal static class LaunchpadCatalog
{
    static readonly ConcurrentDictionary<string, ImageSource> IconCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly BlockingCollection<Action> ShellStaQueue = new();
    static readonly Thread ShellStaThread = StartShellStaThread();
    static readonly object StartMenuLock = new();
    static IReadOnlyList<LaunchpadApp>? _startMenuCache;

    static Thread StartShellStaThread()
    {
        var thread = new Thread(() =>
        {
            foreach (var work in ShellStaQueue.GetConsumingEnumerable())
            {
                try { work(); }
                catch { }
            }
        })
        {
            Name = "Focus.LaunchpadShellSta",
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    static Task<T> RunOnShellStaAsync<T>(Func<T> work)
    {
        _ = ShellStaThread;
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        ShellStaQueue.Add(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    /// Builds the curated first-run popular apps list, filtered to apps actually installed on this PC
    /// and never including Classic Outlook, HandsOffApps, or Settings.IsIgnored apps.
    public static List<LaunchpadApp> BuildDefaultApps()
    {
        var apps = new List<LaunchpadApp>();
        var handsOff = Settings.Current.HandsOffApps;
        bool Allowed(string proc) => !LaunchpadRules.IsExcludedTarget(proc, handsOff, Settings.Current.IsIgnored);

        void TryAddOffice(string id, string name, string exeName, string proc)
        {
            if (!Allowed(proc)) return;
            if (FindOfficeExe(exeName) is { } path && LaunchpadRules.IsSafeLocalPath(path))
                apps.Add(new LaunchpadApp(id, name, path, LaunchpadAppKind.Exe, [proc]));
        }

        TryAddOffice("excel", "Excel", "EXCEL.EXE", "EXCEL");
        TryAddOffice("word", "Word", "WINWORD.EXE", "WINWORD");
        TryAddOffice("powerpoint", "PowerPoint", "POWERPNT.EXE", "POWERPNT");
        TryAddOffice("onenote", "OneNote", "ONENOTE.EXE", "ONENOTE");

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var explorer = Path.Combine(winDir, "explorer.exe");
        if (Allowed("explorer") && File.Exists(explorer) && LaunchpadRules.IsSafeLocalPath(explorer))
            apps.Add(new LaunchpadApp("explorer", "File Explorer", explorer, LaunchpadAppKind.Exe, ["explorer"]));

        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
        if (Allowed("notepad") && File.Exists(notepad) && LaunchpadRules.IsSafeLocalPath(notepad))
            apps.Add(new LaunchpadApp("notepad", "Notepad", notepad, LaunchpadAppKind.Exe, ["notepad"]));

        if (Allowed("Code") && FindVsCodeExe() is { } code && LaunchpadRules.IsSafeLocalPath(code))
            apps.Add(new LaunchpadApp("vscode", "VS Code", code, LaunchpadAppKind.Exe, ["Code"]));

        if (Allowed("WindowsTerminal") && FindWindowsTerminalExe() is { } wt && LaunchpadRules.IsSafeLocalPath(wt))
            apps.Add(new LaunchpadApp("terminal", "Terminal", wt, LaunchpadAppKind.Exe, ["WindowsTerminal"]));

        if (DefaultBrowser.Find() is { } browser)
        {
            var browserProc = browser.Processes.FirstOrDefault();
            if (browserProc == null || Allowed(browserProc))
                apps.Add(new LaunchpadApp("default-browser", browser.Name, browser.Exe, LaunchpadAppKind.DefaultBrowser, browser.Processes));
        }

        return apps;
    }

    /// Scans user and common Start Menu Programs folders for installed desktop apps (`.lnk` pointing to local `.exe`).
    /// Cached in memory after first scan; excludes Classic Outlook, uninstallers, HandsOffApps, and ignored apps.
    public static Task<IReadOnlyList<LaunchpadApp>> GetInstalledStartMenuAppsAsync(bool forceRefresh = false) =>
        RunOnShellStaAsync<IReadOnlyList<LaunchpadApp>>(() =>
        {
            lock (StartMenuLock)
            {
                if (!forceRefresh && _startMenuCache != null) return _startMenuCache;
            }

            var results = new List<LaunchpadApp>();
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var handsOff = Settings.Current.HandsOffApps;

            string[] roots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
            ];

            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var programs = Path.Combine(root, "Programs");
                if (!Directory.Exists(programs)) continue;
                try
                {
                    foreach (var lnk in Directory.EnumerateFiles(programs, "*.lnk", SearchOption.AllDirectories))
                    {
                        var title = Path.GetFileNameWithoutExtension(lnk).Trim();
                        if (title.Length == 0
                            || title.Contains("uninstall", StringComparison.OrdinalIgnoreCase)
                            || title.Contains("readme", StringComparison.OrdinalIgnoreCase)
                            || title.Contains("help", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var info = ShellLink.Inspect(lnk);
                        if (!LaunchpadRules.ValidateShellLink(info, rejectArguments: true)) continue;
                        var target = info!.TargetPath;
                        if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(target)) continue;

                        var proc = LaunchpadRules.NormalizeProcessName(target);
                        if (proc == null || LaunchpadRules.IsExcludedTarget(proc, handsOff, Settings.Current.IsIgnored)) continue;

                        var norm = LaunchpadRules.NormalizeTargetKey(target);
                        if (!seenTargets.Add(norm)) continue;

                        var id = "app-" + Guid.NewGuid().ToString("N")[..10];
                        results.Add(new LaunchpadApp(id, title, target, LaunchpadAppKind.Exe, [proc]));
                    }
                }
                catch { }
            }

            results.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
            lock (StartMenuLock) { _startMenuCache = results; }
            return results;
        });

    /// Creates a validated LaunchpadApp from a user-dropped or browsed `.exe`, folder, or `.lnk` file path.
    /// Returns null with a human-readable error message if rejected.
    public static (LaunchpadApp? App, string? Error) CreateFromUserFile(string path)
    {
        if (!LaunchpadRules.IsSafeLocalPath(path))
            return (null, "Only local apps, folders, and shortcuts can be added to the launchpad.");

        if (Directory.Exists(path))
        {
            var fullPath = LaunchpadRules.NormalizeTargetKey(path);
            var folderName = new DirectoryInfo(fullPath).Name.TrimEnd('\\', '/');
            if (folderName.Length == 0) folderName = fullPath;
            return (new LaunchpadApp(Guid.NewGuid().ToString("N")[..12], folderName, fullPath, LaunchpadAppKind.Folder, ["explorer"]), null);
        }

        if (!File.Exists(path))
            return (null, "That file or folder doesn't exist.");

        var ext = Path.GetExtension(path);
        if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var info = ShellLink.Inspect(path);
            if (!LaunchpadRules.ValidateShellLink(info, rejectArguments: true))
                return (null, "That shortcut isn't supported (shortcuts with remote targets or custom arguments are blocked).");
            var isDir = Directory.Exists(info!.TargetPath);
            var isFile = !isDir && File.Exists(info.TargetPath);
            if (!isDir && !isFile)
                return (null, "That shortcut's target doesn't exist.");
            if (!LaunchpadRules.IsSupportedShellLinkTarget(info.TargetPath, isDir))
                return (null, "Only shortcuts to local .exe apps or folders can be added to the launchpad.");

            var name = Path.GetFileNameWithoutExtension(path).Trim();
            if (isDir)
            {
                var resolvedDir = LaunchpadRules.NormalizeTargetKey(info.TargetPath);
                if (name.Length == 0) name = new DirectoryInfo(resolvedDir).Name.TrimEnd('\\', '/');
                if (name.Length == 0) name = resolvedDir;
                return (new LaunchpadApp(Guid.NewGuid().ToString("N")[..12], name, resolvedDir, LaunchpadAppKind.Folder, ["explorer"]), null);
            }

            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(info.TargetPath);
            var expected = LaunchpadRules.ExpectedProcessesForResolvedTarget(info.TargetPath, isFolder: false).ToArray();
            return (new LaunchpadApp(Guid.NewGuid().ToString("N")[..12], name, path, LaunchpadAppKind.Lnk, expected.Length > 0 ? expected : null), null);
        }

        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var name = FriendlyNameForExe(path);
            var expected = LaunchpadRules.ExpectedProcessesForResolvedTarget(path, isFolder: false).ToArray();
            return (new LaunchpadApp(Guid.NewGuid().ToString("N")[..12], name, path, LaunchpadAppKind.Exe, expected.Length > 0 ? expected : null), null);
        }

        return (null, "Drop a local .exe, folder, or .lnk shortcut to add it to the launchpad.");
    }

    /// Resolves the actual icon path for a LaunchpadApp (resolves `.lnk` target safely or DefaultBrowser.Find()).
    /// Always called on the dedicated STA Shell worker thread (never on the UI thread).
    public static string? ResolveIconPath(LaunchpadApp app)
    {
        if (app.Kind == LaunchpadAppKind.DefaultBrowser)
        {
            var b = DefaultBrowser.Find();
            return b != null && LaunchpadRules.IsSafeLocalPath(b.Exe) ? b.Exe : (LaunchpadRules.IsSafeLocalPath(app.Target) ? app.Target : null);
        }
        if (!LaunchpadRules.IsSafeLocalPath(app.Target)) return null;
        if (app.Kind == LaunchpadAppKind.Lnk || app.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var info = ShellLink.Inspect(app.Target);
            if (!LaunchpadRules.ValidateShellLink(info, rejectArguments: false)) return null;
            if (!string.IsNullOrWhiteSpace(info!.IconLocation) && File.Exists(info.IconLocation))
                return info.IconLocation;
            return info.TargetPath;
        }
        return app.Target;
    }

    /// Extracts and caches a crisp Frozen 48x48 (SHIL_EXTRALARGE) icon on the dedicated STA Shell worker thread,
    /// falling back to SHGFI_LARGEICON. Always frees HICON via DestroyIcon in finally and never caches null.
    public static Task<ImageSource?> GetIconAsync(LaunchpadApp app)
    {
        // Pure-string fast path for direct Exe/Folder hits already in cache (no COM/registry/disk on UI thread).
        if (app.Kind is LaunchpadAppKind.Exe or LaunchpadAppKind.Folder
            && LaunchpadRules.IsSafeLocalPath(app.Target)
            && !app.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            && IconCache.TryGetValue(LaunchpadRules.NormalizeTargetKey(app.Target), out var fastCached))
        {
            return Task.FromResult<ImageSource?>(fastCached);
        }

        return RunOnShellStaAsync(() =>
        {
            var rawPath = ResolveIconPath(app);
            if (rawPath == null || !LaunchpadRules.IsSafeLocalPath(rawPath))
                return null;

            var key = LaunchpadRules.NormalizeTargetKey(rawPath);
            if (IconCache.TryGetValue(key, out var cached))
                return cached;

            var img = ExtractShellIcon(rawPath);
            if (img != null)
                IconCache[key] = img;
            return img;
        });
    }

    static ImageSource? ExtractShellIcon(string path)
    {
        if (!LaunchpadRules.IsSafeLocalPath(path)) return null;
        if (!File.Exists(path) && !Directory.Exists(path)) return null;

        IntPtr hicon = IntPtr.Zero;
        try
        {
            // Try SHIL_EXTRALARGE (48x48) first for crisp high-DPI 32x32 rendering.
            hicon = TryGetExtraLargeIcon(path);
            if (hicon == IntPtr.Zero)
                hicon = TryGetLargeIcon(path);
            if (hicon == IntPtr.Zero) return null;

            var bmp = Imaging.CreateBitmapSourceFromHIcon(hicon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hicon != IntPtr.Zero) DestroyIcon(hicon);
        }
    }

    static IntPtr TryGetExtraLargeIcon(string path)
    {
        var shfi = new SHFILEINFO();
        var res = SHGetFileInfo(path, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_SYSICONINDEX);
        if (res == IntPtr.Zero) return IntPtr.Zero;

        var iid = IID_IImageList;
        if (SHGetImageList(SHIL_EXTRALARGE, ref iid, out var imageList) != 0 || imageList == null)
            return IntPtr.Zero;
        try
        {
            return imageList.GetIcon(shfi.iIcon, ILD_TRANSPARENT, out var hicon) == 0 ? hicon : IntPtr.Zero;
        }
        finally
        {
            if (Marshal.IsComObject(imageList)) Marshal.ReleaseComObject(imageList);
        }
    }

    static IntPtr TryGetLargeIcon(string path)
    {
        var shfi = new SHFILEINFO();
        var res = SHGetFileInfo(path, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);
        return res != IntPtr.Zero ? shfi.hIcon : IntPtr.Zero;
    }

    static string FriendlyNameForExe(string path)
    {
        try
        {
            var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            var desc = !string.IsNullOrWhiteSpace(v.FileDescription) ? v.FileDescription : v.ProductName;
            if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
        }
        catch { }
        return Path.GetFileNameWithoutExtension(path);
    }

    static string? FindOfficeExe(string exeName)
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];
        string[] subdirs =
        [
            @"Microsoft Office\root\Office16",
            @"Microsoft Office\Office16",
            @"Microsoft Office\Office15"
        ];
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            foreach (var sub in subdirs)
            {
                var candidate = Path.Combine(root, sub, exeName);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    static string? FindVsCodeExe()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Microsoft VS Code\Code.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft VS Code\Code.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    static string? FindWindowsTerminalExe()
    {
        var candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\wt.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    // ───────────── Shell icon P/Invokes ─────────────

    const uint SHGFI_ICON = 0x000000100;
    const uint SHGFI_LARGEICON = 0x000000000;
    const uint SHGFI_SYSICONINDEX = 0x000004000;
    const int SHIL_EXTRALARGE = 0x2;
    const int ILD_TRANSPARENT = 0x00000001;
    static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageList
    {
        [PreserveSig] int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
        [PreserveSig] int ReplaceIcon(int i, IntPtr hicon, ref int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        [PreserveSig] int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
        [PreserveSig] int Draw(IntPtr pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, out IntPtr picon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll")]
    static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);
}
