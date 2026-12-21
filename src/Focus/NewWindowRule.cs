namespace FocusApp;

/// Decision 7 for a window another process opens because of a held app (Changed 2026-11-27): T3 Code revealing
/// a file in File Explorer, a link opening the default browser, a document opening in Word. Pure, so the rule is
/// unit-tested (tests/Focus.Tests); NewWindowTracker keeps the state, ViewManager.NewWindows gathers the facts
/// and acts on the verdict.
///
/// The window joins when it was just made and showed while a held window of the view on screen was in front, or
/// within HeldGraceMs after one left the front, shortly after you pressed a key or clicked, with nothing the user
/// picked in between (the Start menu, the taskbar, the desktop, an app already open), and it then took the
/// foreground itself.
public static class NewWindowRule
{
    /// How long after the held window left the front (and after your last input) a window it caused may still
    /// show (a shell launch, a cold start).
    public const long HeldGraceMs = 3_000;
    /// A chain of windows it caused (Word's splash, then its document) keeps the held tab's claim this long at most.
    public const long ChainMaxMs = 15_000;
    /// SharePoint / Outlook / Explorer / Teams / browser → Office (Excel, Word, PowerPoint) launches routinely
    /// take 4–12 s (protocol confirmation, auth, workbook download): keep an Office launch claim open this long.
    public const long OfficeLaunchGraceMs = 15_000;
    /// Fast adaptive polling while waiting for a new window to become ready: 100 ms for the first 10 ticks (1 s),
    /// then 300 ms, up to JoinMaxWaitMs (3 s) normally or OfficeLaunchGraceMs (15 s) for Office windows.
    public const int FastPollDelayMs = 100;
    public const int SlowPollDelayMs = 300;
    public const int FastPollTicks = 10;
    public const long JoinMaxWaitMs = 3_000;

    /// Recognises desktop Office document apps (accepts "EXCEL", "EXCEL.exe", etc.).
    public static bool IsOfficeProcess(string? process)
    {
        if (string.IsNullOrWhiteSpace(process)) return false;
        var name = process.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Equals("EXCEL", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WINWORD", StringComparison.OrdinalIgnoreCase)
            || name.Equals("POWERPNT", StringComparison.OrdinalIgnoreCase);
    }

    /// Recognises Office launch-helper processes that transiently appear between clicking a link/file and
    /// the Office document window opening (accepts "protocolhandler", "protocolhandler.exe", etc.).
    public static bool IsOfficeHelperProcess(string? process)
    {
        if (string.IsNullOrWhiteSpace(process)) return false;
        var name = process.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Equals("protocolhandler", StringComparison.OrdinalIgnoreCase)
            || name.Equals("msohtmed", StringComparison.OrdinalIgnoreCase)
            || name.Equals("OpenWith", StringComparison.OrdinalIgnoreCase);
    }

    /// Recognises Office splash screens and startup dialogs (MsoSplash, NUIDialog, bosa_sdm_XL9 / bosa_sdm_*).
    public static bool IsOfficeTransientClass(string? windowClass)
    {
        if (string.IsNullOrWhiteSpace(windowClass)) return false;
        var cls = windowClass.Trim();
        return cls.Equals("MsoSplash", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("NUIDialog", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("bosa_sdm_", StringComparison.OrdinalIgnoreCase);
    }

    /// True when a window is an Office splash/startup dialog or launch-helper window that should carry an
    /// active claim onward regardless of WS_EX_TOOLWINDOW or process age, without joining as a tab itself.
    public static bool IsOfficeChainWindow(string? process, string? windowClass) =>
        IsOfficeTransientClass(windowClass) || IsOfficeHelperProcess(process);

    /// True when a window is a #32770 dialog owned by an Office app or Office launch helper.
    public static bool IsOfficeDialog(string? process, string? windowClass) =>
        string.Equals(windowClass?.Trim(), "#32770", StringComparison.Ordinal)
        && (IsOfficeProcess(process) || IsOfficeHelperProcess(process));

    /// True when foreground moving to this window while an active claim exists on a showing view should not
    /// break the claim: Office launch helpers, transient Office classes (MsoSplash, NUIDialog, bosa_sdm_*),
    /// #32770 dialogs of Office/helper processes, or an Office-process window when an explicit OfficeLaunch
    /// is active or the window was created recently (so Alt+Tabbing to an existing unheld Office window still
    /// breaks the claim).
    public static bool IsNonBreakingOfficeForeground(
        string? process,
        string? windowClass,
        bool explicitOfficeLaunch = false,
        bool createdRecently = false)
    {
        if (IsOfficeHelperProcess(process) || IsOfficeTransientClass(windowClass) || IsOfficeDialog(process, windowClass))
            return true;
        return IsOfficeProcess(process) && (explicitOfficeLaunch || createdRecently);
    }

    /// Adaptive poll delay for readiness waiting: 0 ms on the first check (check immediately), FastPollDelayMs
    /// for the first FastPollTicks retries, then SlowPollDelayMs.
    public static int NextPollDelayMs(int attempt) =>
        attempt <= 0 ? 0 : attempt <= FastPollTicks ? FastPollDelayMs : SlowPollDelayMs;

    /// Total readiness wait budget before giving up on a shown window becoming titled and foreground.
    public static long MaxJoinWaitMs(bool isOffice) =>
        isOffice ? OfficeLaunchGraceMs : JoinMaxWaitMs;

    /// Recognises desktop browser processes whose links may launch an Office desktop app.
    public static bool IsBrowserProcess(string? process) => HiddenBrowserRule.IsBrowserProcess(process);

    /// The held window in front last, as it was when the candidate showed.
    /// LeftAt: when the foreground left it; long.MaxValue while it is still in front.
    /// Broken: since it left, a window that was already open (the taskbar, the desktop, another app) took the front.
    /// ChainInFront: the front is a window the held app caused (its splash screen), not one the user picked.
    /// OfficeLaunch: an explicit Office protocol (ms-excel:/ms-word:/ms-powerpoint:) or SharePoint launch was triggered.
    /// FromBrowser: the tab in front was a held browser or a built-in WebView2 tab.
    public readonly record struct Held(
        string View, string Tab, long LeftAt, bool Broken, bool ChainInFront,
        bool OfficeLaunch = false, bool FromBrowser = false);

    /// What Focus knows about the new window when it decides. InputAt: your last key press, click or mouse move
    /// as it showed. Refusal: why the drop strip's filters (CanJoin) turn it down, or null when they accept it.
    public readonly record struct Candidate(
        string Process, long ShownAt, long InputAt, bool IsFocus, bool HeldProcess, bool IsForeground, string? Refusal);

    public readonly record struct Verdict(bool Join, string Reason);

    /// True when an Office document app is appearing under any unbroken held-tab claim (Outlook email tabs,
    /// File Explorer, Teams, T3, browsers, WebView2, etc.).
    public static bool IsOfficeLaunch(Held h, string? process) =>
        !h.Broken && IsOfficeProcess(process);

    /// Whether a candidate window satisfies the foreground requirement to join:
    /// - fg is the candidate itself or a window it owns (owner-chain check), OR
    /// - under an Office launch claim, fg is still the launching tab or Focus host for that view
    ///   (e.g. when Windows flashes the taskbar instead of giving a 2nd Excel workbook foreground).
    public static bool ForegroundSatisfied(
        bool isCandidateOrOwned,
        Held? held,
        string? process,
        bool isLauncherOrViewHost) =>
        isCandidateOrOwned || (held is { } h && IsOfficeLaunch(h, process) && isLauncherOrViewHost);

    static long Limit(Held h, string? process = null, string? windowClass = null)
    {
        if (h.ChainInFront) return ChainMaxMs;
        if (IsOfficeLaunch(h, process) || (!h.Broken && IsOfficeChainWindow(process, windowClass)))
            return OfficeLaunchGraceMs;
        return HeldGraceMs;
    }

    /// Whether the window showing now is noted at all: a held window is in front, or was until moments ago, and
    /// you did something moments ago (sitting in a held tab for minutes claims nothing).
    public static bool Recent(Held? held, long now, long inputAt, string? process = null, string? windowClass = null) =>
        held is { Broken: false } h && now - inputAt <= Limit(h, process, windowClass)
        && (h.LeftAt == long.MaxValue || now - h.LeftAt <= Limit(h, process, windowClass));

    /// held: the snapshot taken when the window showed. viewShowing: that view is still on screen.
    /// showingAll: "Show all windows" is on (no view is in use).
    public static Verdict Decide(Candidate c, Held? held, bool viewShowing, bool showingAll)
    {
        if (c.IsFocus) return No("Focus's own window");
        // An active-view launch of an Office document (from any held app — Outlook, Explorer, Teams, T3,
        // browsers, WebView2) beats the same-app rule so a workbook/document joins the view that opened it
        // instead of jumping to another view holding Excel/Word/PowerPoint.
        var officeLaunch = held is { } h0 && IsOfficeLaunch(h0, c.Process);
        if (c.HeldProcess && !officeLaunch) return No("same app as a held tab (it joins by the same-app rule)");
        if (held is not { } h) return No("no held tab was in front");
        if (h.Broken) return No($"another window was in front after [{h.Tab}]");
        var limit = Limit(h, c.Process);
        if (h.LeftAt != long.MaxValue && c.ShownAt - h.LeftAt > limit)
            return No($"it showed {c.ShownAt - h.LeftAt} ms after [{h.Tab}] left the front (limit {limit} ms)");
        if (c.ShownAt - c.InputAt > limit) return No($"no key press or click in the {limit} ms before it showed");
        if (showingAll) return No("Show all windows is on");
        if (!viewShowing) return No($"view \"{h.View}\" isn't on screen any more");
        if (!c.IsForeground) return No("it didn't take the foreground");
        if (c.Refusal is { } why) return No(why);
        return new Verdict(true, $"joined view \"{h.View}\": opened from held tab [{h.Tab}]");
    }

    /// Whether the same-app rule (NoteCreated / RecentFrontView) may treat Focus as still in front.
    /// When foreground moved to an outside window (leftAt != long.MaxValue), the short grace window only
    /// covers the race where the newly created candidate itself (or an Office splash/helper) beat
    /// EVENT_OBJECT_CREATE to foreground — NEVER when the user switched to the Desktop, Taskbar, Start
    /// menu, or an unattached Explorer/Outlook window and double-clicked a file there.
    public static bool SameAppFrontAllowed(
        bool focusInFront,
        long leftAt,
        long now,
        long graceMs,
        nint leftBy,
        nint candidateHwnd,
        bool leftByOfficeChain = false)
    {
        if (focusInFront) return true;
        if (now - leftAt > graceMs) return false;
        return candidateHwnd != 0 && (leftBy == candidateHwnd || leftByOfficeChain);
    }

    static Verdict No(string reason) => new(false, "not joined: " + reason);
}

/// The held tab's claim on windows other processes open, fed with window events in the order Focus sees them.
/// TView: ViewManager's Workspace (a string in the tests).
public sealed class NewWindowTracker<TView> where TView : class
{
    /// A window counts as new only if Focus saw it made this long before it showed (a window shown again, such
    /// as one given back with the grey ✕, was made long ago).
    public const long CreatedWithinMs = 5_000;
    /// A window Focus gave back, released or let you drag out never rejoins this way within this time.
    public const long GivenBackMs = 10_000;

    static readonly long MaxRetainCreatedMs = Math.Max(CreatedWithinMs, NewWindowRule.OfficeLaunchGraceMs);

    string _viewName = "", _tab = "";
    long _leftAt = long.MaxValue; // when the foreground left the held window; MaxValue while it is in front
    bool _broken;                 // since it left, a window that was already open took the front
    nint _brokenBy;               // that window, while it may still turn out to be the new one (foreground before show)
    nint _chainFg;                // the front is a window the held app caused
    bool _fromBrowser;            // the tab in front is a held browser or built-in WebView2 tab
    bool _officeLaunch;           // an explicit Office protocol or SharePoint launch was triggered
    long _officeLaunchAt;         // when that explicit launch was recorded
    long _claimGen;               // monotonic generation incremented on claim changes, clears, and breaks
    long _claimAt;                // when the current unbroken claim started (for IsNewSinceClaim)
    readonly HashSet<nint> _chain = new(); // windows the held app caused: candidates and splash screens
    readonly Dictionary<nint, long> _officeChain = new(); // Office/helper/splash windows seen in the active chain
    readonly Dictionary<nint, long> _created = new(), _givenBack = new();

    /// The held tab's view, once a held window has been in front.
    public TView? View { get; private set; }

    /// Monotonic generation of the active claim (changes on new claim, clear, or outside break).
    public long ClaimGeneration => _claimGen;

    bool OfficeLaunchActive(long now) => _officeLaunch && now - _officeLaunchAt <= NewWindowRule.OfficeLaunchGraceMs;

    /// True when an outside window (or a refused window with _brokenBy == 0) broke the active claim.
    public bool IsBrokenByOther(nint hwnd) => _broken && (hwnd == 0 || _brokenBy != hwnd);

    /// True while an explicit Office protocol or SharePoint launch (ClaimLaunch with officeLaunch: true)
    /// is still active on an unbroken claim.
    public bool HasExplicitOfficeLaunch(long now) =>
        View != null && !_broken && OfficeLaunchActive(now);

    /// True while any unbroken held-tab claim (or an explicit Office protocol launch) can claim a new Office
    /// document window. When hwnd is given, a break caused by hwnd itself taking foreground before its show
    /// does not invalidate the claim.
    public bool HasOfficeLaunchClaim(long now, nint hwnd = 0) =>
        View != null && (!_broken || (hwnd != 0 && hwnd == _brokenBy))
        && (OfficeLaunchActive(now)
            || _leftAt == long.MaxValue
            || now - _leftAt <= NewWindowRule.OfficeLaunchGraceMs);

    /// True when an unbroken claim has actual Office launch evidence: an active explicit OfficeLaunch claim,
    /// or an Office/helper/splash window recorded in the current chain within OfficeLaunchGraceMs (optionally
    /// filtered by include, e.g. excluding windows already attached to a view).
    public bool HasActiveOfficeLaunchEvidence(long now, Func<nint, bool>? include = null)
    {
        if (!HasOfficeLaunchClaim(now)) return false;
        if (OfficeLaunchActive(now)) return true;
        foreach (var (hwnd, at) in _officeChain)
            if (now - at <= NewWindowRule.OfficeLaunchGraceMs && (include == null || include(hwnd)))
                return true;
        return false;
    }

    /// Longest window creation age worth checking before the process name is read.
    public long MaxCreatedAgeMs(long now, nint hwnd = 0) =>
        HasOfficeLaunchClaim(now, hwnd) ? NewWindowRule.OfficeLaunchGraceMs : CreatedWithinMs;

    static long CreatedLimit(string? process, string? windowClass = null) =>
        NewWindowRule.IsOfficeProcess(process) || NewWindowRule.IsOfficeChainWindow(process, windowClass)
            ? NewWindowRule.OfficeLaunchGraceMs
            : CreatedWithinMs;

    /// A built-in WebView2 tab explicitly triggered an external/Office launch (e.g. ms-excel: or SharePoint link):
    /// arms the tracker for that view so the launched desktop app joins it even though Focus's host window is in front.
    public void ClaimLaunch(TView view, string name, string tab, long now, bool officeLaunch)
    {
        var changed = _broken || View == null || !ReferenceEquals(View, view);
        View = view;
        _viewName = name;
        _tab = tab;
        _leftAt = long.MaxValue;
        _broken = false;
        _brokenBy = _chainFg = 0;
        if (changed) { _claimAt = now; _claimGen++; }
        _chain.Clear();
        _officeChain.Clear();
        _fromBrowser = true;
        if (officeLaunch)
        {
            _officeLaunch = true;
            _officeLaunchAt = now;
        }
        else if (!OfficeLaunchActive(now))
        {
            _officeLaunch = false;
        }
    }

    /// Clears any active held-tab or Office launch claim (e.g. when the user explicitly closes a tab or an
    /// Office app crashes) while preserving _created/_givenBack history.
    public void ClearClaim()
    {
        View = null;
        _viewName = "";
        _tab = "";
        _leftAt = long.MaxValue;
        _broken = false;
        _brokenBy = 0;
        _chainFg = 0;
        _fromBrowser = false;
        _officeLaunch = false;
        _officeLaunchAt = 0;
        _claimGen++;
        _chain.Clear();
        _officeChain.Clear();
    }

    /// EVENT_SYSTEM_FOREGROUND. held: fg is (or is owned by) a held window whose view is on screen (or an active
    /// built-in WebView2 tab). focusHost: fg is Focus's own view window (its strip, the sidebar), which opens no
    /// windows of other apps: it neither keeps nor breaks the claim. officeTransientOrApp: fg is an Office process
    /// or Office/helper transient dialog while an active claim exists on a showing view, so it does not break the claim.
    public void Foreground(
        nint fg,
        (TView View, string Name, string Tab)? held,
        bool focusHost,
        long now,
        bool fromBrowser = false,
        bool officeTransientOrApp = false)
    {
        if (held is { } h)
        {
            var same = ReferenceEquals(View, h.View) && _tab == h.Tab && !_broken && _leftAt == long.MaxValue;
            var wasBroken = _broken || View == null || !ReferenceEquals(View, h.View);
            (View, _viewName, _tab) = h;
            _leftAt = long.MaxValue; _broken = false; _brokenBy = _chainFg = 0; _chain.Clear(); _officeChain.Clear();
            _fromBrowser = fromBrowser;
            if (wasBroken) { _claimAt = now; _claimGen++; }
            if (!same || !OfficeLaunchActive(now)) _officeLaunch = false;
            return;
        }
        if (View == null) return;
        if (_leftAt == long.MaxValue && !(focusHost && OfficeLaunchActive(now))) _leftAt = now;
        if (officeTransientOrApp && !_broken && HasOfficeLaunchClaim(now))
        {
            _chain.Add(fg);
            _officeChain[fg] = now;
            _chainFg = fg;
            return;
        }
        _chainFg = _chain.Contains(fg) ? fg : 0;
        if (_chainFg == 0 && !focusHost && !_broken) { _broken = true; _brokenBy = fg; _claimGen++; }
    }

    /// EVENT_OBJECT_CREATE of a top-level window. Never records a window created while the claim is already
    /// broken by another outside window (so returning to Focus while an outside Excel loads won't claim it).
    public void Created(nint hwnd, long now)
    {
        if (View == null) return;
        if (_broken && _brokenBy != hwnd) { _created.Remove(hwnd); return; }
        Prune(_created, now - MaxRetainCreatedMs);
        _created[hwnd] = now;
    }

    /// Focus gave the window back (grey ✕, drag out, a release): it shows again, but it isn't new and no
    /// longer carries any active claim onward.
    public void GivenBack(nint hwnd, long now)
    {
        Prune(_givenBack, now - GivenBackMs);
        _givenBack[hwnd] = now;
        _chain.Remove(hwnd);
        _officeChain.Remove(hwnd);
        if (_chainFg == hwnd) { _chainFg = 0; _broken = true; _brokenBy = 0; _claimGen++; }
    }

    public void Destroyed(nint hwnd) { _created.Remove(hwnd); _givenBack.Remove(hwnd); _chain.Remove(hwnd); _officeChain.Remove(hwnd); }

    /// Cheap check before the filters: Focus saw it made moments ago, and it isn't one Focus just gave back.
    public bool IsNew(nint hwnd, long now, long maxAgeMs = CreatedWithinMs) =>
        _created.TryGetValue(hwnd, out var made) && now - made <= maxAgeMs
        && !(_givenBack.TryGetValue(hwnd, out var gave) && now - gave <= GivenBackMs);

    /// Like IsNew, but also requires hwnd to have been created since the current claim began (with a small
    /// 500 ms race slack) so an outside Office window created before returning to Focus never keeps the claim alive.
    public bool IsNewSinceClaim(nint hwnd, long now, long maxAgeMs = CreatedWithinMs) =>
        _created.TryGetValue(hwnd, out var made) && now - made <= maxAgeMs && made >= _claimAt - 500
        && !(_givenBack.TryGetValue(hwnd, out var gave) && now - gave <= GivenBackMs);

    /// EVENT_OBJECT_SHOW of a window of another process that passed the filters. Returns the claim to decide it
    /// by, or null when it isn't a candidate. splash: a tool window of a process that just started, or an Office
    /// splash/dialog/helper window: it carries the claim on to the document after it, but never joins itself.
    public NewWindowRule.Held? Shown(
        nint hwnd, nint fg, long now, long inputAt, bool splash,
        string? process = null, string? windowClass = null)
    {
        if (View == null || !IsNewSinceClaim(hwnd, now, CreatedLimit(process, windowClass))) return null;
        var snap = new NewWindowRule.Held(_viewName, _tab, _leftAt, _broken, _chainFg != 0 && _chainFg == fg,
            OfficeLaunchActive(now), _fromBrowser);
        // Its foreground came first and seemed to break the claim: it is the new window, not one already open.
        var cameFirst = _broken && hwnd == _brokenBy && hwnd == fg;
        if (cameFirst) snap = snap with { Broken = false, ChainInFront = true };
        if (!NewWindowRule.Recent(snap, now, inputAt, process, windowClass)) return null;
        _chain.Add(hwnd);
        if (NewWindowRule.IsOfficeProcess(process) || NewWindowRule.IsOfficeChainWindow(process, windowClass))
            _officeChain[hwnd] = now;
        if (cameFirst) { _broken = false; _brokenBy = 0; _chainFg = hwnd; }
        return splash ? null : snap;
    }

    /// A candidate that didn't join (an ignored app, a dialog): it no longer carries the claim on, and if it is in
    /// front, a window the user didn't open from the held tab is. Office splash/dialog/helper windows pass
    /// officeTransient: true so rejecting them never breaks the active claim.
    public void Refused(nint hwnd, bool officeTransient = false)
    {
        if (officeTransient) return;
        _officeChain.Remove(hwnd);
        if (!_chain.Remove(hwnd) || _chainFg != hwnd) return;
        _chainFg = 0; _broken = true; _brokenBy = 0; _claimGen++;
    }

    static void Prune(Dictionary<nint, long> d, long before)
    {
        if (d.Count <= 32) return;
        foreach (var k in d.Where(e => e.Value < before).Select(e => e.Key).ToList()) d.Remove(k);
    }
}
