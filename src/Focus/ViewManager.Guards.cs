using System.Windows;
using System.Windows.Threading;

namespace FocusApp;

/// Build plan 2i: windows Focus won't take. Outlook's main window stays on the desktop (emails go to
/// the email panel; other explorers such as a Calendar window can join, OutlookMainWindow), and an
/// admin window can't be owned or hidden by a non-admin Focus (UIPI blocks every write; docs/ELEVATED_APPS.md). The strip shows why instead of offering its targets, the
/// window picker lists them disabled, new-windows-join skips them (CanJoin; an admin app held through the
/// helper gets a toast for its new window instead, OfferAdminJoin), and AddWindow refuses them, so none is ever
/// half-attached.
public sealed partial class ViewManager
{
    /// Why Focus won't take a window. Toast: also tell the user when it's dropped (the strip's
    /// line is gone by then); Outlook's line is enough on its own. Admin: the window runs as administrator
    /// (the admin helper, docs/ELEVATED_APPS.md, can offer to hold it).
    public sealed record Refusal(string Why, bool Toast, bool Admin = false);

    /// process: the window's process name, if the caller has it (finding it walks the process list).
    public static Refusal? RefusalFor(IntPtr hwnd, string? process = null)
    {
        // First, and from the process list only: a hands-off app's process is never asked anything (Decision 18).
        if (HandsOff.Window(hwnd)) return new($"{HandsOff.AppName(hwnd)} is on the Hands off list", Toast: true);
        process ??= Native.GetProcessName(hwnd);
        // Toasts only on an explicit add: the strip never shows for an ignored app (IgnoredDrag), new-window
        // join skips it (CanJoin), and the window picker lists it disabled, so none of those reach Refuse.
        if (IsIgnored(hwnd, process))
            return new($"{process} is on the Don't add automatically list in Focus settings.", Toast: true);
        if (TabNative.IsOutlookMain(hwnd, process, Native.GetTitle(hwnd)))
            return new("Outlook's main window stays outside; drag an email, or a folder opened in a new window.", Toast: false);
        // A level that can't be read (another user's process, an anti-cheat game) isn't refused: the attach
        // tries, and Attach catches an owner change that doesn't take.
        var pid = Native.GetPid(hwnd);
        if (Native.OutranksFocus(pid) == true)
            return Native.IsElevated(pid) ? new(AdminHelper.Client != null
                    ? $"{process} runs as administrator: drag it by its title bar onto the strip to add it."
                    : $"{process} runs as administrator, so Focus can't hold it yet.", Toast: true, Admin: true)
                : new($"{process} runs with higher rights than Focus, so Focus can't hold it.", Toast: true);
        return null;
    }

    /// What the strip says while hwnd is dragged, or null to offer its targets. A window that is already
    /// a tab can always move to another view.
    string? StripRefusal(IntPtr hwnd) => IsLiveTab(hwnd) ? null : RefusalFor(hwnd)?.Why;

    /// An ignored app's window (settings page, 6a) starts a drag: no strip, not even a refusing one. A window
    /// already in a view still gets one, so it can move to another view or snap back.
    bool IgnoredDrag(IntPtr hwnd)
    {
        if (Settings.Current.IgnoredApps.Count == 0 || IsLiveTab(hwnd)) return false;
        var process = Native.GetProcessName(hwnd);
        if (!IsIgnored(hwnd, process)) return false;
        Store.Log($"drag of ignored app [{process}]: no strip");
        return true;
    }

    /// On the settings page's ignored list (6a). The list is for windows Focus picks up on its own, so an
    /// Outlook email window never counts: emails still open from the panel, drop on the strip and follow
    /// Decision 4 with OUTLOOK.EXE ignored.
    static bool IsIgnored(IntPtr hwnd, string process) =>
        Settings.Current.IsIgnored(process) && !TabNative.IsOutlookEmail(hwnd, process, Native.GetTitle(hwnd));

    DispatcherTimer? _outlookCheck, _outlookPoll;

    /// Any window was destroyed. If a view holds an Outlook explorer (not an email), look again shortly
    /// (Outlook's COM answer follows the explorer's Close) whether one became the main window. A check
    /// already waiting isn't put off: a busy desktop destroys windows all the time.
    /// Runs on every destroy system-wide, so it doesn't scan the tabs: the 3 s watch runs exactly while
    /// some view may hold an explorer tab (every attach of one starts it; it stops itself once there are
    /// none), so it stands for HasOutlookExplorerTab. The destroy that matters is usually of a window
    /// Focus doesn't hold (Outlook's main window on the desktop), so every destroy counts.
    void CheckOutlookTabsSoon()
    {
        if (_outlookPoll is not { IsEnabled: true } || _attached.Count == 0) return;
        _outlookCheck ??= new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background,
            (_, _) => { _outlookCheck!.Stop(); CheckOutlookTabs(); }, Application.Current.Dispatcher);
        if (!_outlookCheck.IsEnabled) _outlookCheck.Start();
    }

    /// While a view holds an Outlook explorer tab, check every 3 s too: covers COM catching up late and
    /// destroy events Focus didn't see. Stops itself once there are none.
    void WatchOutlookTabs()
    {
        _outlookPoll ??= new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) =>
        {
            if (Quitting || !HasOutlookExplorerTab()) { _outlookPoll!.Stop(); return; }
            CheckOutlookTabs();
        }, Application.Current.Dispatcher);
        if (!_outlookPoll.IsEnabled) _outlookPoll.Start();
    }

    bool HasOutlookExplorerTab() => Views.Any(v => v.Tabs.Any(IsOutlookExplorerTab));

    static bool IsOutlookExplorerTab(TabBase t) =>
        t is WindowTab { Released: false, IsEmail: false } w && w.Process.Equals("OUTLOOK", StringComparison.OrdinalIgnoreCase);

    /// An app was put on the Hands off list (Decision 18): each window of it Focus holds goes back to the desktop,
    /// as its grey ✕ would give it back, and Focus leaves it alone from then on. heldOnly: not the dimmed tabs a
    /// restarted helper couldn't take back (TakeBackAdminWindows), which can't be given back yet either.
    void GiveBackHandsOff(bool heldOnly = false)
    {
        if (Quitting) return;
        foreach (var ws in Views.ToList())
            foreach (var t in ws.Tabs.OfType<WindowTab>().Where(t => !t.Released && !(heldOnly && t.HelperStopped) && HandsOff.Pid(t.Saved.Pid)).ToList())
            {
                Store.Log($"given back 0x{t.Hwnd.ToInt64():X} [{t.Process}]: put on the Hands off list");
                if (HostWindowOf(ws) is { } host) host.GiveBack(ws, t);
                else if (Release(t)) { ws.Tabs.Remove(t); Save(); } // not given back (admin, no helper): the tab stays
            }
    }

    /// The main window was closed and an Outlook explorer tab is now Outlook's main window (2i, changed
    /// 2026-11-26): give it back to the desktop. Outlook must never sit hidden inside Focus as its only
    /// explorer. At most one is the main window.
    void CheckOutlookTabs()
    {
        if (Quitting) return;
        foreach (var ws in Views.ToList())
            foreach (var t in ws.Tabs.Where(IsOutlookExplorerTab).Cast<WindowTab>().ToList())
            {
                if (!StillThere(t.Hwnd) || !OutlookMainWindow.SurelyMain(t.Hwnd, t.Saved.Pid)) continue;
                Store.Log($"Outlook tab became the main window, given back: \"{Native.GetTitle(t.Hwnd)}\"");
                if (HostWindowOf(ws) is { } host) host.GiveBack(ws, t);
                else if (Release(t)) { ws.Tabs.Remove(t); Save(); } // an emptied view stays: no auto-close and Undo
                Tell("Outlook's main window went back to the desktop.");
                return;
            }
    }

    bool IsLiveTab(IntPtr hwnd) => FindWindowTab(hwnd) is { Tab.Released: false };

    /// The view window on screen that was used last, else any on screen; null with every view window hidden.
    public ViewWindow? FrontWindow => _recent.Select(HostWindowOf).FirstOrDefault(v => v is { IsVisible: true })
        ?? AllWindows.FirstOrDefault(v => v.IsVisible);

    /// hwnd was dropped or picked but Focus won't take it: log it and, for an admin window, say why.
    /// The window is left as it is: no guard record, no owner change, no hide.
    /// process: the window's process name, if the caller has it.
    bool Refuse(IntPtr hwnd, string via, string? process = null)
    {
        if (IsLiveTab(hwnd)) return false;
        process ??= Native.GetProcessName(hwnd);
        if (RefusalFor(hwnd, process) is not { } r) return false;
        Store.Log($"refused ({via}) [{process}] \"{Native.GetTitle(hwnd)}\": {r.Why}");
        // An admin window dropped on the strip: the helper's install offer, or its start (step 2).
        if (r.Admin && via == "strip" && AdminHelper.OnAdminDrop(process, (FrontWindow as IViewHost)?.Handle ?? IntPtr.Zero, TellOffer)) return true;
        // Running, but its own strip didn't show for this drag (so it won't adopt it): debug.log says why.
        if (r.Admin && via == "strip" && AdminHelper.Client != null) { Tell($"The admin helper didn't take {process}. See debug.log."); return true; }
        if (r.Toast) Tell(r.Why);
        return true;
    }

    /// A toast on a view window on screen (the most recently used), else a tray balloon.
    void Tell(string text)
    {
        if (FrontWindow is { } host) host.ShowToast(text);
        else _tray?.Hint(text);
    }

    void TellWith(string text, string? action, Action? onAction)
    {
        if (FrontWindow is { } host) host.ShowToast(text, action, onAction, action != null ? TimeSpan.FromSeconds(20) : null);
        else _tray?.Hint(text);
    }

    int _offerSeq;
    long _offerTrayClickAt = long.MinValue / 2;
    const int OfferSeconds = 20;
    const long OfferFollowUpMs = 120_000;

    /// The admin helper's offers for a drop (Install, Start, Remove): the toast on the view window in front
    /// and, for Install and Start, a tray balloon too, since the admin window just dropped (or an app in front
    /// of Focus) can hide the toast. Remove stays a toast (and Settings): never a balloon, whose click Windows
    /// can't tie to it (Tray.Notify). Each offer is logged, with whether it was clicked (toast or balloon) or not
    /// within its 20 s. One click runs it once. What follows a balloon's click (its result) is a balloon as
    /// well, if no other balloon's click is pending.
    void TellOffer(string text, string? action, Action? onAction)
    {
        if (action == null || onAction == null)
        {
            var front = FrontWindow;
            front?.ShowToast(text);
            if (front == null) _tray?.Hint(text);
            else if (Environment.TickCount64 - _offerTrayClickAt < OfferFollowUpMs) _tray?.HintIfFree(text);
            return;
        }
        var n = ++_offerSeq;
        var done = false;
        var host = FrontWindow;
        Action? onToast = null;
        void Run(string via)
        {
            if (done) return;
            done = true;
            Store.Log($"admin offer {n} ({action}) clicked in the {via}");
            if (via == "tray balloon")
            {
                _offerTrayClickAt = Environment.TickCount64;
                foreach (var w in AllWindows) w.HideToast(onToast!); // its button would do nothing now
            }
            onAction();
        }
        onToast = () => Run("toast");
        var within = TimeSpan.FromSeconds(OfferSeconds);
        host?.ShowToast(text, action, onToast, within);
        // With no view window on screen, a balloon that can't have its click (Remove, or another balloon's click
        // pending) says where else to do it: Settings.
        var cut = text.IndexOf(". ", StringComparison.Ordinal);
        var inSettings = $"{(cut > 0 ? text[..(cut + 1)] : text)} {action} the admin helper in Settings → ADMIN APPS.";
        string where;
        if (_tray == null) where = host != null ? "toast" : "nowhere (no view window, no tray)";
        else if (action != "Remove" && _tray.Notify(text, $"here to {action.ToLowerInvariant()}", () => Run("tray balloon"), within,
                     prompts: true, withoutClick: host == null ? inSettings : null))
            where = host != null ? "toast and tray balloon" : "tray balloon";
        else if (host != null) where = "toast (no balloon: another balloon's click is pending, or Remove)";
        else if (action != "Remove") where = "plain tray balloon pointing to Settings (another balloon's click is pending)";
        else { _tray.Plain(inSettings); where = "plain tray balloon pointing to Settings"; }
        Store.Log($"admin offer {n} ({action}) shown: {where}: \"{text}\"");
        var timer = new DispatcherTimer { Interval = within };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!done) Store.Log($"admin offer {n} ({action}) not clicked within {OfferSeconds} s");
        };
        timer.Start();
    }

    /// The last Attach refused the window and said so (or had said so before): callers don't toast again.
    bool _attachRefusalTold;
    bool _toldGuardUnread;

    /// Make host the window's owner. If Windows refused the owner change anyway (a process whose level
    /// couldn't be read, say), the guard record goes and there is no tab: never half-attached.
    /// viaHelper: the admin helper made host the owner already (Adopt).
    WindowTab? Attach(IntPtr hwnd, IntPtr host, bool viaHelper = false)
    {
        _attachRefusalTold = false;
        if (HandsOff.Window(hwnd)) { Store.Log($"attach refused 0x{hwnd.ToInt64():X}: on the Hands off list"); return null; } // last line (Decision 18)
        var tab = new WindowTab(hwnd, host, viaHelper);
        if (tab.Vanished) { Store.Log($"attach dropped 0x{hwnd.ToInt64():X} [{tab.Process}]: the window closed while it was being recorded"); return null; }
        if (tab.NotGuarded)
        {
            // Without its record on disk a crash would leave the window hidden and owned by a dead Focus.
            Store.Log($"attach refused 0x{hwnd.ToInt64():X} [{tab.Process}]: its guard record couldn't be saved");
            _attachRefusalTold = true;
            // The crash file can't be read (so it can't be written): every attach is refused until it can, said once.
            if (WindowGuard.UnreadReason is { } why)
            {
                if (!_toldGuardUnread) Tell($"Focus can't add windows until it can read %LOCALAPPDATA%\\Focus\\attached-windows.json: {why}");
                _toldGuardUnread = true;
            }
            else Tell($"Focus couldn't hold {tab.Process}: it couldn't save its safety record. See debug.log.");
            return null;
        }
        if (Native.GetWindow(hwnd, Native.GW_OWNER) != host)
        {
            WindowGuard.Remove(tab.Saved);
            // The constructor turned show/hide animations off (never through the helper): back on.
            if (!viaHelper) Native.SetTransitionsDisabled(hwnd, false);
            Store.Log($"attach failed 0x{hwnd.ToInt64():X} [{tab.Process}]: the owner change didn't take");
            Tell($"Focus couldn't hold {tab.Process}: Windows blocked it.");
            _attachRefusalTold = true;
            return null;
        }
        _attached.Add(hwnd);
        EfficiencyWatch();
        if (IsOutlookExplorerTab(tab)) WatchOutlookTabs();
        OfficeDocs.Track(tab); // a workbook's or document's file, so it can reopen after a restart (build plan 5)
        return tab;
    }

    /// A crop removal that waited on a hung app finished (any thread). Its window, if it is a shown tab,
    /// was laid out with its title bar meanwhile (ApplyCrop refuses while it runs): crop it now rather
    /// than at the next move, resize or tab switch. By handle: the window may be attached again.
    void RecropWhenCleared(AttachedWindow cleared) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Quitting) return;
            foreach (var w in AllWindows.Where(w => w.IsVisible).ToList())
                if (w.ShowsWindow(cleared.Hwnd)) w.PlaceActive(); // shown in any of its panes
        });

    /// A view made for a drop (New view) that took no window: it goes quietly, with nothing to undo.
    void DropUnusedView(Workspace ws)
    {
        if (!Views.Contains(ws) || ws.Tabs.Count > 0) return;
        Store.Log($"view \"{ws.Name}\" dropped: the window it was made for wasn't attached");
        if (HostWindowOf(ws) is { } w && w.View == ws)
        {
            if (!w.Shared) { DeletePopped(ws, w); return; }
            if (NextShared(ws) is { } next) w.SwitchTo(next);
            else { w.Unbind(); HideMainIfOtherVisible(w, "drop unused view left no docked view", keepToast: true); }
        }
        ForgetView(ws);
        Save();
    }
}
