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
    /// SharePoint → Office (Excel, Word, PowerPoint) launches routinely take 4–12 s (protocol confirmation,
    /// auth, workbook download): keep an explicit Office/SharePoint or browser→Office claim open this long.
    public const long OfficeLaunchGraceMs = 15_000;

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

    /// True when an Office document app is appearing after a browser/WebView2 interaction or explicit Office protocol launch.
    public static bool IsOfficeLaunch(Held h, string? process) =>
        IsOfficeProcess(process) && (h.OfficeLaunch || h.FromBrowser);

    static long Limit(Held h, string? process = null)
    {
        if (h.ChainInFront) return ChainMaxMs;
        if (IsOfficeLaunch(h, process)) return OfficeLaunchGraceMs;
        return HeldGraceMs;
    }

    /// Whether the window showing now is noted at all: a held window is in front, or was until moments ago, and
    /// you did something moments ago (sitting in a held tab for minutes claims nothing).
    public static bool Recent(Held? held, long now, long inputAt, string? process = null) =>
        held is { Broken: false } h && now - inputAt <= Limit(h, process)
        && (h.LeftAt == long.MaxValue || now - h.LeftAt <= Limit(h, process));

    /// held: the snapshot taken when the window showed. viewShowing: that view is still on screen.
    /// showingAll: "Show all windows" is on (no view is in use).
    public static Verdict Decide(Candidate c, Held? held, bool viewShowing, bool showingAll)
    {
        if (c.IsFocus) return No("Focus's own window");
        // An active-view browser/WebView2 launch of an Office document beats the same-app rule so a SharePoint
        // workbook joins the view that opened it instead of jumping to another view holding Excel/Word/PowerPoint.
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
    readonly HashSet<nint> _chain = new(); // windows the held app caused: candidates and splash screens
    readonly Dictionary<nint, long> _created = new(), _givenBack = new();

    /// The held tab's view, once a held window has been in front.
    public TView? View { get; private set; }

    bool OfficeLaunchActive(long now) => _officeLaunch && now - _officeLaunchAt <= NewWindowRule.OfficeLaunchGraceMs;

    /// True while the active view's browser/WebView2 tab (or an explicit Office protocol launch) can claim a new
    /// Office document window. When hwnd is given, a break caused by hwnd itself taking foreground before its show
    /// does not invalidate the claim.
    public bool HasOfficeLaunchClaim(long now, nint hwnd = 0) =>
        View != null && (!_broken || (hwnd != 0 && hwnd == _brokenBy))
        && (OfficeLaunchActive(now)
            || (_fromBrowser && (_leftAt == long.MaxValue || now - _leftAt <= NewWindowRule.OfficeLaunchGraceMs)));

    /// Longest window creation age worth checking before the process name is read.
    public long MaxCreatedAgeMs(long now, nint hwnd = 0) =>
        HasOfficeLaunchClaim(now, hwnd) ? NewWindowRule.OfficeLaunchGraceMs : CreatedWithinMs;

    long CreatedLimit(string? process, long now) =>
        NewWindowRule.IsOfficeProcess(process) && (OfficeLaunchActive(now) || _fromBrowser)
            ? NewWindowRule.OfficeLaunchGraceMs
            : CreatedWithinMs;

    /// A built-in WebView2 tab explicitly triggered an external/Office launch (e.g. ms-excel: or SharePoint link):
    /// arms the tracker for that view so the launched desktop app joins it even though Focus's host window is in front.
    public void ClaimLaunch(TView view, string name, string tab, long now, bool officeLaunch)
    {
        View = view;
        _viewName = name;
        _tab = tab;
        _leftAt = long.MaxValue;
        _broken = false;
        _brokenBy = _chainFg = 0;
        _chain.Clear();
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

    /// EVENT_SYSTEM_FOREGROUND. held: fg is (or is owned by) a held window whose view is on screen (or an active
    /// built-in WebView2 tab). focusHost: fg is Focus's own view window (its strip, the sidebar), which opens no
    /// windows of other apps: it neither keeps nor breaks the claim.
    public void Foreground(nint fg, (TView View, string Name, string Tab)? held, bool focusHost, long now, bool fromBrowser = false)
    {
        if (held is { } h)
        {
            var same = ReferenceEquals(View, h.View) && _tab == h.Tab;
            (View, _viewName, _tab) = h;
            _leftAt = long.MaxValue; _broken = false; _brokenBy = _chainFg = 0; _chain.Clear();
            _fromBrowser = fromBrowser;
            if (!same || !OfficeLaunchActive(now)) _officeLaunch = false;
            return;
        }
        if (View == null) return;
        if (_leftAt == long.MaxValue && !(focusHost && OfficeLaunchActive(now))) _leftAt = now;
        _chainFg = _chain.Contains(fg) ? fg : 0;
        if (_chainFg == 0 && !focusHost && !_broken) { _broken = true; _brokenBy = fg; }
    }

    /// EVENT_OBJECT_CREATE of a top-level window.
    public void Created(nint hwnd, long now)
    {
        if (View == null) return;
        Prune(_created, now - MaxRetainCreatedMs);
        _created[hwnd] = now;
    }

    /// Focus gave the window back (grey ✕, drag out, a release): it shows again, but it isn't new.
    public void GivenBack(nint hwnd, long now)
    {
        Prune(_givenBack, now - GivenBackMs);
        _givenBack[hwnd] = now;
    }

    public void Destroyed(nint hwnd) { _created.Remove(hwnd); _givenBack.Remove(hwnd); _chain.Remove(hwnd); }

    /// Cheap check before the filters: Focus saw it made moments ago, and it isn't one Focus just gave back.
    public bool IsNew(nint hwnd, long now, long maxAgeMs = CreatedWithinMs) =>
        _created.TryGetValue(hwnd, out var made) && now - made <= maxAgeMs
        && !(_givenBack.TryGetValue(hwnd, out var gave) && now - gave <= GivenBackMs);

    /// EVENT_OBJECT_SHOW of a window of another process that passed the filters. Returns the claim to decide it
    /// by, or null when it isn't a candidate. splash: a tool window of a process that just started (a splash
    /// screen): it carries the claim on to the document after it, but never joins itself.
    public NewWindowRule.Held? Shown(nint hwnd, nint fg, long now, long inputAt, bool splash, string? process = null)
    {
        if (View == null || !IsNew(hwnd, now, CreatedLimit(process, now))) return null;
        var snap = new NewWindowRule.Held(_viewName, _tab, _leftAt, _broken, _chainFg != 0 && _chainFg == fg,
            OfficeLaunchActive(now), _fromBrowser);
        // Its foreground came first and seemed to break the claim: it is the new window, not one already open.
        var cameFirst = _broken && hwnd == _brokenBy && hwnd == fg;
        if (cameFirst) snap = snap with { Broken = false, ChainInFront = true };
        if (!NewWindowRule.Recent(snap, now, inputAt, process)) return null;
        _chain.Add(hwnd);
        if (cameFirst) { _broken = false; _brokenBy = 0; _chainFg = hwnd; }
        return splash ? null : snap;
    }

    /// A candidate that didn't join (an ignored app, a dialog): it no longer carries the claim on, and if it is in
    /// front, a window the user didn't open from the held tab is.
    public void Refused(nint hwnd)
    {
        if (!_chain.Remove(hwnd) || _chainFg != hwnd) return;
        _chainFg = 0; _broken = true; _brokenBy = 0;
    }

    static void Prune(Dictionary<nint, long> d, long before)
    {
        if (d.Count <= 32) return;
        foreach (var k in d.Where(e => e.Value < before).Select(e => e.Key).ToList()) d.Remove(k);
    }
}
