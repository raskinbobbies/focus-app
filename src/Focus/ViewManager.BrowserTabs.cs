using System.Diagnostics;

namespace FocusApp;

/// Decision 15: in Default-browser mode, New web tab asks the default browser for a new window and puts
/// that window in the view as an app tab (saved, restored and given back like any app window). Chromium
/// browsers hand the request to their running process, so the window's pid says nothing. The window is
/// tied to the launch instead: it opens Focus's start page, whose title carries a one-off token in
/// zero-width characters. Only the window with that token is taken; anything else the browser opens
/// meanwhile (a popup, a restored session, a window you open yourself) is left alone.
public sealed partial class ViewManager
{
    const int BrowserWaitMs = 8_000, BrowserColdWaitMs = 20_000, BrowserPollMs = 250;
    // A launch waiting for its window. One at a time; Decision 7 leaves this browser's new windows alone
    // meanwhile (NoteCreated), so the window can't join another view first.
    DefaultBrowser.Info? _pendingBrowser;

    /// Opens a default-browser window in ws. builtIn: makes a built-in web tab instead, if the browser can't start.
    internal async void OpenBrowserTab(Workspace ws, DefaultBrowser.Info browser, Action builtIn)
    {
        if (_pendingBrowser is { } pending) { HostWindowOf(ws)?.ShowToast($"Still opening {pending.Name}…"); return; }
        if (_launchpad.Pending is { } lp && lp.ExpectedProcesses.Any(p => browser.Owns(p) || HiddenBrowserRule.IsBrowserProcess(p)))
        {
            HostWindowOf(ws)?.ShowToast($"Still opening {lp.Label}…");
            return;
        }
        if (_tabMoves.Watching) { HostWindowOf(ws)?.ShowToast(MoveRunning); return; }
        var token = DefaultBrowser.NewToken();
        var marker = "New tab" + DefaultBrowser.TitleMarker(token);
        // Not running yet: a cold start (profile load, extensions) can take a while.
        var wait = BrowserRunning(browser) ? BrowserWaitMs : BrowserColdWaitMs;
        if (!browser.Launch(token))
        {
            builtIn();
            HostWindowOf(ws)?.ShowToast($"Couldn't start {browser.Name}. Opened a built-in web tab instead.");
            return;
        }
        _pendingBrowser = browser;
        try
        {
            var since = Environment.TickCount64;
            var refused = false; // its window came but CanJoin turned it down (so far)
            while (Environment.TickCount64 - since < wait && !Quitting && Views.Contains(ws))
            {
                await Task.Delay(BrowserPollMs); // resumes on the UI thread (called from a click)
                if (MarkedWindow(browser, marker) is not { } hwnd) continue;
                if (FindWindowTab(hwnd) is { } found)
                {
                    if (found.Ws != ws) AddWindow(hwnd, ws, quiet: !IsShowing(ws), cause: "new web tab"); // joined another view somehow: the asking view wins
                    return;
                }
                var pid = Native.GetPid(hwnd);
                if (Native.OutranksFocus(pid) == true)
                {
                    HostWindowOf(ws)?.ShowToast($"{browser.Name} is running as administrator; Focus can't add its windows yet.");
                    return;
                }
                if (Settings.Current.IsIgnored(Native.GetProcessName(hwnd)))
                {
                    HostWindowOf(ws)?.ShowToast($"{browser.Name} is on the Don't add automatically list, so its window stays on the desktop.");
                    return;
                }
                if (refused = !CanJoin(hwnd, pid)) continue; // maybe still opening (tiny): look again
                Store.Log($"browser window joins \"{ws.Name}\": [{Native.GetProcessName(hwnd)}]");
                AddWindow(hwnd, ws, quiet: !IsShowing(ws), cause: "new web tab"); // you moved on (or parked it) meanwhile: no pulling back
                return;
            }
            // The window may still come: never a built-in tab on top of it.
            if (!Quitting && Views.Contains(ws))
            {
                Store.Log($"no {browser.Name} window within {wait} ms");
                HostWindowOf(ws)?.ShowToast(refused
                    ? $"{browser.Name} opened its window, but Focus can't add it (minimized, too small or always on top). Drag it onto the view to try."
                    : $"{browser.Name} didn't open its window in time. If it opens, drag it onto the view to add it.");
            }
        }
        catch (Exception ex) { Store.Log($"browser tab failed: {ex}"); }
        finally { _pendingBrowser = null; }
    }

    /// Whether Decision 7 should leave a new window of this process alone (a browser launch is waiting for it).
    bool BrowserLaunchPending(IntPtr hwnd) =>
        _pendingBrowser is { } b && b.Owns(Native.GetProcessName(hwnd));

    /// Asked once per launch (not per poll): is the browser running at all?
    static bool BrowserRunning(DefaultBrowser.Info browser)
    {
        var any = false;
        foreach (var name in browser.Processes)
            foreach (var p in Process.GetProcessesByName(name))
                using (p) any = true;
        return any;
    }

    /// The browser's visible top-level window whose title carries this launch's token. Visible windows
    /// only, and the process name before the title. Not kept per pid across calls (a pid reused since
    /// would read the old name and miss the browser): GetProcessName reads HandsOff's process snapshot,
    /// which is at most a second old and is taken again for a pid it doesn't have.
    IntPtr? MarkedWindow(DefaultBrowser.Info browser, string marker)
    {
        IntPtr? hit = null;
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h)) return true;
            var name = Native.GetProcessName(h);
            if (browser.Owns(name) && Native.GetTitle(h).Contains(marker, StringComparison.Ordinal)) { hit = h; return false; }
            return true;
        }, IntPtr.Zero);
        return hit;
    }
}
