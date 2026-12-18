using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FocusApp;

/// Where a tab sits in the vertical sidebar. The order here is the order of the groups.
public enum TabGroup { Files, Web, Apps }

/// Win32 helpers for tabs: window icons, and sorting windows into groups.
public static class TabNative
{
    const uint WM_GETICON = 0x007F, SMTO_ABORTIFHUNG = 0x2;
    const int ICON_SMALL = 0, ICON_BIG = 1, ICON_SMALL2 = 2, GCLP_HICON = -14, GCLP_HICONSM = -34;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint EVENT_OBJECT_SHOW = 0x8002, EVENT_OBJECT_HIDE = 0x8003, EVENT_OBJECT_NAMECHANGE = 0x800C;

    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] static extern IntPtr GetClassLongPtr(IntPtr h, int index);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr p, int flags, StringBuilder sb, ref int size);

    /// The window's own icon (WM_GETICON, then the class icon), else the icon of its exe.
    public static ImageSource? WindowIcon(IntPtr hwnd)
    {
        // Runs on the UI thread: at most ~50 ms in total for a slow app, and none at all for a
        // hung one (SMTO_ABORTIFHUNG). If a call times out, skip straight to the class icon.
        if (HandsOff.Window(hwnd)) return null; // not asked anything (Decision 18)
        var budget = System.Diagnostics.Stopwatch.StartNew();
        foreach (var kind in new[] { ICON_BIG, ICON_SMALL2, ICON_SMALL })
        {
            var left = 50 - (int)budget.ElapsedMilliseconds;
            if (left <= 0 || SendMessageTimeout(hwnd, WM_GETICON, kind, IntPtr.Zero, SMTO_ABORTIFHUNG, (uint)left, out var h) == IntPtr.Zero)
                break;
            if (h != IntPtr.Zero && ToImage(h, owned: false) is { } img) return img;
        }
        foreach (var index in new[] { GCLP_HICON, GCLP_HICONSM })
            if (GetClassLongPtr(hwnd, index) is var h && h != IntPtr.Zero && ToImage(h, owned: false) is { } img) return img;
        return ExePath(hwnd) is { } exe ? ExeIcon(exe) : null;
    }

    /// The first icon in an exe (a closed app tab's, from its saved path).
    public static ImageSource? ExeIcon(string exe)
    {
        var large = new IntPtr[1];
        if (ExtractIconEx(exe, 0, large, null, 1) == 0 || large[0] == IntPtr.Zero) return null;
        return ToImage(large[0], owned: true);
    }

    static ImageSource? ToImage(IntPtr hicon, bool owned)
    {
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(hicon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally { if (owned) DestroyIcon(hicon); }
    }

    /// The window's process's full exe path, or null if the process can't be opened.
    public static string? ExePath(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (HandsOff.Pid(pid)) return null; // never opened (Decision 18)
        var p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (p == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return QueryFullProcessImageName(p, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(p); }
    }

    /// Set a web tab's icon to the page's favicon (null shows a globe). Favicon changes can
    /// overlap; a fetch that finishes after a newer change is dropped.
    public static async Task UpdateFavicon(Microsoft.Web.WebView2.Core.CoreWebView2 core, TabBase tab)
    {
        try
        {
            var uri = core.FaviconUri;
            var icon = await Favicon(core);
            if (core.FaviconUri == uri) tab.Icon = icon;
        }
        catch { /* the tab was closed and its WebView2 disposed */ }
    }

    static async Task<ImageSource?> Favicon(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        try
        {
            using var s = await core.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png);
            if (s == null) return null;
            var mem = new MemoryStream();
            await s.CopyToAsync(mem);
            if (mem.Length == 0) return null;
            mem.Position = 0;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = mem;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    static readonly HashSet<string> FileApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "EXCEL", "WINWORD", "POWERPNT", "ONENOTE", "VISIO", "MSACCESS", "MSPUB",
        "Acrobat", "AcroRd32", "FoxitPDFReader", "FoxitPDFEditor", "FoxitReader", "SumatraPDF", "PDFXEdit",
    };

    /// Files = Office or document apps; everything else is Apps.
    public static TabGroup GroupFor(string process) => FileApps.Contains(process) ? TabGroup.Files : TabGroup.Apps;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

    /// An Outlook item window (email, reply, meeting). Item windows and the main window share the
    /// class rctrl_renwnd32, which rules out dialogs (Reminders, Address Book); the main window's
    /// title ends with "Outlook" ("Inbox - me@x.com - Outlook"). An empty title is never an email.
    /// New Outlook (olk.exe) stays a normal app tab for now. PR 4 (Outlook COM) can replace this
    /// with Inspectors.
    public static bool IsOutlookEmail(IntPtr hwnd, string process, string title)
    {
        if (!process.Equals("OUTLOOK", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(title)) return false;
        var cls = new StringBuilder(64);
        GetClassName(hwnd, cls, cls.Capacity);
        return cls.ToString() == "rctrl_renwnd32"
            && !title.TrimEnd().EndsWith("Outlook", StringComparison.OrdinalIgnoreCase);
    }

    /// Outlook's main window: the one explorer (rctrl_renwnd32, not an email) that stays on the desktop
    /// (build plan 2i). Other explorers (Calendar, People, a folder opened in a new window) can join views;
    /// OutlookMainWindow has the rule. An untitled rctrl_renwnd32 window is refused, as before.
    public static bool IsOutlookMain(IntPtr hwnd, string process, string title)
    {
        if (!process.Equals("OUTLOOK", StringComparison.OrdinalIgnoreCase) || Native.GetClass(hwnd) != OutlookMainWindow.ExplorerClass
            || IsOutlookEmail(hwnd, process, title)) return false;
        return string.IsNullOrWhiteSpace(title) || OutlookMainWindow.IsMain(hwnd, Native.GetPid(hwnd));
    }

    /// A classic-Outlook explorer other than the main window: an ordinary app window.
    public static bool IsOutlookOtherExplorer(IntPtr hwnd, string process, string title) =>
        process.Equals("OUTLOOK", StringComparison.OrdinalIgnoreCase) && Native.GetClass(hwnd) == OutlookMainWindow.ExplorerClass
        && OutlookMainWindow.IsExplorerTitle(title) && !IsOutlookMain(hwnd, process, title);
}
