using System.Windows;
using System.Windows.Threading;

namespace FocusApp;

/// Decision 7: when an app with a window in a view opens a new top-level window (Ctrl+N, a second
/// document), that window joins the view as a tab, as if it had been dropped on the strip. An admin app held
/// through the admin helper (docs/ELEVATED_APPS.md, build step 4) is the exception: the helper adopts a window
/// only after the user drops it on the helper's own strip, so its new window is offered instead (OfferAdminJoin).
/// A window another process opens because of a held app (Explorer for "reveal in folder", the default browser
/// for a link) joins too, by NewWindowRule (Decision 7, changed 2026-11-27): NoteShownByOther.
public sealed partial class ViewManager
{
    /// A window an app in a view created while Focus was in front, waiting to show and get a title.
    sealed class Born(uint pid, Workspace front, long at)
    {
        public uint Pid { get; } = pid;
        /// The view in front when the window was made (Ctrl+N is pressed in it, before the new window
        /// takes the foreground).
        public Workspace Front { get; } = front;
        public long At { get; } = at;
        public bool Queued { get; set; }
        /// Where it was when it showed: one moved while the button is held over it is being dragged.
        public Native.RECT? ShownRect { get; set; }
        /// Set for a window of another process (NoteShownByOther): the held tab in front as it showed. Front is
        /// that tab's view.
        public NewWindowRule.Held? Cross { get; init; }
        /// For Cross: your last input as it showed (NewWindowRule.Candidate.InputAt).
        public long InputAt { get; init; }
        /// Noted only because an auto-sort rule may take it (NoteShownForRule): Decision 7 never does. Front is
        /// unused then.
        public bool RuleOnly { get; init; }
        /// The tab on screen whose app opened it, if known: it joins that tab's pane (PaneChoice.NewWindow).
        public TabBase? Opener { get; init; }
        /// True for an Office document process (Excel/Word/PowerPoint): uses OfficeLaunchGraceMs for show/readiness waits.
        public bool IsOffice { get; init; }
        /// Normalized Office process name ("EXCEL", "WINWORD", "POWERPNT") when IsOffice is true.
        public string? OfficeProcess { get; init; }
        /// Set by NoteCreated when an active Office cross-process claim exists: NoteShown tries NoteShownByOther first,
        /// keeping this Born entry as a fallback if the claim breaks before the window shows.
        public bool PreferCross { get; init; }
        /// ClaimGeneration of _cross when a cross-process candidate was snapped, so JoinCross rejects
        /// stale snapshots if an outside window interrupted the claim while Excel was loading.
        public long ClaimGen { get; init; }
    }

    // Only windows Focus saw being created: a window shown again (one given back with the grey ✕, or
    // an app's main window restored from the tray) was made earlier, so it is never grabbed.
    readonly Dictionary<IntPtr, Born> _born = new();
    const long BornMaxAgeMs = 30_000;
    // A window that shows later than this after it was made (a hidden helper window an app shows
    // minutes later) is not "the window you just opened".
    const long ShowWithinMs = 5_000;
    // The view window in front as Focus saw the foreground change, in event order. The CREATE event
    // reaches us late; by then the app may have activated its new window, so the live foreground is no
    // help. The window, not its view: switching views from the pill menu changes no foreground.
    ViewWindow? _frontHost;
    long _frontLeftAt = long.MaxValue; // when the foreground left it; MaxValue while it is in front
    IntPtr _frontLeftBy; // the FIRST outside window that took foreground when Focus lost front
    bool _frontLeftByOfficeChain; // cached IsOfficeChainHwnd(_frontLeftBy) at departure time
    const long FrontGraceMs = 500;

    // Shell windows that belong to explorer.exe, like its file windows; never tabs.
    static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
        { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "#32770" }; // #32770: unowned dialogs
    // The shell's other processes (Start, search, Task View, the notification centre): never a window you opened.
    static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
        { "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost", "ShellHost", "TextInputHost", "LockApp" };

    /// EVENT_OBJECT_CREATE, for every window in the system: keep it cheap. Only top-level windows of
    /// processes with a window in a view are noted, and only while Focus (a view or an attached window,
    /// or one of their dialogs) is in front.
    void NoteCreated(IntPtr hwnd)
    {
        if (_attached.Count == 0 || Quitting || !Settings.Current.NewWindowsJoin) return;
        var pid = Native.GetPid(hwnd);
        if (!HoldsProcess(pid)) return;
        if (BrowserLaunchPending(hwnd) || LaunchpadLaunchPending(hwnd)) return; // New web tab / Launchpad takes its own window into the view that asked
        if (((long)Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE) & Native.WS_CHILD) != 0) return;
        var now = Environment.TickCount64;
        var officeProcess = HeldOfficeProcess(pid);
        var isOffice = officeProcess != null;
        if (isOffice && _officeCrash.IsSuppressed(officeProcess, now))
        {
            LogOfficeCrashSuppressed(hwnd, officeProcess);
            _born.Remove(hwnd);
            return;
        }
        // An active-view launch of an Office document beats the same-app rule: prefer NoteShownByOther so it
        // joins the launching view with its opener, while still keeping a fallback Born entry so a late-broken
        // claim doesn't drop the window into nowhere.
        Workspace? claimFront = isOffice && _cross.HasOfficeLaunchClaim(now, hwnd)
            && _cross.View is { } claimView && Views.Contains(claimView) && IsShowing(claimView)
            ? claimView : null;
        // If an outside window (Desktop, unattached Explorer/Outlook, etc.) took foreground and broke
        // the claim, an Office workbook opened there must stay outside Focus even if Excel is already held.
        if (claimFront == null && isOffice && _cross.IsBrokenByOther(hwnd)) return;
        if ((claimFront ?? RecentFrontView(hwnd, isOffice)) is not { } front) return;
        if (_born.Count > 32)
            foreach (var old in _born.Where(b => now - b.Value.At > BornMaxAgeMs).Select(b => b.Key).ToList())
                _born.Remove(old);
        _born[hwnd] = new Born(pid, front, now)
        {
            Opener = OpenerIn(front, pid),
            IsOffice = isOffice,
            OfficeProcess = officeProcess,
            PreferCross = claimFront != null
        };
    }

    /// The tab of ws on screen whose app made a new window (its pane is the one the window joins, PaneChoice): the
    /// focused pane's when it is that app's, else another pane's. Null when none is.
    static TabBase? OpenerIn(Workspace ws, uint pid) =>
        PaneChoice.Opener(ws.ActiveTab, ShownRules.ShownTabs(ws), t => t is WindowTab { Released: false } w && w.Saved.Pid == pid);

    bool HoldsProcess(uint pid)
    {
        foreach (var ws in Views)
            if (Holds(ws, pid)) return true;
        return false;
    }

    string? HeldOfficeProcess(uint pid)
    {
        foreach (var ws in Views)
            foreach (var t in ws.Tabs)
                if (t is WindowTab { Released: false } w && w.Saved.Pid == pid && NewWindowRule.IsOfficeProcess(w.ExeFile ?? w.Process))
                    return OfficeCrashRule.NormalizeProcess(w.ExeFile ?? w.Process);
        return null;
    }

    bool HoldsOfficeProcess(uint pid) => HeldOfficeProcess(pid) != null;

    static bool Holds(Workspace ws, uint pid)
    {
        foreach (var t in ws.Tabs)
            if (t is WindowTab { Released: false } w && w.Saved.Pid == pid) return true;
        return false;
    }

    /// Built-in WebView2 tab triggered a navigation or Office protocol launch: arm the cross-process tracker
    /// for its view so the launched desktop app joins that view (and isn't rejected for having no held tab).
    /// officeProcess: set only for actual Office protocol launches ("EXCEL", "WINWORD", "POWERPNT"), so
    /// ordinary SharePoint HTTP navigations never clear an active Office crash-suppression window.
    internal void NoteWebLaunch(Workspace view, TabBase tab, bool officeLaunch, string? officeProcess = null)
    {
        if (!Views.Contains(view) || !IsShowing(view)) return;
        // Never let a late background/redirect navigation re-arm _cross while an outside app is in front.
        if (ViewInFront(Native.GetForegroundWindow()) != view) return;
        if (officeProcess != null)
            ClearOfficeCrashSuppression(officeProcess);
        _crossOpener = tab;
        _cross.ClaimLaunch(view, view.Name, tab.Title, Environment.TickCount64, officeLaunch);
    }

    /// True when another showing view (other than hiddenWs) has actual Office launch evidence in flight:
    /// an active explicit OfficeLaunch claim, an unattached Office/helper/splash window in the active _cross
    /// chain within OfficeLaunchGraceMs, or an unattached Office window in _born for another showing view
    /// within OfficeLaunchGraceMs — not merely because any held tab is in front.
    internal bool HasActiveOfficeLaunchForOtherView(Workspace hiddenWs)
    {
        var now = Environment.TickCount64;
        if (_cross.View is { } claimView
            && claimView != hiddenWs
            && Views.Contains(claimView)
            && IsShowing(claimView)
            && _cross.HasActiveOfficeLaunchEvidence(now, h => !_attached.Contains(h)))
            return true;
        foreach (var (hwnd, b) in _born)
            if (b.IsOffice
                && !b.RuleOnly
                && !_attached.Contains(hwnd)
                && now - b.At <= NewWindowRule.OfficeLaunchGraceMs
                && b.Front != hiddenWs
                && Views.Contains(b.Front)
                && IsShowing(b.Front))
                return true;
        return false;
    }

    /// EVENT_SYSTEM_FOREGROUND, Focus's own windows included.
    void NoteForeground(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        var chain = Chain(hwnd);
        if (chain.Windows.Count > 0 && HiddenWakeRule.IsShellSurface(Native.GetClass(hwnd)))
            _lastShellFocusAt = now;
        var host = HostIn(chain);
        if (host is { } h)
        {
            _frontHost = h;
            _frontLeftAt = long.MaxValue;
            _frontLeftBy = IntPtr.Zero;
            _frontLeftByOfficeChain = false;
        }
        else if (_frontLeftAt == long.MaxValue)
        {
            // Preserve the FIRST disqualifying outside window until Focus genuinely regains foreground,
            // so a subsequent Excel splash/workbook cannot overwrite Desktop/unattached Explorer evidence.
            _frontLeftAt = now;
            _frontLeftBy = hwnd;
            _frontLeftByOfficeChain = IsOfficeChainHwnd(hwnd);
        }
        // A Hands off window, or an unknown name, counts as another app: it ends the held tab's claim.
        var held = HeldTabAt(chain, out var heldTab);
        // A tab being closed by the red ✕ (SelectWindowForClose brings it forward before posting close)
        // must not re-arm _cross after CloseWindow cleared the claim.
        if (heldTab is WindowTab closingTab && IsClosePending(closingTab.Hwnd))
        {
            held = null;
            heldTab = null;
        }
        var fromBrowser = heldTab is WindowTab wt && NewWindowRule.IsBrowserProcess(wt.Process);
        // When Focus's own host window is in front with an active built-in WebView2 tab, treat that web tab
        // as the active browser tab so external/Office launches from it can claim their new window.
        if (held == null && host is IViewHost { IsShown: true } && host.View is { ActiveTab: WebTab web } ws && Views.Contains(ws))
        {
            held = (ws, ws.Name, web.Title);
            heldTab = web;
            fromBrowser = true;
        }
        if (held != null) _crossOpener = heldTab; // kept as the tracker keeps its claim
        else if (_crossOpener != null && !Views.Any(v => v.Tabs.Contains(_crossOpener))) _crossOpener = null; // its tab is gone
        var keepClaimForOffice = false;
        if (held == null && chain.Windows.Count > 0
            && _cross.View is { } claimView && Views.Contains(claimView) && IsShowing(claimView)
            && _cross.HasOfficeLaunchClaim(now))
        {
            var proc = Native.GetProcessName(hwnd);
            var cls = Native.GetClass(hwnd);
            var explicitOfficeLaunch = _cross.HasExplicitOfficeLaunch(now);
            var createdRecently = (_born.TryGetValue(hwnd, out var born) && !born.RuleOnly && now - born.At <= NewWindowRule.OfficeLaunchGraceMs)
                || _cross.IsNewSinceClaim(hwnd, now, NewWindowRule.OfficeLaunchGraceMs);
            keepClaimForOffice = !_officeCrash.IsSuppressed(proc, now)
                && NewWindowRule.IsNonBreakingOfficeForeground(proc, cls, explicitOfficeLaunch, createdRecently);
        }
        _cross.Foreground(hwnd, held, host != null, now, fromBrowser, keepClaimForOffice);
    }

    /// The held tab last in front: a window another app opens joins its pane (PaneChoice).
    TabBase? _crossOpener;

    // ── Windows of other processes (NewWindowRule, NewWindowTracker) ──
    readonly NewWindowTracker<Workspace> _cross = new();
    readonly OfficeCrashGuard _officeCrash = new();
    readonly HashSet<IntPtr> _crashSuppressLogged = new();

    void LogOfficeCrashSuppressed(IntPtr hwnd, string? process)
    {
        if (_crashSuppressLogged.Count > 128) _crashSuppressLogged.Clear();
        if (_crashSuppressLogged.Add(hwnd))
            Store.Log($"new window 0x{hwnd.ToInt64():X} [{process}] not joined: Office crash recovery in progress");
    }

    /// The held tab whose window is the one in front or owns it (chain), if its view is the one on screen in its window.
    (Workspace View, string Name, string Tab)? HeldTabAt(FocusApp.OwnerChain.Chain chain, out TabBase? tab)
    {
        tab = null;
        if (_attached.Count == 0) return null;
        foreach (var fg in chain.Windows)
        {
            if (!_attached.Contains(fg)) continue;
            if (FindWindowTab(fg) is not { } f || HostWindowOf(f.Ws) is not { } host || host.View != f.Ws || !((IViewHost)host).IsShown) return null;
            tab = f.Tab;
            return (f.Ws, f.Ws.Name, f.Tab.Title);
        }
        return null;
    }

    /// EVENT_OBJECT_CREATE: every window in the system, so only top-level ones, once a tab has been in front.
    void NoteCreatedByOther(IntPtr hwnd)
    {
        if (_cross.View == null || ((long)Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE) & Native.WS_CHILD) != 0) return;
        _cross.Created(hwnd, Environment.TickCount64);
    }

    /// EVENT_OBJECT_SHOW of a window not noted at its creation: every window shown in the system, so the cheap
    /// checks come first. Only a window Focus saw made moments ago (one given back, or restored from the tray,
    /// was made long ago), while a held window is in front or was a moment ago.
    void NoteShownByOther(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        if (_cross.View is not { } view || !_cross.IsNew(hwnd, now, _cross.MaxCreatedAgeMs(now, hwnd)) || Quitting
            || !Settings.Current.NewWindowsJoin || !Views.Contains(view)) return;
        // Decision 18: a listed app's window is asked nothing past its pid (sweep 2 #4).
        var pid = Native.GetPid(hwnd);
        if (HandsOff.Pid(pid, ExeNameCache.NewWindowAgeMs)) return;
        if (((long)Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE) & Native.WS_CHILD) != 0) return;
        if (pid == (uint)Environment.ProcessId || BrowserLaunchPending(hwnd) || LaunchpadLaunchPending(hwnd)) return;
        var hasOwner = Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero;
        var cls = Native.GetClass(hwnd);
        var process = Native.GetProcessName(hwnd);
        // Office splash screens, startup dialogs (MsoSplash, NUIDialog, bosa_sdm_XL9) and launch helpers
        // (protocolhandler, msohtmed, OpenWith) carry the claim onward regardless of owner, tool style, or
        // process age, and never join as tabs themselves.
        if (NewWindowRule.IsOfficeChainWindow(process, cls))
        {
            if (_officeCrash.IsSuppressed(process, now)) { _born.Remove(hwnd); return; }
            _cross.Shown(hwnd, Native.GetForegroundWindow(), now, Native.LastInputAt(), splash: true, process, cls);
            _born.Remove(hwnd);
            return;
        }
        if (hasOwner) return; // menus, tooltips, dialogs
        if (_officeCrash.IsSuppressed(process, now))
        {
            LogOfficeCrashSuppressed(hwnd, process);
            _born.Remove(hwnd);
            return;
        }
        // A held app's own windows follow the same-app rule (NoteCreated), except an Office document launched
        // from an active showing view (which joins the launching view instead of another view).
        if (HoldsProcess(pid) && !(_cross.HasOfficeLaunchClaim(now, hwnd) && HoldsOfficeProcess(pid))) return;
        if (ShellClasses.Contains(cls) || cls == "Windows.UI.Core.CoreWindow") return;
        if (ShellProcesses.Contains(process) || (process.Equals("explorer", StringComparison.OrdinalIgnoreCase) && cls != "CabinetWClass")) return;
        // None of these is part of the held app's chain, so their foreground breaks the claim (the Start menu or
        // search taking the front keeps a window launched from there out): an ignored app's windows, and windows
        // a closed tab waits for (restore puts those in their own view).
        if (Settings.Current.IsIgnored(process)) return;
        if (RestoreWants(hwnd, process, cls))
        {
            Store.Log($"new window 0x{hwnd.ToInt64():X} [{process}] not joined: a closed tab is waiting for it");
            _born.Remove(hwnd);
            return;
        }
        // A tool window is never a tab, but a new process's one is its splash screen: it carries the claim on.
        var ex = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
        var tool = (ex & Native.WS_EX_TOOLWINDOW) != 0;
        var isOffice = NewWindowRule.IsOfficeProcess(process);
        var officeLaunch = _cross.HasOfficeLaunchClaim(now, hwnd) && isOffice;
        var splash = tool && JustStarted(pid, officeLaunch ? NewWindowRule.OfficeLaunchGraceMs : NewWindowRule.HeldGraceMs);
        if ((ex & Native.WS_EX_NOACTIVATE) != 0 || (tool && !splash)) return;
        var input = Native.LastInputAt();
        if (_cross.Shown(hwnd, Native.GetForegroundWindow(), now, input, splash, process, cls) is not { } snap) return;
        if (_born.Count > 32)
            foreach (var old in _born.Where(b => now - b.Value.At > BornMaxAgeMs).Select(b => b.Key).ToList())
                _born.Remove(old);
        _born[hwnd] = new Born(pid, view, now)
        {
            Cross = snap,
            InputAt = input,
            Opener = _crossOpener,
            IsOffice = isOffice,
            OfficeProcess = isOffice ? OfficeCrashRule.NormalizeProcess(process) : null,
            ClaimGen = _cross.ClaimGeneration
        };
        NoteShown(hwnd);
    }

    /// Its process started moments ago (a splash screen is its first window).
    static bool JustStarted(uint pid, long maxAgeMs = NewWindowRule.HeldGraceMs) =>
        Native.GetProcessStartTime(pid) is var start and not 0
        && DateTime.UtcNow.ToFileTimeUtc() - start <= maxAgeMs * 10_000;

    /// A closed tab is waiting for a window like it (same class and same app, since classes such as
    /// Chrome_WidgetWin_1 or CabinetWClass are shared by many apps): Brave's windows coming back after a restart (WatchingLate),
    /// Start in a closed app tab, a file or email reopening. Restore takes those into their own view.
    /// A listed app's tab isn't waited for by class (CanMatch), and hwnd's class is read only after its Hands off
    /// check (cls: already read by the caller).
    bool RestoreWants(IntPtr hwnd, string process, string? cls = null) =>
        RestoreWait.Wants(WaitingTabs(), process, WatchingLate || _startsWaiting > 0, () => HandsOff.WindowOrUnknown(hwnd),
            () => cls ?? Native.GetClass(hwnd));

    /// Start on a greyed app tab is waiting for a window of this app (RestoreWait.AppStarting).
    bool StartWaits(string process) => RestoreWait.AppStarting(WaitingTabs(), process);

    IEnumerable<(string, string?, bool, bool)> WaitingTabs() => Views.SelectMany(v => v.Tabs).OfType<ClosedTab>()
        .Select(t => (t.App, t.IsApp ? t.Window?.Class : null, t.State == ClosedState.Opening, TabListed(t)));

    /// A window of another process has shown, has a title and passes readiness: decide immediately without
    /// an extra fixed delay. An admin window that no tab holds stays out: the helper's offer is only for an
    /// admin app already held (OfferAdminJoin).
    async Task JoinCross(IntPtr hwnd, Born b)
    {
        await Task.Yield();
        if (Quitting || !StillThere(hwnd, ExeNameCache.NewWindowAgeMs) || !Native.IsWindowVisible(hwnd) || Native.IsCloaked(hwnd)
            || _attached.Contains(hwnd))
        {
            if (!b.IsOffice) RefuseCross(hwnd);
            return;
        }
        var pid = Native.GetPid(hwnd);
        var process = Native.GetProcessName(hwnd);
        var cls = Native.GetClass(hwnd);
        if (_officeCrash.IsSuppressed(process, Environment.TickCount64))
        {
            LogOfficeCrashSuppressed(hwnd, process);
            RefuseCross(hwnd, process, cls);
            return;
        }
        if (b.ClaimGen != _cross.ClaimGeneration || (b.IsOffice && _cross.IsBrokenByOther(hwnd)))
        {
            Store.Log($"new window 0x{hwnd.ToInt64():X} [{process}] not joined: outside window interrupted claim");
            RefuseCross(hwnd, process, cls);
            return;
        }
        if (NewWindowRule.IsOfficeChainWindow(process, cls) || NewWindowRule.IsOfficeDialog(process, cls))
            return;
        var refusal = WindowOps.NeedsHelper(hwnd) ? "runs as administrator (drag it onto the strip yourself)"
            : JoinRefusal(hwnd, pid, process);
        var c = new NewWindowRule.Candidate(process, b.At, b.InputAt, pid == (uint)Environment.ProcessId,
            HoldsProcess(pid), IsForegroundForJoin(hwnd, b, process), refusal);
        var v = NewWindowRule.Decide(c, b.Cross, Views.Contains(b.Front) && IsShowing(b.Front), ShowingAll);
        Store.Log($"new window 0x{hwnd.ToInt64():X} [{process}] {v.Reason}");
        if (v.Join) AddWindow(hwnd, b.Front, cause: "new window joined", opener: b.Opener);
        else RefuseCross(hwnd, process, cls);
    }

    /// Rejects hwnd from the cross-process chain unless it is an Office splash/dialog/helper window,
    /// which must never poison _cross by setting _broken = true.
    void RefuseCross(IntPtr hwnd, string? process = null, string? cls = null)
    {
        if (process != null || cls != null)
        {
            if (NewWindowRule.IsOfficeChainWindow(process, cls) || NewWindowRule.IsOfficeDialog(process, cls))
                return;
        }
        else if (StillThere(hwnd, ExeNameCache.NewWindowAgeMs))
        {
            var pid = Native.GetPid(hwnd);
            if (!HandsOff.Pid(pid, ExeNameCache.NewWindowAgeMs))
            {
                var p = Native.GetProcessName(hwnd);
                var c = Native.GetClass(hwnd);
                if (NewWindowRule.IsOfficeChainWindow(p, c) || NewWindowRule.IsOfficeDialog(p, c))
                    return;
            }
        }
        _cross.Refused(hwnd);
    }

    bool IsWindowOrOwnedForeground(IntPtr hwnd, out FocusApp.OwnerChain.Chain chain, out IntPtr fg)
    {
        fg = Native.GetForegroundWindow();
        if (fg == hwnd) { chain = default; return true; }
        chain = fg != IntPtr.Zero ? Chain(fg) : new FocusApp.OwnerChain.Chain(Array.Empty<IntPtr>(), null);
        return chain.Windows.Contains(hwnd);
    }

    bool IsForegroundForJoin(IntPtr hwnd, Born b, string? process = null)
    {
        if (IsWindowOrOwnedForeground(hwnd, out var chain, out var fg)) return true;
        if (b.Cross is not { } cross) return false;
        var proc = process ?? (b.IsOffice ? "EXCEL" : null);
        var isLauncherOrHost = (HostIn(chain) is IViewHost vh && vh.CurrentView == b.Front)
            || (b.Opener is WindowTab wt && !wt.Released && (fg == wt.Hwnd || chain.Windows.Contains(wt.Hwnd)));
        return NewWindowRule.ForegroundSatisfied(false, cross, proc, isLauncherOrHost);
    }

    bool IsOfficeChainHwnd(IntPtr h)
    {
        if (h == IntPtr.Zero || HandsOff.WindowOrUnknown(h)) return false;
        return NewWindowRule.IsOfficeChainWindow(Native.GetProcessName(h), Native.GetClass(h));
    }

    /// The view in front now, or until just now (FrontGraceMs) ONLY when the window that took foreground
    /// is candidateHwnd itself (or an Office splash/helper) — never when the user clicked an outside window.
    Workspace? RecentFrontView(IntPtr candidateHwnd = default, bool isOffice = false)
    {
        if (_frontHost == null)
            return ViewInFront(Native.GetForegroundWindow()); // e.g. no foreground change seen since start
        if (AllWindows.Contains(_frontHost)
            && ((IViewHost)_frontHost).CurrentView is { } v && Views.Contains(v))
        {
            var leftByOffice = isOffice && _frontLeftAt != long.MaxValue && _frontLeftByOfficeChain;
            if (NewWindowRule.SameAppFrontAllowed(
                _frontLeftAt == long.MaxValue, _frontLeftAt, Environment.TickCount64, FrontGraceMs,
                _frontLeftBy, candidateHwnd, leftByOffice))
                return v;
        }
        if (_frontLeftBy != IntPtr.Zero && _attached.Contains(_frontLeftBy))
            return ViewInFront(Native.GetForegroundWindow());
        return null;
    }

    /// True when the first outside window that took foreground when Focus lost front belongs to this
    /// same-app launch (hwnd itself, a dialog owned by hwnd, an attached window, another pending window of
    /// the same pid, or a cached Office splash/helper) — false for Desktop / unattached Explorer / Outlook.
    bool SameAppDepartureAllows(IntPtr hwnd, Born b)
    {
        if (_frontLeftAt == long.MaxValue) return true;
        if (_frontLeftBy == hwnd) return true;
        if (b.IsOffice && _frontLeftByOfficeChain) return true;
        if (_attached.Contains(_frontLeftBy)) return true;
        if (_born.TryGetValue(_frontLeftBy, out var other) && other.Pid == b.Pid) return true;
        if (_frontLeftBy != IntPtr.Zero && Chain(_frontLeftBy).Windows.Contains(hwnd)) return true;
        return false;
    }

    /// The view whose window is fg, or owns it: a view window, an attached window or a dialog of either
    /// (attached windows are owned by their view window, so it tops their owner chain).
    Workspace? ViewInFront(IntPtr fg) => HostInFront(fg) is IViewHost h ? h.CurrentView : null;

    /// The view window that is fg or the nearest one up its owner chain. Null if a Hands off window, or an
    /// unknown name, is fg or comes before it in the chain.
    ViewWindow? HostInFront(IntPtr fg) => HostIn(Chain(fg));

    ViewWindow? HostIn(FocusApp.OwnerChain.Chain chain)
    {
        if (ViewCyclePress.HostInChain(chain.Windows, AllWindows.Select(w => (((IViewHost)w).Handle, w))) is { } host)
            return host;
        if (_main is { } main && chain.Windows.Any(main.OwnsTaskbarProxy))
            return main;
        return null;
    }

    /// fg, then each owner up its chain (GW_OWNER), each checked against the Hands off list first (Decision 18).
    FocusApp.OwnerChain.Chain Chain(IntPtr fg)
    {
        var held = HeldPids();
        return FocusApp.OwnerChain.Checked(fg, Native.Owner, h => HandsOff.Look(h, held.GetValueOrDefault(h)));
    }

    /// Every app window a view holds, with the pid it was held with: saved state only, no window is asked.
    Dictionary<IntPtr, uint> HeldPids()
    {
        var pids = new Dictionary<IntPtr, uint>();
        foreach (var t in Views.SelectMany(v => v.Tabs).OfType<WindowTab>())
            if (!t.Released) pids[t.Hwnd] = t.Saved.Pid;
        return pids;
    }

    /// EVENT_OBJECT_SHOW of a window noted at its creation.
    void NoteShown(IntPtr hwnd)
    {
        var b = _born[hwnd];
        var now = Environment.TickCount64;
        var showWithin = b.IsOffice ? NewWindowRule.OfficeLaunchGraceMs : ShowWithinMs;
        if (now - b.At > showWithin) { _born.Remove(hwnd); return; }
        if (!b.RuleOnly && b.IsOffice)
        {
            var proc = b.OfficeProcess ?? (HandsOff.Pid(b.Pid, ExeNameCache.NewWindowAgeMs) ? null : Native.GetProcessName(hwnd));
            if (_officeCrash.IsSuppressed(proc, now))
            {
                LogOfficeCrashSuppressed(hwnd, proc);
                _born.Remove(hwnd);
                return;
            }
        }
        if (b.PreferCross && b.Cross == null && !b.Queued)
        {
            NoteShownByOther(hwnd);
            if (!_born.TryGetValue(hwnd, out var current) || current != b) return;
            if (_cross.IsBrokenByOther(hwnd))
            {
                _born.Remove(hwnd);
                return;
            }
            if (!HandsOff.Pid(b.Pid, ExeNameCache.NewWindowAgeMs) && RestoreWants(hwnd, Native.GetProcessName(hwnd)))
            {
                _born.Remove(hwnd);
                return;
            }
        }
        if (!b.Queued) b.ShownRect = Native.GetWindowRect(hwnd, out var r) ? r : null;
        Application.Current.Dispatcher.BeginInvoke(() => JoinLater(hwnd), DispatcherPriority.Background);
    }

    /// The window showed: check readiness immediately, then poll adaptively (100 ms for the first 10 ticks,
    /// then 300 ms), waiting up to OfficeLaunchGraceMs (15 s) for Office windows.
    async void JoinLater(IntPtr hwnd)
    {
        if (!_born.TryGetValue(hwnd, out var b) || b.Queued) return;
        // Decision 18, before any title or state is read (sweep 2 #4): an app listed since it was noted.
        if (HandsOff.Pid(b.Pid)) { _born.Remove(hwnd); _cross.Refused(hwnd); return; }
        if (!b.RuleOnly && b.IsOffice)
        {
            var proc = b.OfficeProcess ?? (StillThere(hwnd, ExeNameCache.MaxAgeMs) ? Native.GetProcessName(hwnd) : null);
            if (_officeCrash.IsSuppressed(proc, Environment.TickCount64))
            {
                LogOfficeCrashSuppressed(hwnd, proc);
                _born.Remove(hwnd);
                RefuseCross(hwnd, proc);
                return;
            }
        }
        b.Queued = true;
        try
        {
            var deadline = Environment.TickCount64 + NewWindowRule.MaxJoinWaitMs(b.IsOffice);
            var held = false; // the button was seen held over it
            for (var i = 0; ; i++)
            {
                var delay = NewWindowRule.NextPollDelayMs(i);
                if (delay > 0)
                {
                    var remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                    {
                        _born.Remove(hwnd);
                        // Another app's window that never got a title or the foreground: only logged (NewWindowRule).
                        if (b.Cross != null)
                        {
                            RefuseCross(hwnd);
                            var procName = StillThere(hwnd, ExeNameCache.MaxAgeMs) ? Native.GetProcessName(hwnd) : "?";
                            Store.Log($"new window 0x{hwnd.ToInt64():X} [{procName}] not joined: no title or foreground in time");
                        }
                        else if (b.RuleOnly)
                        {
                            var procName = StillThere(hwnd, ExeNameCache.MaxAgeMs) ? Native.GetProcessName(hwnd) : "?";
                            Store.Log($"new window 0x{hwnd.ToInt64():X} [{procName}] not sorted: no title or foreground in time");
                        }
                        return;
                    }
                    await Task.Delay((int)Math.Min(delay, remaining)); // resumes on the UI thread (started from a dispatcher callback)
                }
                if (!_born.TryGetValue(hwnd, out var now) || now != b) return; // destroyed (handle maybe reused)
                if (Quitting || !StillThere(hwnd, ExeNameCache.NewWindowAgeMs) || _attached.Contains(hwnd)) { _born.Remove(hwnd); return; }
                if (!Native.IsWindowVisible(hwnd)) { b.Queued = false; return; } // a later show asks again
                if (Native.GetTitle(hwnd).Length == 0 || Native.IsCloaked(hwnd)) continue;
                // Another app's window joins once it (or an owned dialog) has the foreground, or — under an
                // Office claim — while the launching tab or Focus host still holds foreground (taskbar flash).
                if (b.Cross != null && !IsForegroundForJoin(hwnd, b)) continue;
                // A window only a rule would take (Decision 20) must come to the front by itself, as a window you
                // opened does: a background prompt that only flashes on the taskbar is never hidden into a view.
                if (b.RuleOnly && !IsWindowOrOwnedForeground(hwnd, out _, out _)) continue;
                // Torn out of a browser or Explorer and still being dragged: you're placing it yourself
                // (the drop strip covers dropping it into a view).
                if (hwnd == _dragHwnd) { _born.Remove(hwnd); RefuseCross(hwnd); return; }
                if (!(Native.PrimaryButtonDown && UnderCursor(hwnd))) break;
                // The button is held over it: a click landing in it (clicking into a fresh document), or a
                // drag not seen as one yet. Look again; one that moved since it showed is being placed by hand.
                held = true;
            }
            _born.Remove(hwnd);
            if (held && b.ShownRect is { } shown && Native.GetWindowRect(hwnd, out var at)
                && (at.Left != shown.Left || at.Top != shown.Top || at.Width != shown.Width || at.Height != shown.Height))
                { RefuseCross(hwnd); return; }
            // An auto-sort rule beats Decision 7 (Decision 20).
            if (await SortByRule(hwnd, b) || b.RuleOnly) return;
            if (Quitting || !StillThere(hwnd, ExeNameCache.NewWindowAgeMs) || _attached.Contains(hwnd)) return; // gone while a rule asked its file
            var joinProcess = b.OfficeProcess ?? Native.GetProcessName(hwnd);
            if (_officeCrash.IsSuppressed(joinProcess, Environment.TickCount64))
            {
                LogOfficeCrashSuppressed(hwnd, joinProcess);
                RefuseCross(hwnd, joinProcess);
                return;
            }
            if (b.Cross != null) { await JoinCross(hwnd, b); return; }
            // "Not focused" (Show all windows): no view is in use, so a new window joins none.
            if (ShowingAll) return;
            // You left Focus meanwhile for another app: don't pull Focus back in front or hijack an
            // Office workbook opened from the Desktop / an unattached Explorer or Outlook window.
            if (b.IsOffice && _cross.IsBrokenByOther(hwnd)) return;
            if (!SameAppDepartureAllows(hwnd, b)) return;
            var fg = Native.GetForegroundWindow();
            if (ViewInFront(fg) == null && Native.GetPid(fg) != b.Pid) return;
            var admin = WindowOps.NeedsHelper(hwnd);
            if (!CanJoin(hwnd, b.Pid, adminOk: admin)) return;
            // Start on a greyed tab of this app is waiting for its window (sweep 2 #2): never a second tab.
            if (StartWaits(Native.GetProcessName(hwnd)))
                { Store.Log($"new window 0x{hwnd.ToInt64():X} not joined: Start is waiting for it"); return; }
            if (PickView(b) is not { } target) return;
            if (admin) { OfferAdminJoin(hwnd, b.Pid, target, b.Opener); return; }
            Store.Log($"new window joins \"{target.Name}\": [{Native.GetProcessName(hwnd)}] \"{Native.GetTitle(hwnd)}\"");
            AddWindow(hwnd, target, cause: "new window joined", opener: b.Opener);
        }
        catch (Exception ex) { Store.Log($"new window join failed: {ex}"); }
    }

    /// A real app window: the same filters as the drop strip's list, and none of the shell's,
    /// Outlook's but its secondary explorers (Decision 4 handles compose windows), or elevated apps' (UIPI blocks owner changes).
    /// process: its process name, if the caller has it. minimizedOk: a minimized window passes the size check
    /// (a closed app tab's window, RestoreScan.Candidates; never a new window joining, whose rect must be real).
    /// adminOk: an admin window passes too (a new window of an admin app held through the helper), if it is
    /// a main window by the helper's own rule: not a dialog (#32770, below) and with a minimize box.
    static bool CanJoin(IntPtr hwnd, uint pid, string? process = null, bool minimizedOk = false, bool adminOk = false) =>
        JoinRefusal(hwnd, pid, process, minimizedOk, adminOk) == null;

    /// Why CanJoin turns the window down, for debug.log; null when it accepts it.
    static string? JoinRefusal(IntPtr hwnd, uint pid, string? process = null, bool minimizedOk = false, bool adminOk = false)
    {
        if (Native.GetPid(hwnd) != pid) return "another process's window";
        if (pid == (uint)Environment.ProcessId) return "Focus's own window";
        if (HandsOff.Pid(pid)) return "on the Hands off list"; // before anything asks its process (Decision 18)
        if (!Native.IsAppWindow(hwnd)) return "not an app window (hidden, untitled or a tool window)";
        if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return "an owned window (a dialog or popup)";
        var ex = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
        if ((ex & (Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST)) != 0) return "a toast or overlay (no-activate or always on top)";
        var cls = Native.GetClass(hwnd);
        if (ShellClasses.Contains(cls)) return $"a shell window or dialog ({cls})";
        // A minimized window's rect is its caption stub.
        if (!(minimizedOk && Native.IsIconic(hwnd)) && Native.GetWindowRect(hwnd, out var r) && (r.Width < 120 || r.Height < 80)) return "too small";
        process ??= Native.GetProcessName(hwnd);
        // Outlook: only an explorer other than the main window (a Calendar opened in a new window); its
        // email windows follow Decision 4, and its main window stays on the desktop (2i).
        if (process.Equals("OUTLOOK", StringComparison.OrdinalIgnoreCase)
            && !TabNative.IsOutlookOtherExplorer(hwnd, process, Native.GetTitle(hwnd))) return "Outlook's main window or an email window";
        if (Settings.Current.IsIgnored(process)) return "on the ignored apps list"; // the settings page's ignored apps (6a)
        // explorer.exe also runs the shell (copy progress, Run, Start): only its folder windows.
        if (process.Equals("explorer", StringComparison.OrdinalIgnoreCase) && cls != "CabinetWClass") return $"shell UI ({cls})";
        if (adminOk) return ((long)Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE) & Native.WS_MINIMIZEBOX) != 0
            ? null : "an admin window that isn't a main window (no minimize box)";
        if (Native.OutranksFocus(pid) == true) return "runs as administrator"; // UIPI: Focus can't own it
        return null;
    }

    // When each admin process's new window was last offered: one hint per app per OfferAgainMs, so a burst of
    // windows (Ctrl+N held, a restored session) doesn't stack hints. A later one in that time is still listed
    // greyed in the "+ Window" picker.
    readonly Dictionary<uint, long> _adminOffered = new();

    /// An offered admin window's opener (PaneChoice.NewWindow), until it is dropped on the strip or AdminOpenerMs
    /// passes.
    readonly Dictionary<IntPtr, (TabBase Tab, long At)> _adminOpeners = new();
    const long AdminOpenerMs = 300_000;

    /// The opener noted when hwnd was offered, once: a later drop of it joins that tab's pane.
    TabBase? TakeAdminOpener(IntPtr hwnd) =>
        _adminOpeners.Remove(hwnd, out var o) && Environment.TickCount64 - o.At < AdminOpenerMs ? o.Tab : null;
    const long OfferAgainMs = 10_000;

    /// A new main window of an admin app held through the helper. The helper adopts only a window it saw
    /// dropped on its own strip (its security rule; Adopt is refused otherwise), so Focus can't add it on its
    /// own: a hint says how, and the "+ Window" picker lists it greyed with the same line. The hint is a toast on
    /// the view and a tray balloon too: the new window often opens over the view and covers its toast row.
    void OfferAdminJoin(IntPtr hwnd, uint pid, Workspace target, TabBase? opener)
    {
        var process = Native.GetProcessName(hwnd);
        var what = $"new admin window 0x{hwnd.ToInt64():X} [{process}] \"{Native.GetTitle(hwnd)}\"";
        if (AdminHelper.Client == null) { Store.Log($"{what}: not offered, the admin helper isn't running"); return; }
        var now = Environment.TickCount64;
        foreach (var old in _adminOpeners.Where(o => now - o.Value.At >= AdminOpenerMs).Select(o => o.Key).ToList()) _adminOpeners.Remove(old);
        if (opener != null) _adminOpeners[hwnd] = (opener, now); // its drop joins the opener's pane (TakeAdminOpener)
        if (_adminOffered.TryGetValue(pid, out var at) && now - at < OfferAgainMs) { Store.Log($"{what}: offered just now, not again"); return; }
        foreach (var old in _adminOffered.Where(o => now - o.Value >= OfferAgainMs).Select(o => o.Key).ToList()) _adminOffered.Remove(old);
        _adminOffered[pid] = now;
        Store.Log($"{what}: offered for \"{target.Name}\" (the helper adopts only a window dropped on its strip)");
        var text = $"{process} opened a new window. It runs as administrator: drag it by its title bar onto \"{target.Name}\" on the strip to add it.";
        if (HostWindowOf(target) is { IsVisible: true } host) host.ShowToast(text);
        _tray?.Hint(text);
    }

    static bool UnderCursor(IntPtr hwnd) =>
        Native.GetCursorPos(out var p) && Native.GetWindowRect(hwnd, out var r) && r.Contains(p);

    /// The view in front if it holds the app — or when PreferCross was set by an active Office cross-process
    /// launch claim for b.Front — else a view on screen showing the app in one of its panes, most recently used
    /// first. A hidden view never takes it: that would switch views under the user.
    Workspace? PickView(Born b)
    {
        if (Views.Contains(b.Front) && IsShowing(b.Front)
            && (Holds(b.Front, b.Pid) || b.PreferCross))
            return b.Front;
        return _recent.FirstOrDefault(v => Views.Contains(v) && IsShowing(v)
            && ShownRules.ShownTabs(v).Any(s => s is WindowTab { Released: false } t && t.Saved.Pid == b.Pid));
    }
}
