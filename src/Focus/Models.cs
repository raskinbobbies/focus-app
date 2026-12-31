using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using FocusApp.Tasks;
using Microsoft.Web.WebView2.Wpf;

namespace FocusApp;

public abstract class TabBase : INotifyPropertyChanged
{
    /// Stable in-memory identity for cross-view tab navigation history.
    public Guid TabId { get; internal set; } = Guid.NewGuid();
    string _title = "New tab";
    public string Title { get => _title; set { if (_title == value) return; _title = value; OnChanged(); OnChanged(nameof(Tip)); } }
    bool _helperStopped;
    /// An admin window whose helper died while Focus still owns it: it can't be laid out, moved or given
    /// back until Restart helper re-adopts it. The tab shows dimmed, and its tooltip says so.
    public bool HelperStopped { get => _helperStopped; set { if (_helperStopped == value) return; _helperStopped = value; OnChanged(); OnChanged(nameof(Tip)); } }
    public string Tip => _helperStopped ? $"{_title}\nAdmin helper stopped: click the tab to restart it."
        : _poppedOut && IsEmail ? $"{_title}\n{(PopHidden ? "Hidden popup: click to show" : "Floating popup: click to hide")}"
        : _poppedOut ? $"{_title}\n{(PopHidden ? "Popped out (hidden): click to show" : "Popped out: click to bring it to the front")}" : _title;
    bool _poppedOut;
    /// An app window popped out of the content area into its own window that stays in the view (Decision 19):
    /// a normal app window (title bar, frame, no crop), still owned by the view window, so it hides, minimises
    /// and is given back with the view. Its tab brings it to the front instead of showing it in the content
    /// area. Only WindowTab sets it.
    public bool PoppedOut { get => _poppedOut; set { if (_poppedOut == value) return; _poppedOut = value; OnChanged(); OnChanged(nameof(Tip)); } }
    /// A popped-out window tucked away (hidden) by the user for this session; only WindowTab sets it.
    public virtual bool PopHidden { get => false; set { } }
    ImageSource? _icon;
    /// App icon or favicon; null shows the fallback glyph.
    public ImageSource? Icon { get => _icon; set { if (_icon == value) return; _icon = value; OnChanged(); } }
    public abstract string FallbackGlyph { get; }
    public abstract TabGroup Group { get; }
    /// Whether this tab is an Outlook email item window or closed email tab.
    public virtual bool IsEmail => false;
    /// App windows get two buttons: give back (Remove) and a ✕ that closes the window itself.
    public virtual bool CanCloseWindow => false;
    /// A workbook or email from before a restart, not open yet (ClosedTab): shown greyed.
    public virtual bool IsClosed => false;
    public abstract string RemoveTip { get; }
    TabArea _area = Settings.Current.NewTabArea;
    /// Which tab area of the view shows it (Decision 1, 2026-11-27). A new tab goes where the settings
    /// page says; saved with the view.
    public TabArea Area { get => _area; set { if (_area == value) return; _area = value; OnChanged(); } }
    /// The split pane that holds it (fractal). Guid.Empty, or a pane the view no longer has, means the first pane.
    /// Saved with the view only while it has two or more panes.
    public Guid PaneId { get => _pane; set { if (_pane == value) return; _pane = value; OnChanged(); } }
    Guid _pane;
    bool _picked;
    /// In its view window's multi-select (Ctrl/Shift+click, ViewWindow.SelectedTabs). Not saved; never
    /// means shown: only the active tab is shown.
    public bool IsPicked { get => _picked; set { if (_picked == value) return; _picked = value; OnChanged(); } }
    bool _globalPin;
    /// Pinned to the compact quick-jump strip across all views (max GlobalPinRules.MaxPins). Saved with the view.
    public bool GlobalPin { get => _globalPin; set { if (_globalPin == value) return; _globalPin = value; OnChanged(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// A web page hosted inside Focus. The WebView2 control is created on first view,
/// so tabs that are never opened cost nothing.
public sealed class WebTab : TabBase
{
    public string Url { get; set; }
    public WebView2? View { get; set; }
    /// The view window the page is in (or will go to, while it initialises in the WebKeeper). The page's
    /// events go through it, so they still reach the right window after the page moves.
    public ViewWindow? HostWindow { get; set; }
    /// Bumped each time the page is shown, so a suspend that finishes late can tell it was overtaken.
    public int ShowGeneration { get; set; }
    /// Environment.TickCount64 when its page's renderer last crashed and was reloaded (0: never).
    public long LastCrashAt { get; set; }
    public override string FallbackGlyph => "\uE774"; // globe
    public override TabGroup Group => TabGroup.Web;
    public override string RemoveTip => CloseNames.CloseTab;
    public WebTab(string url) { Url = url; Title = url; }
}

/// Another app's top-level window (Excel workbook, Outlook email, ...), shown over
/// Focus's content area while its tab is active and hidden otherwise.
public sealed class WindowTab : TabBase
{
    public IntPtr Hwnd { get; }
    public string Process { get; }
    /// The exe file name verbatim ("MapleStory.exe"), read at attach with Process; null when it couldn't be read.
    /// What the Hands off list matches on: OverviewRules.Preview takes this, never Process (no ".exe", "?").
    public string? ExeFile { get; }
    /// Park (Decision 17) asked it to close: saved as a parked closed tab, so a quit or crash before it is
    /// gone still leaves its greyed tab.
    public bool ParkClosing { get; set; }
    /// While ParkClosing, an email's closed tab, with the ids Outlook checked: what's saved, whatever this
    /// tab's own ids become.
    public ClosedTab? ParkMail { get; set; }
    /// How to give the window back (owner, placement) and how to recognise it later.
    public AttachedWindow Saved { get; }
    public override string FallbackGlyph => IsEmail ? "\uE715" : "\uE737"; // mail / Multitask: E8A7 means popped out
    public override TabGroup Group { get; }
    public override bool IsEmail { get; }
    public override bool CanCloseWindow => true;
    public override string RemoveTip => CloseNames.GiveBack + " (the window stays open)";
    /// For an Outlook email window: the item it shows, once Focus has asked Outlook (4a). Null for
    /// other windows, unsent compose windows, or while Outlook isn't connected.
    public string? MailEntryId { get; set; }
    public string? MailStoreId { get; set; }
    public Outlook.MailIds MailIds => new(MailEntryId, MailStoreId);
    /// For an Excel workbook or Word document window: its file (OfficeDocs), so it can reopen after a
    /// restart (build plan 5). Null for other windows and never-saved files.
    public string? FilePath { get; set; }
    /// Saved for app windows, so the window can be found again after a restart (ClosedTab.IsApp).
    public string WindowClass { get; }
    public string? ExePath => _exe ??= TabNative.ExePath(Hwnd);
    string? _exe;

    /// viaHelper: an admin window the admin helper adopted for host (it set the owner): every later write
    /// goes through it (WindowOps).
    public WindowTab(IntPtr hwnd, IntPtr host, bool viaHelper = false)
    {
        Hwnd = hwnd;
        // One process-list read gives both names: the Hands off gate (OverviewRules.Preview) needs the file name.
        ExeFile = Native.GetExeFile(hwnd);
        Process = Native.ProcessNameOf(ExeFile);
        WindowClass = Native.GetClass(hwnd);
        Title = Native.GetTitle(hwnd);
        Icon = TabNative.WindowIcon(hwnd);
        Group = TabNative.GroupFor(Process);
        IsEmail = TabNative.IsOutlookEmail(hwnd, Process, Title);
        // The last run's records, if read only now, are dealt with first: a window it left hidden or cropped
        // is given back before its placement and region are captured here.
        WindowGuard.TryReadLate();
        // GetWindowPlacement, not GetWindowRect: a minimized window's rect is about -32000,-32000,
        // and the placement also remembers whether it was maximized.
        Saved = AttachedWindow.Capture(hwnd, host);
        Saved.ViaHelper = viaHelper;
        // Recorded before we change anything, so a crash can always undo it. Not on disk: nothing is changed and
        // Attach refuses the window (NotGuarded).
        if (!WindowGuard.Add(Saved, mustSave: true)) { NotGuarded = true; return; }
        // Add can wait (the late read, a second save try): the window may have closed meanwhile and its HWND gone
        // to another app's window. Never own that one: its record (the old pid) couldn't give it back.
        if (!viaHelper && !Saved.StillSameWindow())
        {
            WindowGuard.Remove(Saved);
            Vanished = true;
            return;
        }
        // Switching tabs hides one window and shows another: without this Windows fades/zooms each one.
        // Turned back on when given back (AttachedWindow.Release, which a crash runs too).
        var hr = viaHelper ? 0 : Native.SetTransitionsDisabled(hwnd, true); // UIPI blocks it for an admin window
        if (hr != 0 && !_transitionsLogged)
        {
            _transitionsLogged = true;
            Store.Log($"transitions not disabled [{Process}]: 0x{hr:X8}");
        }
        // Making Focus the owner keeps the window above Focus when Focus is clicked,
        // and Windows hides it along with Focus when Focus is minimised.
        if (!viaHelper) Native.SetWindowLongPtr(hwnd, Native.GWLP_HWNDPARENT, host);
        // A crash handler may have started meanwhile: don't leave the window owned by a dying Focus.
        // Full fence so this read can't move before the owner write (the handler sets the flag, fences,
        // then releases the snapshot, so one of the two sides always sees the other).
        Interlocked.MemoryBarrier();
        if (WindowGuard.Releasing) Saved.Release();
    }
    static bool _transitionsLogged;
    /// Its guard record couldn't be saved, so the window was left untouched (not owned, transitions on):
    /// Attach drops this tab.
    public bool NotGuarded { get; }
    /// The window closed (or its HWND is another window now) while its guard record was being saved: nothing
    /// was changed and Attach drops this tab.
    public bool Vanished { get; }

    /// The tab moved to another view: record the new host first, then make it the owner, so a crash
    /// restore always recognises the window.
    public void Rehost(IntPtr host)
    {
        if (GivenBack) return;
        WindowGuard.UpdateHost(Hwnd, host);
        WindowOps.SetOwner(Saved, host);
        // A crash give-back on another thread may have let it go between the check and the owner write:
        // give the owner back again (fenced as in the constructor).
        Interlocked.MemoryBarrier();
        if (WindowGuard.Releasing && Saved.Given) Saved.GiveBackAgain();
    }

    /// Where it was last as a popped-out window (outer rect, physical pixels): it goes back there when popped
    /// out again, or after a restart. Saved with the view.
    public PixelRect? PopRect { get; set; }

    /// Focus showed it as a popped-out window and hasn't hidden it since: where it is now is the user's place
    /// for it, not where Show all windows put it (its original place).
    public bool PopShown { get; set; }

    bool _popHidden;
    /// Tucked away (hidden) by the user while popped out (in-memory per session): stays hidden on view switch
    /// and restore until exposed again. Still owned by the view and given back cleanly on close, Quit, or crash.
    public override bool PopHidden
    {
        get => _popHidden;
        set { if (_popHidden == value) return; _popHidden = value; OnChanged(); OnChanged(nameof(Tip)); }
    }

    /// Popped out and showing as a normal window: remember where it is now. Returns the remembered place.
    public PixelRect? RememberPop()
    {
        if (PoppedOut && PopShown && !GivenBack && Native.IsWindowVisible(Hwnd) && !Native.IsIconic(Hwnd) && !Native.IsZoomed(Hwnd)
            && Native.GetWindowRect(Hwnd, out var r) && PopOutRule.Usable((r.Left, r.Top, r.Width, r.Height)))
            PopRect = new PixelRect(r.Left, r.Top, r.Width, r.Height);
        return PopRect;
    }

    /// The last title-bar measurement (Decision 12) and the DPI it was taken at; measured again when
    /// the tab is shown or the window's DPI changes.
    public TitleBars.Crop? Crop { get; set; }
    public uint CropDpi { get; set; }
    /// Crop holds a measurement for CropDpi (null there means this window can't be cropped).
    public bool CropMeasured { get; set; }
    /// The crop didn't take (no region after SetWindowRgn, or the DWM frame still drawn: TitleBars.CropFailure):
    /// it keeps its title bar for as long as it's a tab.
    public bool CropShowsThrough { get; set; }
    /// The last overflow cut (PanePlacement.OverflowCut): the plain crop and body it was made for, and the cut. The
    /// next layout with the same crop and body asks for the cut straight away, so it doesn't set the plain crop and
    /// cut again at every layout. Null: none (it fit, or it was laid out with its title bar). In memory only.
    public (CropRules.Box Plain, PxRect Body, CropRules.Box Cut)? OverflowCut { get; set; }
    /// TopCut.RegionHides as read at this window's last layout (ViewWindow.RegionHidesFor); always false (held windows
    /// are placed strictly inside their pane body without cropping above it).
    public bool RegionHides { get; set; }
    /// The extended style and TopCut.ShapesItself last written to debug.log for this window (TopCut.StylesLine);
    /// goes with the tab.
    public (long Ex, bool Shapes)? StylesLogged { get; set; }
    /// The last one-pane layout line's key (PanePlacement.OnePaneKey): written again only when it changes.
    public string? OnePaneLogged { get; set; }

    public void RefreshTitle()
    {
        var t = Native.GetTitle(Hwnd);
        if (t.Length > 0) Title = t;
    }

    /// Given back already, by this tab or by something else (a crash give-back running on another thread,
    /// a view delete's Release of its record): never hidden or re-owned again. Both flags are volatile.
    public bool GivenBack => _released || Saved.Given || WindowGuard.Releasing;

    /// Only if HideRule's checks pass, so never assume it's hidden afterwards.
    /// How it ended (HideRule): only Hidden hid it.
    public HideEnd Hide()
    {
        PopShown = false;
        var end = WindowOps.Hide(Saved, () => GivenBack);
        // Only a hide HideRule made goes in the glitch ring and flicker watch (review-265 N3).
        if (GlitchRules.RecordsHide(end)) Glitch.Act(this, "hide");
        return end;
    }

    bool _released;
    /// Given back (closed tab, quit, or logoff). A released tab is never reused; re-attaching makes a new one.
    public bool Released => _released;

    /// Give the window back exactly as we found it.

    /// Idempotent: a second call (e.g. OnClosed after OnClosing) does nothing.
    /// dropAt: dragged out of Focus and let go there (AttachedWindow.Release).
    /// An admin window with no helper to give it back stays held (Released false): the caller keeps the tab.
    public void Release(Native.POINT? dropAt = null)
    {
        if (_released) return;
        Efficiency.InUse(Saved.Pid, "given back"); // before it shows on the desktop
        if (!Saved.Release(dropAt)) return;
        _released = true;
        // Only once given back: if Release threw, the crash path still retries it. This record only: a
        // newer attach of the same window keeps its own, so a restore after a crash still finds it.
        WindowGuard.Remove(Saved);
    }
}

public sealed class Workspace : INotifyPropertyChanged
{
    string _name;
    public string Name { get => _name; set { if (_name == value) return; _name = value; NamedFromTask = false; OnChanged(); } }
    string? _colour;
    /// One of ViewColours.Palette (hex); null only until the view is loaded or saved.
    public string? Colour { get => _colour; set { if (_colour == value) return; _colour = value; OnChanged(); } }
    /// Stable key for per-view UI state (names aren't unique). Saved with the view.
    public Guid Id { get; set; } = Guid.NewGuid();
    /// Only for a popped-out view: whether its own window is open (shown or minimized, not closed
    /// with ✕); saved for Decision 10. Views in the shared main window ignore it. Setting it clears
    /// ReopenAtStart: an open, pop-in or single ✕ replaces a close-all's "reopen at start".
    public bool IsOpen { get => _isOpen; set { _isOpen = value; ReopenAtStart = false; } }
    bool _isOpen;
    /// Only for a popped-out view: closed this session by a close-all (several Focus windows ✕-hidden
    /// together, e.g. the taskbar's "Close all windows"), so it's hidden now but saved as open and
    /// reopens at the next start (Decision 10). In memory; only the saved IsOpen reflects it.
    public bool ReopenAtStart { get; set; }
    bool _poppedOut;
    /// The view has its own window instead of sharing the main one (Decision 6). Saved; default false.
    public bool PoppedOut { get => _poppedOut; set { if (_poppedOut == value) return; _poppedOut = value; OnChanged(); } }
    /// Where the view's own window was (popped out), so it reopens there. Null: let the window pick.
    public ViewPlacement? Placement { get; set; }
    /// Show the title bars of this view's app windows. Kept for workspaces.json backwards compatibility; held windows
    /// are always placed strictly inside their pane body with their own title bars.
    public bool ShowTitleBars { get; set; } = true;
    bool _parked;
    /// Put to sleep (Decision 17): not on screen, its saved files, emails and pages closed, the rest held and
    /// throttled. Opening it resumes it. Saved with the view, so it stays parked across a restart.
    public bool Parked { get => _parked; set { if (_parked == value) return; _parked = value; OnChanged(); } }
    /// Sidebar groups this view has collapsed (in memory).
    public HashSet<TabGroup> CollapsedGroups { get; } = new();
    /// Task ids linked to this view (Focus + Task step 1; lowercase 32-hex). Saved with the view.
    public List<string> LinkedTasks { get; } = new();
    /// True while the view still carries its task-derived name; cleared on rename. Its Outlook category
    /// uses a neutral name until the user renames the view (TaskLinks.CategoryNameOf). Saved with the view.
    public bool NamedFromTask { get; set; }
    /// The view's split panes (fractal): one pane until a split is made. Always repaired (SplitSave.Load).
    public SplitNode Layout { get; set; } = new Pane(Guid.NewGuid());
    /// The pane last used; Guid.Empty, or a pane not in Layout, means the first pane.
    public Guid FocusedPane { get; set; }
    public ObservableCollection<TabBase> Tabs { get; } = new();
    /// The tab to show when the view is shown again. Never a tab that has left the view: a removal
    /// clears it (a Replace doesn't, so the logoff re-attach can carry it over to the fresh tab).
    /// Raises PropertyChanged on every assignment, the same tab again too (the view overlay's apps half follows
    /// it, and a tab clicked again ends what the overlay's wheel had picked).
    public TabBase? ActiveTab { get => _activeTab; set { _activeTab = value; OnChanged(); } }
    TabBase? _activeTab;
    /// The shown tab of each pane other than the focused one (fractal; ShownRules). The focused pane's entry is
    /// ignored: it shows ActiveTab. Never a tab that has left the view, as ActiveTab. In memory only.
    public Dictionary<Guid, TabBase> PaneShown { get; } = new();

    /// Tab counts for binding: app/email windows, web pages, both together, and emails.
    public int WindowCount => Tabs.Count(t => t is not WebTab); // closed workbooks and emails too
    public int WebCount => Tabs.Count(t => t is WebTab);
    public int TabCount => WindowCount + WebCount;
    public int EmailCount => Tabs.Count(t => t.IsEmail);

    public Workspace(string name)
    {
        _name = name;
        // IsEmail is fixed when a tab is made, so the counts only change when the list does.
        Tabs.CollectionChanged += (_, e) =>
        {
            if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset
                && ActiveTab != null && !Tabs.Contains(ActiveTab)) ActiveTab = null;
            if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset)
                ShownRules.Forget(PaneShown, Tabs.Contains);
            // A fresh tab taking another's place (re-attached, reopened) stays in that tab's area.
            if (e is { Action: NotifyCollectionChangedAction.Replace, OldItems: [TabBase old], NewItems: [TabBase fresh] })
            {
                fresh.TabId = old.TabId;
                fresh.GlobalPin |= old.GlobalPin;
                fresh.Area = old.Area;
                fresh.PaneId = old.PaneId;
            }
            OnChanged(nameof(WindowCount));
            OnChanged(nameof(WebCount));
            OnChanged(nameof(TabCount));
            OnChanged(nameof(EmailCount));
        };
    }

    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// A view window's saved position, in physical screen pixels (what GetWindowPlacement and
/// GetMonitorInfo use). Every part is optional: a missing part is left to the window.
public sealed record ViewPlacement
{
    /// The restored (not maximized) bounds.
    public PixelRect? Bounds { get; init; }
    public bool Maximized { get; init; }
    /// The monitor it was on: device name (e.g. \\.\DISPLAY2) and that monitor's bounds,
    /// so a reopen can tell whether the screen is still there (Decision 10).
    public string? MonitorDevice { get; init; }
    public PixelRect? MonitorBounds { get; init; }

    /// Drops parts that can't be used (zero or negative sizes); null when nothing is left.
    public ViewPlacement? Validated()
    {
        var v = this with
        {
            Bounds = Bounds is { IsEmpty: false } ? Bounds : null,
            MonitorBounds = MonitorBounds is { IsEmpty: false } ? MonitorBounds : null,
            MonitorDevice = string.IsNullOrWhiteSpace(MonitorDevice) ? null : MonitorDevice,
        };
        return v.Bounds == null && !v.Maximized && v.MonitorDevice == null && v.MonitorBounds == null ? null : v;
    }
}

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// The fixed view colours, all in one place. Each has at least 4.5:1 contrast with white text
/// (WCAG AA); the name is there so the UI never has to rely on colour alone.
public static class ViewColours
{
    public static readonly IReadOnlyList<(string Name, string Hex)> Palette =
    [
        ("Blue", "#2563EB"),
        ("Green", "#15803D"),
        ("Purple", "#7C3AED"),
        ("Orange", "#C2410C"),
        ("Teal", "#0F766E"),
        ("Pink", "#BE185D"),
        ("Red", "#B91C1C"),
        ("Slate", "#475569"),
    ];

    /// The palette's own spelling of hex, or null if it isn't a palette colour.
    public static string? Normalize(string? hex) =>
        Palette.Select(c => c.Hex).FirstOrDefault(h => string.Equals(h, hex?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string NameOf(string? hex) =>
        Palette.FirstOrDefault(c => c.Hex == Normalize(hex)).Name ?? "";

    /// The first palette colour no view uses; once all 8 are taken, the least used (earliest on a tie).
    public static string NextFree(IEnumerable<string?> used)
    {
        var counts = used.Select(Normalize).OfType<string>().GroupBy(h => h).ToDictionary(g => g.Key, g => g.Count());
        return Palette.Select(c => c.Hex).MinBy(h => counts.GetValueOrDefault(h))!;
    }

    /// Give every view without a palette colour the next free one, in list order.
    public static void AssignMissing(IEnumerable<Workspace> views)
    {
        var list = views.ToList();
        foreach (var w in list) w.Colour = Normalize(w.Colour);
        foreach (var w in list.Where(w => w.Colour == null))
            w.Colour = NextFree(list.Select(x => x.Colour));
    }
}

/// Saves workspaces (web tabs, and workbooks, documents, emails and other app windows as SavedTab) and keeps a
/// list of windows Focus has hidden, so a crash never leaves them invisible.
public static class Store
{
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Focus");
    static readonly string StateFile = Path.Combine(Dir, "workspaces.json");
    public static string WebDataDir => Path.Combine(Dir, "WebView2");

    // Fields after Urls are optional so files written before they existed still load: a missing Id
    // gets a new one, a missing Colour the next free one, and IsOpen defaults to "is the last-focused view".
    // The newer ones are read leniently: a malformed value counts as missing instead of losing every view.
    record SavedWorkspace(string Name, List<string> Urls, Guid? Id = null,
        [property: JsonConverter(typeof(Lenient<string?>))] string? Colour = null,
        [property: JsonConverter(typeof(Lenient<bool?>))] bool? IsOpen = null,
        [property: JsonConverter(typeof(Lenient<ViewPlacement?>))] ViewPlacement? Placement = null,
        [property: JsonConverter(typeof(Lenient<bool?>))] bool? ShowTitleBars = null,
        [property: JsonConverter(typeof(Lenient<bool?>))] bool? PoppedOut = null,
        [property: JsonConverter(typeof(SavedTabsConverter))] List<SavedTab>? Tabs = null,
        [property: JsonConverter(typeof(Lenient<bool?>))] bool? Parked = null,
        // Fractal: only for a view with 2+ panes (SplitSave.Writes), so other views save exactly as before.
        [property: JsonConverter(typeof(SplitSave.LayoutJson)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SplitNode? Layout = null,
        [property: JsonConverter(typeof(SplitSave.IdJson)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? FocusedPane = null,
        // Focus + Task: omitted when empty/false so non-task views serialize identically.
        [property: JsonConverter(typeof(Lenient<List<string>?>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? LinkedTasks = null,
        [property: JsonConverter(typeof(Lenient<bool?>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NamedFromTask = null);
    // Active (the view's name) and ActiveId are kept for older builds. LastFocusedId wins, then ActiveId, then Active.
    // MainPlacement is the shared main window's; files from the per-view-window builds (2c-2f) have none.
    record SavedState(string? Active, List<SavedWorkspace> Workspaces, Guid? ActiveId = null,
        [property: JsonConverter(typeof(Lenient<Guid?>))] Guid? LastFocusedId = null,
        [property: JsonConverter(typeof(Lenient<ViewPlacement?>))] ViewPlacement? MainPlacement = null,
        [property: JsonConverter(typeof(Lenient<long?>))] long? QuitAt = null);

    /// When the last run quit (UTC FILETIME, like Native.GetProcessStartTime), read at load: a process started
    /// later was started after Focus quit. Written only by Quit and the logoff save, so a crash or kill (or
    /// an older file) leaves it null: then closed app tabs only take back the very same window.
    public static long? LastQuitAt { get; private set; }
    // This run's quit time once Quit or a logoff has saved, so a save after it (a window closing) keeps it.
    static long? _quitAt;

    /// Quit or a logoff is saving: from now on saves record the quit time.
    public static void Quitting() => _quitAt ??= DateTime.UtcNow.ToFileTimeUtc();
    /// Quit or a logoff has saved: later saves are written at once (ViewManager.Save).
    public static bool IsQuitting => _quitAt != null;
    /// The logoff was cancelled: Focus runs on, so it hasn't quit.
    public static void NotQuitting() => _quitAt = null;

    /// Reads a value, or its default (null) when the value has the wrong shape.
    internal sealed class Lenient<T> : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader); // consumes the whole value either way
            try { return doc.RootElement.Deserialize<T>(); }
            catch (JsonException) { return default; }
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value);
    }

    // Closed after workspaces.json couldn't be read (locked by antivirus or another instance): the defaults in
    // memory must not overwrite the good file. Each save tries the read again (ReadLate).
    static readonly ReadGate StateGate = new();
    /// The file's views, read late (after a failed read at start): written along with this run's views, so
    /// they come back at the next start. Not shown this run.
    static List<SavedWorkspace> _lateViews = [];
    static bool _notSavingTold;
    /// A save was skipped because a file couldn't be read (raised once per file): ViewManager toasts it.
    public static event Action<string>? NotSaving;
    public static void TellNotSaving(string text) => NotSaving?.Invoke(text);

    /// Active is the last-focused view; Main is the shared main window's placement. FromFile is false
    /// when the views are the defaults (no file, or an unreadable one).
    public static (List<Workspace> List, Workspace? Active, ViewPlacement? Main, bool FromFile) Load()
    {
        // Only JSON that doesn't parse (JsonException, NotSupportedException) is Bad: kept as .bad and written over.
        // Anything else thrown while building the views (a bug, not the file's fault) counts as Unreadable: the
        // file is kept and saving stays off, retried at each save.
        var r = SafeFile.Read(StateFile, text => FromSaved(JsonSerializer.Deserialize<SavedState>(text)), tries: 4, waitMs: 250, isBad: SafeFile.IsBadJson);
        StateGate.Started(r.Outcome);
        if (r.Outcome == ReadOutcome.Ok && r.Value is { } loaded) return (loaded.List, loaded.Active, loaded.Main, true);
        if (r.Outcome == ReadOutcome.Bad)
        {
            // Not valid JSON, or not the shape of one: keep a copy so the next save doesn't destroy the user's only copy.
            Log($"workspaces.json unreadable, kept as .bad: {r.Error}");
            KeepBadCopy(StateFile);
        }
        // Locked or otherwise unreadable: the file may be fine, so it isn't written over until a read works.
        else if (r.Outcome == ReadOutcome.Unreadable) Log($"workspaces.json couldn't be read or loaded, using defaults and not saving until it can be: {r.Error}");
        return (Defaults(), null, null, false);
    }

    static (List<Workspace> List, Workspace? Active, ViewPlacement? Main)? FromSaved(SavedState? s)
    {
        LastQuitAt = s?.QuitAt;
        // Null entries and a missing name or Urls (JSON of an odd shape) are tolerated, not thrown on.
        var views = s?.Workspaces?.OfType<SavedWorkspace>().ToList() ?? [];
        if (s is { Workspaces: not null } && views.Count == 0)
            return ([], null, s.MainPlacement?.Validated());
        if (s != null && views.Count > 0)
        {
            var list = views.Select(w =>
            {
                var ws = new Workspace(w.Name ?? "View")
                {
                    Colour = w.Colour, Placement = w.Placement?.Validated(), ShowTitleBars = w.ShowTitleBars ?? true,
                    PoppedOut = w.PoppedOut ?? false, Parked = ParkRule.LoadFlag(w.Parked),
                    NamedFromTask = w.NamedFromTask ?? false,
                };
                if (w.Id is { } id) ws.Id = id;
                if (w.LinkedTasks != null) ws.LinkedTasks.AddRange(w.LinkedTasks.OfType<string>());
                // Tabs (build plan 5) keeps web pages, workbooks, emails and app windows in order; older files only have Urls.
                // A window saved twice (before 2026-11-29 an admin window dropped in again was added beside its greyed
                // tab) comes back once. A best guess: the first entry's position, which was the tab's own, with the
                // later entry's details (title, exe, area), which were the live window's; the first's pop-out only
                // if the later one has none. Entries that can't become a tab are left out first. Every app tab is
                // greyed here, so none holds a window.
                var panes = new List<Guid?>();
                if (w.Tabs != null)
                    foreach (var t in WindowIdentity.MergeRepeats(
                        w.Tabs.Select(s => (Saved: s, Tab: s.ToTab())).Where(x => x.Tab != null),
                        x => x.Saved.Kind == "app" ? new WindowIdentity(x.Saved.Hwnd, x.Saved.Pid, x.Saved.Start, x.Saved.Class) : null,
                        (first, later) => later.Saved.Pop != null || first.Saved.Pop == null ? later
                            : (later.Saved with { Pop = first.Saved.Pop }) is var both ? (both, both.ToTab()) : later))
                    {
                        ws.Tabs.Add(t.Tab!);
                        panes.Add(t.Saved.Pane);
                    }
                else foreach (var u in (w.Urls ?? []).Where(SafeLinks.IsRestorableWebUrl)) { ws.Tabs.Add(new WebTab(u)); panes.Add(null); }
                // Fractal: older files and one-pane views have no layout, so they load as one pane holding every tab.
                var (layout, focused, tabPanes) = SplitSave.Load(w.Layout, panes, w.FocusedPane);
                ws.Layout = layout;
                ws.FocusedPane = focused;
                for (var i = 0; i < ws.Tabs.Count; i++) ws.Tabs[i].PaneId = tabPanes[i];
                return ws;
            }).ToList();
            TaskLinks.Deduplicate(list);
            var active = list.FirstOrDefault(w => s.LastFocusedId is { } id && w.Id == id)
                ?? list.FirstOrDefault(w => s.ActiveId is { } id && w.Id == id)
                ?? list.FirstOrDefault(w => w.Name == s.Active);
            // Older files: only the view on screen at quit was open (the first if none matched).
            var shown = active ?? list[0];
            for (var i = 0; i < list.Count; i++) list[i].IsOpen = views[i].IsOpen ?? list[i] == shown;
            // Never start with no view window. IsOpen only counts for popped-out views, and with a docked
            // view the main window opens anyway, so this is only for files where every view is popped out.
            if (list.All(w => w.PoppedOut) && !list.Any(w => w.IsOpen)) shown.IsOpen = true;
            ViewColours.AssignMissing(list);
            // From a per-view-window build (2c-2f): every view joins the shared window (PoppedOut was
            // missing, so false), which opens where the most recently focused view's window was.
            var main = s.MainPlacement?.Validated() ?? (active ?? list.FirstOrDefault(w => w.IsOpen))?.Placement;
            return (list, active, main);
        }
        return null;
    }

    /// One more try at a workspaces.json the start couldn't read.
    static ReadOutcome ReadLate()
    {
        var r = SafeFile.Read(StateFile, text => JsonSerializer.Deserialize<SavedState>(text)?.Workspaces?.OfType<SavedWorkspace>().ToList() ?? [], isBad: SafeFile.IsBadJson);
        if (r.Outcome == ReadOutcome.Ok)
        {
            _lateViews = r.Value!;
            Log($"workspaces.json read at last: its {_lateViews.Count} views are saved along with this run's and come back at the next start");
            TellNotSaving("Focus read your saved views at last. Restart Focus to see them.");
        }
        else if (r.Outcome == ReadOutcome.Bad)
        {
            Log($"workspaces.json read at last but doesn't parse, kept as .bad: {r.Error}");
            KeepBadCopy(StateFile);
        }
        return r.Outcome;
    }

    static List<Workspace> Defaults()
    {
        var list = new List<Workspace> { (_defaultView = new("General") { IsOpen = true }) };
        ViewColours.AssignMissing(list);
        return list;
    }

    /// The view Defaults made at start, while the user hasn't renamed it, put a tab in it, or linked a task to it.
    static Workspace? _defaultView;
    static bool UntouchedDefault(Workspace w) =>
        TaskLinks.IsUntouchedDefault(ReferenceEquals(w, _defaultView), w.Name, w.Tabs.Count, w.LinkedTasks.Count);

    /// The saved tab's own window is still there (the same handle, process and process start).
    static bool WindowAlive(AppWindowKey k) =>
        k is { Hwnd: { } h, Pid: { } pid, Start: { } start } && Native.IsWindow(new IntPtr(h))
        && Native.GetPid(new IntPtr(h)) == pid && Native.GetProcessStartTime(pid) == start;

    static AppWindowKey? AppKey(SavedTab t) => t.Kind == "app" ? new(t.Exe, t.Class, t.Title, t.Hwnd, t.Pid, t.Start) : null;

    /// lastFocused is also written as Active/ActiveId, which older builds read.
    /// True only when workspaces.json was written.
    public static bool Save(IEnumerable<Workspace> views, Workspace? lastFocused, ViewPlacement? main)
    {
        if (!StateGate.MayWrite(ReadLate))
        {
            Log("save workspaces skipped: workspaces.json still can't be read, so it isn't written over");
            if (!_notSavingTold) { _notSavingTold = true; TellNotSaving("Focus can't read its saved views file, so changes aren't saved for now. See debug.log."); }
            return false;
        }
        try
        {
            var list = views.ToList();
            ViewColours.AssignMissing(list); // views made since the load (new, or from the drop strip)
            Directory.CreateDirectory(Dir);
            var mine = list.Select(w => (View: w, Saved: ToSaved(w))).ToList();
            // The file's views read late come along without doubling up: the default view this run made in
            // their place, and app windows they hold that this run re-attached, are left out (LateViews).
            var saved = LateViews.Merge(mine, [.. _lateViews.Select(v => (View: (Workspace?)null, Saved: v))],
                v => v.Saved.Id, v => v.View != null && UntouchedDefault(v.View), v => v.Saved.Tabs ?? [],
                (v, tabs) => (v.View, v.Saved with { Tabs = tabs }), AppKey, WindowAlive).Select(v => v.Saved).ToList();
            var s = new SavedState(lastFocused?.Name, saved, lastFocused?.Id, lastFocused?.Id, main, _quitAt);
            WriteAtomic(StateFile, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception ex) { Log($"save workspaces failed: {ex.Message}"); return false; }
    }

    /// The layout, tab panes and focused pane are null (not written) for a one-pane view (SplitSave).
    static SavedWorkspace ToSaved(Workspace w)
    {
        var (layout, focused) = SplitSave.ForSave(w.Layout, w.FocusedPane);
        var tabs = w.Tabs.Select(t => SavedTab.From(t) is { } s ? s with { Pane = SplitSave.TabPaneForSave(w.Layout, t.PaneId) } : null)
            .OfType<SavedTab>().ToList();
        return new SavedWorkspace(w.Name, w.Tabs.OfType<WebTab>().Select(t => t.View?.Source?.ToString() ?? t.Url).ToList(), w.Id,
            w.Colour, w.IsOpen || w.ReopenAtStart, w.Placement, w.ShowTitleBars, w.PoppedOut, tabs, ParkRule.SaveFlag(w.Parked),
            layout, focused, TaskLinks.LinksForSave(w.LinkedTasks), TaskLinks.NamedFromTaskForSave(w.NamedFromTask));
    }

    /// Write to a temp file, then swap it in, so a crash mid-write never leaves a half-written file.
    public static void WriteAtomic(string path, string text) => SafeFile.WriteAtomic(path, text);

    /// Keep an unreadable file for inspection. Never overwrites an earlier .bad copy.
    public static void KeepBadCopy(string path) => SafeFile.KeepBadCopy(path);

    static readonly string LogFile = Path.Combine(Dir, "debug.log");
    static readonly string OldLogFile = Path.Combine(Dir, "debug.old.log");

    /// Small diagnostic log, capped at ~200 KB: drags, attach and restore problems, and every window
    /// given back at Quit or logoff (hwnd, process, title, result, owner afterwards) with its start and end.
    /// Called from the UI thread, the Outlook and Office STA threads and the thread pool: one writer at a
    /// time, or a rollover's File.Move and another thread's append fail each other. Nobody waits long for
    /// it (a write stuck behind a virus scan, say): past LogWaitMs the line is dropped, so no caller, the
    /// crash path included, can hang on the log. The crash path doesn't log at all (no file IO there).
    static readonly object LogLock = new();
    const int LogWaitMs = 250;

    public static void Log(string line)
    {
        var text = $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}";
        var taken = false;
        try
        {
            Monitor.TryEnter(LogLock, LogWaitMs, ref taken);
            if (!taken) return;
            Directory.CreateDirectory(Dir);
            var fi = new FileInfo(LogFile);
            // Past the cap the log becomes debug.old.log (replacing the previous one), so the lines just
            // before a problem (a Quit, say) survive one rollover.
            if (fi.Exists && fi.Length > 200_000) File.Move(LogFile, OldLogFile, overwrite: true);
            File.AppendAllText(LogFile, text);
        }
        catch { }
        finally
        {
            if (taken) Monitor.Exit(LogLock);
        }
    }
}
