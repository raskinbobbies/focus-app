using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace FocusApp;

/// Decision 15: the system default browser, for "New web tab" in Default-browser mode. Only browsers
/// Focus knows how to ask for a new window (the Chromium family); anything else is null,
/// and New web tab stays a built-in tab.
public static class DefaultBrowser
{
    /// Exe: what to start. Name: shown in settings ("Brave Browser"). NewWindow: the flag that asks for a new
    /// window with a URL. Processes: the process names its windows belong to (Opera's launcher starts opera.exe).
    public sealed record Info(string Exe, string Name, string NewWindow, string[] Processes)
    {
        public bool Owns(string process) => Processes.Contains(process, StringComparer.OrdinalIgnoreCase);

        /// Asks the browser for a new window showing Focus's start page, whose title carries token
        /// invisibly (TitleMarker). A running Chromium hands it to its existing process and exits.
        public bool Launch(string token)
        {
            try
            {
                var page = WritePage(token);
                var psi = new ProcessStartInfo(Exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Exe) };
                psi.ArgumentList.Add(NewWindow);
                psi.ArgumentList.Add(new Uri(page).AbsoluteUri);
                using var p = Process.Start(psi);
                Store.Log($"asked {Path.GetFileName(Exe)} for a new window");
                return true;
            }
            catch (Exception ex) { Store.Log($"start {Exe}: {ex.GetType().Name}: {ex.Message}"); return false; }
        }
    }

    /// A page a browser can open from the command line: http(s), or a file when the default browser is
    /// one Focus starts itself (Find). Never a file for ShellExecute, which would run or open it with its
    /// own app (setup.exe, a .bat). Not a blank or internal page (about:, edge://, a WebView2 error page).
    public static bool CanOpen(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme is "http" or "https" || uri.IsFile && Find() != null);

    /// A web tab dragged out of Focus: its page in a new window of the default browser, or, if that
    /// can't be found or started, whatever the shell opens the link with. False when neither started
    /// (or the page isn't one CanOpen allows).
    public static bool Open(string url) => OpenCore(url, redactUrl: false);

    /// Opens an http(s) bookmark in the default browser without ever logging the URL or ex.Message.
    internal static bool OpenBookmark(string url) => SafeLinks.IsWebUrl(url) && OpenCore(url, redactUrl: true);

    static bool OpenCore(string url, bool redactUrl)
    {
        if (!CanOpen(url)) return false;
        var uri = new Uri(url);
        if (Find() is { } b)
        {
            try
            {
                var psi = new ProcessStartInfo(b.Exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(b.Exe) };
                psi.ArgumentList.Add(b.NewWindow);
                psi.ArgumentList.Add(uri.AbsoluteUri);
                using var p = Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                Store.Log(redactUrl
                    ? $"open bookmark in {Path.GetFileName(b.Exe)}: {FormatRedactedError(ex)}"
                    : $"open page in {b.Exe}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (uri.IsFile) return false; // only a browser opens a file as a page (CanOpen)
        // ShellExecute may hand the link to a running app and return no process: that's still opened.
        try { using var p = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); return true; }
        catch (Exception ex)
        {
            Store.Log(redactUrl
                ? $"open bookmark: {FormatRedactedError(ex)}"
                : $"open page: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    static string FormatRedactedError(Exception ex) =>
        ex is System.ComponentModel.Win32Exception w32
            ? $"{ex.GetType().Name} (0x{w32.NativeErrorCode:X})"
            : ex.GetType().Name;

    // Zero-width characters: the browser keeps them in the window title (checked with Chrome), and they
    // don't show. Each hex digit of the token is two of them.
    static readonly char[] Invisible = ['\u200B', '\u200C', '\u200D', '\u2060'];

    /// A fresh token for one launch: 8 hex digits.
    public static string NewToken() => Random.Shared.Next().ToString("x8");

    /// What the start page puts after "New tab" in its title for token.
    public static string TitleMarker(string token) =>
        string.Concat(token.Select(c => { var d = Convert.ToInt32(c.ToString(), 16); return $"{Invisible[d >> 2]}{Invisible[d & 3]}"; }));

    /// The page a new browser window opens on, one file per launch: titled "New tab" plus the launch's
    /// token, written straight into its title (no script needed). Pages older than a day are removed.
    static string WritePage(string token)
    {
        var dir = Path.Combine(Store.Dir, "newtab");
        Directory.CreateDirectory(dir);
        // Tidying never stops the launch: a page that can't be deleted (in use, read-only, no access) waits for next time.
        try
        {
            foreach (var old in Directory.GetFiles(dir, "*.html"))
                try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) File.Delete(old); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) { Store.Log($"newtab cleanup: {ex.GetType().Name}: {ex.Message}"); }
        var page = Path.Combine(dir, token + ".html");
        File.WriteAllText(page, $"""
            <!doctype html><meta charset="utf-8"><title>New tab{TitleMarker(token)}</title>
            <style>:root{"{"}color-scheme:light dark{"}"}body{"{"}font:15px "Segoe UI",sans-serif;display:grid;place-items:center;height:90vh;margin:0;color:GrayText{"}"}</style>
            <p>Type an address or a search in the bar above (Ctrl+L).</p>
            """);
        return page;
    }

    // Chromium only: their window titles keep the zero-width token (checked with Chrome). Firefox couldn't
    // be checked on this PC, so the Firefox family gets built-in tabs until it is.
    static readonly HashSet<string> Chromium = new(StringComparer.OrdinalIgnoreCase)
        { "brave", "chrome", "msedge", "vivaldi", "chromium", "opera", "launcher", "thorium", "browser" /* Yandex */ };

    /// The https handler the user picked, if Focus supports it. Read fresh each time (cheap): the user
    /// may change it while Focus runs.
    public static Info? Find()
    {
        try
        {
            if (ProgId() is not { } progId) return null;
            using var cmd = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            if (ExeOf(cmd?.GetValue(null) as string) is not { } exe || !File.Exists(exe)) return null;
            var key = Path.GetFileNameWithoutExtension(exe);
            // Opera's launcher.exe lives in an Opera folder; "browser.exe" is Yandex's. Other exes of those names aren't browsers.
            if (key.Equals("launcher", StringComparison.OrdinalIgnoreCase) && !exe.Contains("Opera", StringComparison.OrdinalIgnoreCase)) return null;
            if (key.Equals("browser", StringComparison.OrdinalIgnoreCase) && !exe.Contains("Yandex", StringComparison.OrdinalIgnoreCase)) return null;
            var flag = Chromium.Contains(key) ? "--new-window" : null;
            if (flag == null) return null; // Firefox, Internet Explorer, an unknown browser: built-in tabs
            string[] processes = key.Equals("launcher", StringComparison.OrdinalIgnoreCase) ? ["opera"] : [key];
            return new Info(exe, NameOf(exe, key), flag, processes);
        }
        catch (Exception ex) { Store.Log($"default browser not read: {ex.Message}"); return null; }
    }

    internal static string? ProgId()
    {
        // Newer Windows 11 builds keep the choice in UserChoiceLatest\ProgId (seen on this PC), or as a value
        // of UserChoiceLatest; older ones in UserChoice.
        foreach (var sub in new[] { @"UserChoiceLatest\ProgId", "UserChoiceLatest", "UserChoice" })
        {
            using var k = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\{sub}");
            if (k?.GetValue("ProgId") is string id && id.Length > 0) return id;
        }
        return null;
    }

    /// `"C:\...\brave.exe" --single-argument %1` → the exe path; unquoted paths end at ".exe".
    internal static string? ExeOf(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        line = Environment.ExpandEnvironmentVariables(line.Trim());
        if (line.StartsWith('"')) { var end = line.IndexOf('"', 1); return end > 1 ? line[1..end] : null; }
        var i = line.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? line[..(i + 4)] : null;
    }

    static string NameOf(string exe, string key)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            var name = !string.IsNullOrWhiteSpace(v.FileDescription) ? v.FileDescription : v.ProductName;
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        }
        catch { }
        return key;
    }
}
