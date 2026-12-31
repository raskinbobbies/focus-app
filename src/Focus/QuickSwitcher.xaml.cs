using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FocusApp;

/// One row of the quick switcher: a view, a tab (with the filter typed), the "Tabs" heading, "Create view",
/// or "Show all windows".
public sealed record SwitcherItem(string Label, string? Colour, string Glyph, string Detail, string Key,
    bool Current, Action Run)
{
    /// Stable identity for selection preservation across rebuilds (disambiguates identical titles).
    public string? KeyId { get; init; }
    /// A tab's row on the view overlay's apps list: its app icon (else Glyph shows its fallback glyph).
    public ImageSource? Icon { get; init; }
    /// Greyed (a closed tab, or an admin tab whose helper stopped): still picked as a click on its tab would.
    public bool Dim { get; init; }
    /// What the row is, for the log: a label may hold what the user typed ("Create view “…”") or a tab's title.
    public string Kind { get; init; } = "view";
    /// A heading ("Tabs"): shown muted, can't be picked (QuickSwitcher skips it, the list disables it).
    public bool Header { get; init; }
    /// A tab's row in the quick switcher: its view's colour, as a dot before Detail (the view's name).
    public string? DetailColour { get; init; }
    public Visibility DetailDotVisibility => DetailColour != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DotVisibility => Glyph.Length == 0 && Icon == null && !Header ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IconVisibility => Icon != null ? Visibility.Visible : Visibility.Collapsed;
    public double RowOpacity => Dim && !SystemParameters.HighContrast ? 0.5 : 1; // high contrast: system colours only
    public FontWeight Weight => Current ? FontWeights.SemiBold : FontWeights.Normal;
    /// A view's row (Alt+` and the view overlay): its colour, name and tab count.
    public static SwitcherItem ForView(Workspace ws, bool current, Action run) =>
        new(string.IsNullOrWhiteSpace(ws.Name) ? "(unnamed)" : ws.Name, ws.Colour, "",
            (ws.Parked ? "Parked · " : "") + (ws.TabCount == 1 ? "1 tab" : $"{ws.TabCount} tabs"), "", current, run);

    public string AccessibleName => string.Join(", ", new[] { Label, Current ? "showing" : "", Detail,
        Key.Length > 0 ? $"key {Key}" : "" }.Where(s => s.Length > 0));
}

/// The quick switcher (docs/PLAN.md, Keyboard): type to filter, ↑/↓ and Enter pick,
/// Esc or a click outside closes. A name that matches no view offers to create it. With the box
/// empty, 1…9 pick that view and 0 shows all windows (the same numbers as Ctrl+Alt+1…9 and 0).
/// Typed text also finds tabs in every view (TabSearch, added 2026-11-28): they list under a "Tabs" heading
/// after the views and Create view, and picking one does what a click on that tab does (ViewManager.PickTab).
///
/// Held Alt+` opens it in cycle mode (like Alt+Tab): no box, the views most recently used first, the
/// previous one highlighted. ` moves down, Shift+` up (ViewManager calls Step), letting go of Alt
/// switches, Esc cancels and gives the keyboard back to the window that had it. It takes the foreground
/// at once, so later keys reach Focus even over an elevated window, but shows only after RevealMs, so a
/// quick tap flips views without a flash.
///
/// Typing a character (or Space) while Alt is held turns the cycle into the search above (StartSearch,
/// changed 2026-11-29, owner): the box appears with what was typed, and Alt's release only means that keys
/// come as ordinary typing again and the hook goes. Ctrl+Alt+Space and the pill open the search directly.
public partial class QuickSwitcher : Window
{
    const string ShowAllLabel = "Show all windows";
    const double CycleWidth = 404;
    const int RevealMs = 150, AltCheckMs = 200;
    readonly ViewManager _views;
    readonly CycleSession _s;
    // Cycle mode only: the views offered (kept in the search until something is typed), the one in front when it opened, and the window to give the
    // keyboard back to on Esc.
    List<Workspace>? _cycle;
    SwitcherMode _mode = SwitcherMode.Views;
    string _lastQuery = "";
    readonly Workspace? _front;
    readonly IntPtr _returnTo;
    Workspace? _picked;
    AltReleaseWatch? _watch;
    DispatcherTimer? _altCheck, _reveal;
    const int NoForegroundTicks = 3;
    int _noForeground;

    /// Cycle mode (Alt+` held), not the search.
    public bool Cycling => !_s.Searching;

    /// An Alt+` press moves this switcher's highlight (CycleSession.Stepping).
    public bool Stepping => _s.Stepping;

    /// The window in front when it opened (for Esc in cycle mode, and for Alt+` pressed while the
    /// search is up: the view behind it is the one in front).
    public IntPtr OpenedOver => _returnTo;

    /// Closing or closed: an Alt+` press must start a new switcher rather than step this one.
    public bool IsClosing => _s.Closing;

    /// Running the picked row, however long it takes.
    public bool InPick => _s.InPick;

    /// Closing but still referenced, and not mid-switch (CycleSession.Stuck): a press may replace it.
    public bool Stuck => _s.Stuck;

    /// For the log: how this switcher stands.
    public string State => $"{(_s.Closed ? "closed" : _s.InPick ? "switching" : _s.Closing ? "closing" : "open")}"
        + (_s.Searching ? ", search" : "") + $", {(IsActive ? "active" : "not active")}"
        + $", {(Root.Opacity > 0 ? "shown" : "not shown yet")}{(_s.AltUnknown ? ", Alt unreadable" : _s.AltStale ? ", Alt unconfirmed" : "")}"
        + $", hook {(_watch != null ? "on" : "off")}, {_s.Age} ms old";

    /// A switcher that never finished closing: close it now, without switching.
    public void ForceClose()
    {
        StopWatching();
        _s.BeginClose();
        if (_s.Closed) return;
        try { Close(); }
        catch (InvalidOperationException ex) { Store.Log($"view cycle: closing the stuck switcher failed: {ex.Message}"); }
    }

    /// The search (Ctrl+Alt+Space). over: the window behind a switcher it replaces; null: the one in front.
    public QuickSwitcher(ViewManager views, IntPtr? over = null)
        : this(views, null, -1, null, over ?? Native.GetForegroundWindow()) { }

    /// Opened from the view overlay's search section (added 2026-11-29, owner; ViewManager.OpenPillSearch): the
    /// same search, lined up with the pill (Place), below it or above it as the pill's lists open.
    /// over: the window behind a switcher it replaces; null: the one in front.
    public static QuickSwitcher AtPill(ViewManager views, SwitcherAnchor anchor, IntPtr? over = null) => new(views, anchor, over);

    /// The pill this switcher is lined up with: null for one opened from the keyboard.
    readonly SwitcherAnchor? _anchor;
    /// Opened from the pill's search section.
    public bool AtPillSearch => _anchor != null;

    QuickSwitcher(ViewManager views, SwitcherAnchor anchor, IntPtr? over)
        : this(views, null, -1, null, over ?? Native.GetForegroundWindow())
    {
        _anchor = anchor;
        // Every resize is placed in the same SetWindowPos (AnchorHook): opening upwards it grows upwards as results
        // change, its bottom edge staying next to the pill. Added after Place, which runs first on SourceInitialized.
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(AnchorHook);
        // Esc (after the switcher's own handling, which starts the close): the keyboard goes back to the window that
        // had it before the click, if it is still there. (The pill never takes the keyboard, so that is the app the
        // user was in; Windows would otherwise hand it to whichever window is next.)
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler((_, e) => { if (e.Key == Key.Escape) GiveBack(); }), handledEventsToo: true);
    }

    /// The pill's search section clicked again, or one of the pill's lists opening: the keyboard goes back as on Esc,
    /// then it closes.
    public void DismissBack()
    {
        GiveBack();
        Dismiss();
    }

    /// Only while the switcher still has the keyboard, and only to a window that can take it
    /// (OverlayPlace.CanGiveBackTo); otherwise it just closes and Windows picks the next window.
    void GiveBack()
    {
        var w = _returnTo;
        if (!IsActive || w == IntPtr.Zero || !Native.IsWindow(w)) return;
        var ownNoActivate = Native.GetPid(w) == Environment.ProcessId
            && ((long)Native.GetWindowLongPtr(w, Native.GWL_EXSTYLE) & Native.WS_EX_NOACTIVATE) != 0;
        if (OverlayPlace.CanGiveBackTo(Native.IsWindowVisible(w), Native.IsIconic(w), ownNoActivate)) Native.SetForegroundWindow(w);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    /// A pill search's resize (SizeToContent as results change, a DPI change): its position is set in the same
    /// change, from the new size (OverlayPlace.ListAt), so it never shows a step at the old place. Moves alone
    /// (SWP_NOSIZE: Place's own) pass unchanged.
    IntPtr AnchorHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_WINDOWPOSCHANGING = 0x46;
        if (msg != WM_WINDOWPOSCHANGING || _anchor is not { } a || lParam == IntPtr.Zero) return IntPtr.Zero;
        var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        if ((pos.flags & Native.SWP_NOSIZE) != 0) return IntPtr.Zero;
        (pos.x, pos.y) = OverlayPlace.ListAt(a.Pill, pos.cx, pos.cy, a.Work, a.Gap, a.PillInset, CardInset(hwnd));
        pos.flags &= ~Native.SWP_NOMOVE;
        Marshal.StructureToPtr(pos, lParam, false);
        return IntPtr.Zero;
    }

    /// The card's left edge from the window's, in pixels: Root's margin at the window's DPI.
    int CardInset(IntPtr hwnd) => (int)Math.Round(Root.Margin.Left * Native.GetDpiForWindow(hwnd) / 96.0);

    /// Cycle mode: order is the views most recent first, start the row to highlight.
    public QuickSwitcher(ViewManager views, List<Workspace>? order, int start, Workspace? front, IntPtr returnTo,
        bool altUnknown = false, bool altStale = false)
    {
        _views = views;
        _s = new CycleSession(altUnknown && order != null, views.ReadAlt, () => Environment.TickCount64,
            altStale && order != null, search: order == null);
        _cycle = order;
        _front = front;
        _returnTo = returnTo;
        if (order != null && start >= 0 && start < order.Count) _picked = order[start];
        InitializeComponent();
        _views.ViewsChanged += Rebuild;
        _views.HistoryChanged += Rebuild;
        Closed += (_, _) => { _s.MarkClosed(); _views.ViewsChanged -= Rebuild; _views.HistoryChanged -= Rebuild; StopWatching(); };
        Deactivated += (_, _) => CloseSoon(); // a click outside, or a picked view came to the front
        if (Cycling)
        {
            Filter.Visibility = Visibility.Hidden;
            TypeHint.Visibility = Visibility.Visible;
            AutomationProperties.SetHelpText(this, "Type to search. Letting go of Alt switches, Escape cancels.");
            // Narrower inside the same (transparent) window, so the search needn't move the window.
            Root.HorizontalAlignment = HorizontalAlignment.Center;
            Root.Width = CycleWidth;
            Root.Opacity = 0; // until RevealMs, or a second tap
            // Alt let go between the hotkey and the hook: the hook never sees it, so don't wait for the timer.
            if (_s.ReadsLetGo) ReleaseIfLetGo();
            _altCheck = new DispatcherTimer(TimeSpan.FromMilliseconds(AltCheckMs), DispatcherPriority.Input,
                (_, _) => CheckAlt(), Dispatcher); // a key-up the hook missed
            _reveal = new DispatcherTimer(TimeSpan.FromMilliseconds(RevealMs), DispatcherPriority.Normal,
                (_, _) => Reveal(fromTimer: true), Dispatcher);
            // With the foreground, Alt reads true again: a tap that ended meanwhile switches now.
            Activated += (_, _) =>
            {
                if (_s.Activated() is not { } held) return;
                Store.Log($"view cycle: the switcher has the foreground after {_s.Age} ms, Alt reads "
                    + (!held ? "let go: counts as a tap, switching"
                        : _s.AltStale ? $"up, but Alt went down while the elevated window had the keyboard (Windows hid it): counts as held, waits for the key-up or a second press (the list stays hidden; a tap after {_s.StaleLimitMs} ms)"
                        : "held: carries on as a cycle"));
                if (!held) ReleaseIfLetGo();
            };
        }
        if (!Cycling) RefreshBackgroundTabTitles();
        Rebuild();
        SourceInitialized += (_, _) => Place();
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(NoKeyMenu);
        Loaded += (_, _) =>
        {
            if (Cycling) { Focus(); return; } // shown by Reveal
            Appear();
            Filter.Focus();
        };
        ContentRendered += (_, _) =>
        {
            // Opened from a hotkey, which gives Focus the right to take the foreground. Closing relies on
            // losing activation (a click outside), so a switcher that never got it would stay up, topmost,
            // ignoring Esc: try once more, then close it.
            Activate();
            if (!IsActive) Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
            // Cycle mode closes on Alt's release, which the timer sees without the foreground. Without it,
            // though, the hook doesn't see an elevated app's keys, so Esc reaches that app.
            if (Cycling)
            {
                if (!IsActive && !_s.Closing)
                    Store.Log(_s.AltUnknown
                        ? "view cycle: didn't get the foreground from the elevated window; Alt can't be read, so it switches as a tap"
                        : "view cycle: didn't get the foreground; letting go of Alt still switches (Esc can't cancel if an elevated window is in front)");
                return;
            }
            Filter.Focus();
            Dispatcher.BeginInvoke(() =>
            {
                if (IsActive || _s.Closing) return;
                Store.Log("quick switcher: didn't get the foreground, closed");
                CloseSoon();
            }, DispatcherPriority.ApplicationIdle);
        };
    }

    /// Cycle mode: install the keyboard hook. Called once the window is shown, so a window that failed
    /// to build never leaves a hook behind; every way of closing removes it (StopWatching).
    public void StartWatching()
    {
        if (_watch != null || !_s.KeepsHook) return;
        _watch = new AltReleaseWatch(HookAltUp, () =>
        {
            if (_s.TakeRelease()) AltReleased(); // let go before this Esc
            Cancel();
        }) { Search = _s.Searching };
    }

    /// The hook saw Alt let go. It waits its turn behind keys already in the queue (Input priority): a
    /// character typed just before it must still start the search. A later hotkey or Esc handles it first
    /// (SettleRelease, StartWatching). The limit comes from a timer off the UI thread, at Normal priority:
    /// steady work above Input can't hold the switch up. It is for this release only (CycleSession).
    void HookAltUp(uint time)
    {
        _views.AltKeySeen();
        if (_s.ReleaseSeen(time) is not { } release) return;
        void Handle() { if (_s.TakeRelease(release)) AltReleased(); }
        Dispatcher.InvokeAsync(Handle, DispatcherPriority.Input);
        Task.Delay(CycleSession.ReleaseLimitMs).ContinueWith(
            _ => Dispatcher.InvokeAsync(Handle, DispatcherPriority.Normal), TaskScheduler.Default);
    }

    /// Alt read as let go: handle that after keys already in the queue, if it still reads so then. A press in
    /// between starts a new hold, which this mustn't end.
    void ReleaseIfLetGo() =>
        Dispatcher.InvokeAsync(() => { if (_s.ReadsLetGo) AltReleased(); }, DispatcherPriority.Input);

    /// A hotkey pressed at time is about to run: a release from before it is handled first.
    public void SettleRelease(uint time)
    {
        if (_s.TakeReleaseBefore(time)) AltReleased();
    }

    /// Alt's hold may be over (any way its release is noticed): the hook and the Alt check go with it.
    void EndHold()
    {
        if (!_s.KeepsHook) StopWatching();
    }

    /// Alt's key-up and Alt+Space never open the window's system menu (nor its menu mode, which would
    /// swallow the next keys). Their key messages are handled already; this catches one that slips through.
    static IntPtr NoKeyMenu(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SYSCOMMAND = 0x0112, SC_KEYMENU = 0xF100;
        if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_KEYMENU) handled = true;
        return IntPtr.Zero;
    }

    /// Something was typed in the cycle (CycleSession.StartSearch said yes): the box appears with text in
    /// it, empty for Space. Empty, the rows stay in the cycle's order with the same one highlighted.
    void StartSearch(string text)
    {
        Store.Log($"view cycle: typing turned it into the search ({State})");
        _reveal?.Stop();
        // The hook (Esc only, its release no longer switches) and _altCheck go on until Alt is let go (EndHold).
        if (_watch != null) _watch.Search = true;
        AutomationProperties.SetHelpText(this, "");
        TypeHint.Visibility = Visibility.Collapsed;
        Filter.Visibility = Visibility.Visible;
        Root.HorizontalAlignment = HorizontalAlignment.Stretch;
        Root.Width = double.NaN;
        Filter.Focus();
        RefreshBackgroundTabTitles();
        if (text.Length > 0) Insert(text); // rebuilds the list
        else
        {
            var at = List.SelectedIndex;
            Rebuild();
            List.SelectedIndex = at; // by place: two views may have the same name
        }
        if (_s.Shown) return;
        Root.Opacity = 1;
        _s.MarkShown();
        Appear();
    }

    /// Text typed with Alt held, which WPF doesn't type itself: at the caret, over any selection.
    void Insert(string text)
    {
        Filter.SelectedText = text;
        Filter.CaretIndex = Filter.SelectionStart + Filter.SelectionLength;
    }

    /// Near the top third of the monitor the user is working on (the foreground window's), centred.
    /// Done before the first show, in physical pixels: moved onto that monitor first, so the window
    /// takes its DPI, then centred with its width at that DPI. The height grows downwards as it filters.
    /// Opened from the view overlay's search section: lined up with the pill instead (PlaceAtPill).
    void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        const uint SWP_NOSIZE = 0x1, flags = SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE;
        if (_anchor is { } a)
        {
            // Onto the pill's monitor first (at the pill's top-left: its bottom edge may be another monitor's top),
            // so it takes that monitor's DPI; then as wide as the pill, its list never taller than the room there.
            Native.SetWindowPos(hwnd, IntPtr.Zero, a.Pill.Left, a.Pill.Top, 0, 0, flags);
            var dpi = Native.GetDpiForWindow(hwnd);
            Width = OverlayPlace.SearchWidth(a.Pill.Width - 2 * a.PillInset, dpi, Root.Margin.Left + Root.Margin.Right, 420);
            // Root's margins 8 + 12, the card's border 2 and padding 16, the box 38, mode toggle 36, and the list's 8 next to it.
            List.MaxHeight = OverlayPlace.SearchListHeight(OverlayPlace.ListRoom(a.Pill, a.Work, a.Gap), dpi, 120, 464);
            if (OverlayPlace.OpensUp(a.Pill, a.Work))
            {
                // Above the pill: the box at the bottom, next to the pill, so it stays still while the results above
                // it change. The rows keep their order.
                DockPanel.SetDock(FilterRow, Dock.Bottom);
                DockPanel.SetDock(ModeRow, Dock.Bottom);
                ModeRow.Margin = new Thickness(0, 0, 0, 6);
                List.Margin = new Thickness(0, 0, 0, 8);
                _slideFrom = 8; // it comes from the pill
            }
            PlaceAtPill();
            return;
        }
        var fg = Native.GetForegroundWindow();
        var mon = fg != IntPtr.Zero ? Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONEAREST)
            : Native.MonitorFromPoint(default, Native.MONITOR_DEFAULTTOPRIMARY);
        var work = Native.MonitorInfo(mon).rcWork;
        Native.SetWindowPos(hwnd, IntPtr.Zero, work.Left, work.Top, 0, 0, flags);
        var width = (int)Math.Round(Width * Native.GetDpiForWindow(hwnd) / 96.0);
        Native.SetWindowPos(hwnd, IntPtr.Zero, work.Left + (work.Width - width) / 2, work.Top + work.Height / 4, 0, 0, flags);
    }

    /// Lined up with the pill (OverlayPlace.ListAt, as the pill's lists): its card's left edge on the pill's card's,
    /// gap below the pill, or above it with its bottom edge there; inside the work area. Each resize after this is
    /// placed by AnchorHook.
    void PlaceAtPill()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (_anchor is not { } a || hwnd == IntPtr.Zero || _s.Closed) return;
        Native.GetWindowRect(hwnd, out var r);
        var (x, y) = OverlayPlace.ListAt(a.Pill, r.Width, r.Height, a.Work, a.Gap, a.PillInset, CardInset(hwnd));
        if (x != r.Left || y != r.Top)
            Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    double _slideFrom = -8;

    /// The menus' 160 ms opacity + 8 px slide, ease-out; none while Windows' animations are off.
    void Appear()
    {
        if (!Ui.GetAnimate(this)) return;
        var time = new Duration(TimeSpan.FromMilliseconds(160));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
        Root.RenderTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_slideFrom, 0, time) { EasingFunction = ease });
    }

    void Rebuild()
    {
        if (_s.Closing || _s.InPick) return;
        if (Cycling) { ModeRow.Visibility = Visibility.Collapsed; RebuildCycle(_cycle!); return; }
        var q = Filter.Text.Trim();
        var showToggle = AllAppsRules.ShowModeToggle(Cycling, q);
        ModeRow.Visibility = showToggle ? Visibility.Visible : Visibility.Collapsed;
        if (showToggle) UpdateModeButtons();
        if (q.Length > 0) _cycle = null;
        if (q.Length == 0 && _mode == SwitcherMode.AllApps) { RebuildAllApps(); return; }
        _cycle?.RemoveAll(v => !_views.Views.Contains(v));
        _cycle?.AddRange(_views.Views.Except(_cycle).ToList());
        var items = new List<SwitcherItem>();
        foreach (var ws in _cycle ?? _views.Views.AsEnumerable())
        {
            var i = _views.Views.IndexOf(ws); // its number, whatever the order
            var name = ViewName(ws);
            if (q.Length > 0 && !name.Contains(q, StringComparison.CurrentCultureIgnoreCase)) continue;
            items.Add(new SwitcherItem(name, ws.Colour, "", (ws.Parked ? "Parked · " : "") + (ws.TabCount == 1 ? "1 tab" : $"{ws.TabCount} tabs"),
                i < 9 ? $"{i + 1}" : "", _views.IsShowing(ws) && !_views.ShowingAll, () => _views.Open(ws)) { KeyId = $"view:{ws.Id}" });
        }
        var viewRows = items.Count;
        // A new name: the existing new-view path, which gives it the next free colour. Above the tabs, so a name
        // that also matches a tab is still one ↑/↓ away and in sight (owner, 2026-11-28).
        var create = -1;
        if (q.Length > 0 && !_views.Views.Any(v => string.Equals(v.Name?.Trim(), q, StringComparison.CurrentCultureIgnoreCase)))
        {
            create = items.Count;
            items.Add(new SwitcherItem($"Create view “{q}”", null, "", "", "", false,
                () => _views.Open(_views.AddWorkspace(q))) { Kind = "create view", KeyId = $"create:{q}" });
        }
        if (q.Length == 0) AddRecentSection(items);
        var tabs = TabRows(q);
        if (tabs.Count > 0) items.Add(new SwitcherItem("Tabs", null, "", "", "", false, () => { }) { Header = true });
        var firstTab = tabs.Count > 0 ? items.Count : -1;
        items.AddRange(tabs);
        // Settings after the tabs: never the row Enter picks by itself, so a new view's name still creates it.
        var settings = SettingsIndex.Best(q);
        if (settings.Count > 0) items.Add(new SwitcherItem("Settings", null, "", "", "", false, () => { }) { Header = true });
        items.AddRange(settings.Select(h => new SwitcherItem(h.Entry.Title, null, "", SettingsIndex.Pages[h.Entry.Page], "", false,
            () => SettingsWindow.Open(_views.FrontWindow, _views, h.Entry.Page, h.Entry.Title)) { Kind = "setting", KeyId = $"setting:{h.Entry.Id}" }));
        if (q.Length == 0 || ShowAllLabel.Contains(q, StringComparison.CurrentCultureIgnoreCase))
            items.Add(new SwitcherItem(ShowAllLabel, null, "", "", "0", _views.ShowingAll, _views.ShowAll) { Kind = "show all", KeyId = "show-all" });
        var keep = SelectionKey(List.SelectedItem as SwitcherItem);
        var sameQuery = string.Equals(q, _lastQuery, StringComparison.Ordinal);
        _lastQuery = q;
        List.ItemsSource = items;
        // Unchanged query (e.g. background ViewsChanged/HistoryChanged): preserve selection by KeyId; else pick best hit.
        var best = viewRows > 0 ? 0 : firstTab >= 0 ? firstTab : create;
        var at = sameQuery || q.Length == 0 ? items.FindIndex(it => !it.Header && SelectionKey(it) == keep) : best;
        if (at < 0 && q.Length > 0) at = best;
        List.SelectedIndex = at >= 0 ? at : TabSearch.Step(-1, 1, Pickable(items));
    }

    static string? SelectionKey(SwitcherItem? item) => item?.KeyId ?? item?.Label;

    void RebuildAllApps()
    {
        _lastQuery = "";
        var items = new List<SwitcherItem>();
        AddRecentSection(items);
        var current = _views.ShowingAll ? null : _views.Views.Where(_views.IsShowing).ToHashSet();
        var groups = AllAppsRules.GroupAllApps(_views.Views, ws => current?.Contains(ws) == true, ws => _views.OrderedViewTabs(ws));
        foreach (var group in groups)
        {
            var ws = group.View;
            var count = group.Tabs.Count == 1 ? "1 tab" : $"{group.Tabs.Count} tabs";
            var heading = $"{ViewName(ws)} · {(ws.Parked ? "Parked · " : "")}{count}";
            items.Add(new SwitcherItem(heading, null, "", "", "", false, () => { }) { Header = true });
            foreach (var tab in group.Tabs) items.Add(TabItem(ws, tab));
        }
        if (items.Count == 0)
            items.Add(new SwitcherItem("No open apps", null, "", "", "", false, () => { }) { Header = true });
        var keep = SelectionKey(List.SelectedItem as SwitcherItem);
        List.ItemsSource = items;
        var at = items.FindIndex(it => !it.Header && SelectionKey(it) == keep);
        List.SelectedIndex = at >= 0 ? at : TabSearch.Step(-1, 1, Pickable(items));
    }

    void AddRecentSection(List<SwitcherItem> items)
    {
        var recent = AllAppsRules.CapRecent(_views.RecentTabsExcludingCurrent(AllAppsRules.MaxRecent), x => (x.View.Id, x.Tab.TabId));
        if (recent.Count == 0) return;
        items.Add(new SwitcherItem("Recent", null, "", "", "", false, () => { }) { Header = true });
        foreach (var (ws, tab) in recent) items.Add(TabItem(ws, tab, kind: "recent tab"));
    }

    SwitcherItem TabItem(Workspace ws, TabBase tab, string kind = "tab") =>
        new(string.IsNullOrWhiteSpace(tab.Title) ? "(untitled)" : tab.Title, null,
            tab.Icon == null ? tab.FallbackGlyph : "", ViewName(ws), "", false, () => _views.PickTab(ws, tab, "quick switcher"))
        { Kind = kind, KeyId = kind == "recent tab" ? $"recent:{ws.Id}:{tab.TabId}" : $"tab:{ws.Id}:{tab.TabId}", Icon = tab.Icon, Dim = tab.IsClosed || tab.HelperStopped, DetailColour = ws.Colour };

    void UpdateModeButtons()
    {
        StyleSegment(ViewsModeBtn, _mode == SwitcherMode.Views);
        StyleSegment(AllAppsModeBtn, _mode == SwitcherMode.AllApps);
    }

    static void StyleSegment(Button btn, bool active)
    {
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        if (active)
        {
            btn.SetResourceReference(BackgroundProperty, "MenuHover");
            btn.SetResourceReference(BorderBrushProperty, "MenuHover");
            btn.SetResourceReference(ForegroundProperty, "MenuHoverFg");
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.SetResourceReference(BorderBrushProperty, "Subtle");
            btn.SetResourceReference(ForegroundProperty, "Muted");
        }
    }

    void ViewsMode_Click(object sender, RoutedEventArgs e) => SetMode(SwitcherMode.Views);
    void AllAppsMode_Click(object sender, RoutedEventArgs e) => SetMode(SwitcherMode.AllApps);

    void SetMode(SwitcherMode mode)
    {
        if (_mode == mode) { Filter.Focus(); return; }
        _mode = mode;
        Rebuild();
        Filter.Focus();
    }

    static string ViewName(Workspace ws) => string.IsNullOrWhiteSpace(ws.Name) ? "(unnamed)" : ws.Name;

    /// The tabs of every view matching q (none for an empty q), best first (TabSearch.Find): every kind, emails
    /// and greyed tabs too. Picking one does what a click on it does, its view opened (and resumed) first.
    List<SwitcherItem> TabRows(string q)
    {
        if (q.Length == 0) return [];
        var all = _views.Views.SelectMany(ws => ws.Tabs.Select(t => (Ws: ws, Tab: t)));
        var current = _views.ShowingAll ? null : _views.Views.Where(_views.IsShowing).ToHashSet();
        return TabSearch.Find(all, m => m.Tab.Title, m => OtherNames(m.Tab, m.Ws), m => current?.Contains(m.Ws) == true, q)
            .Select(m => new SwitcherItem(string.IsNullOrWhiteSpace(m.Tab.Title) ? "(untitled)" : m.Tab.Title, null,
                m.Tab.Icon == null ? m.Tab.FallbackGlyph : "", ViewName(m.Ws), "", false, () => _views.PickTab(m.Ws, m.Tab))
            { Kind = "tab", KeyId = $"tab:{m.Ws.Id}:{m.Tab.TabId}", Icon = m.Tab.Icon, Dim = m.Tab.IsClosed || m.Tab.HelperStopped, DetailColour = m.Ws.Colour }).ToList();
    }

    /// What else a tab is found by besides its title: its view's name, its app/process/exe and friendly app name,
    /// a page's address, or a workbook's/document's file name.
    static IEnumerable<string?> OtherNames(TabBase t, Workspace ws)
    {
        yield return ViewName(ws);
        switch (t)
        {
            case WebTab w:
                yield return w.Url;
                yield return w.View?.Source?.ToString();
                break;
            case WindowTab w:
                if (w.Process != "?") yield return w.Process;
                yield return w.ExeFile;
                yield return TabSearch.FriendlyAppName(w.ExeFile) ?? TabSearch.FriendlyAppName(w.Process);
                if (w.FilePath is { } f) yield return System.IO.Path.GetFileName(f);
                break;
            case ClosedTab c:
                if (c.App != "?") yield return c.App;
                if (!(c.IsApp && RestoreListed.Tab(Settings.Current.HandsOffApps, c.Window?.Exe, c.App)))
                    yield return c.AppName;
                var friendlyApp = TabSearch.FriendlyAppName(c.App);
                yield return friendlyApp;
                if (TabSearch.FriendlyAppName(c.Window?.Exe) is { } friendlyExe
                    && !string.Equals(friendlyExe, friendlyApp, StringComparison.OrdinalIgnoreCase))
                    yield return friendlyExe;
                if (c.Path is { } p) yield return System.IO.Path.GetFileName(p);
                break;
        }
    }

    /// Refreshes cached titles of attached background app windows once when search opens, so inactive tabs whose
    /// titles changed are found. Never touches released, elevated, or Hands-off windows.
    void RefreshBackgroundTabTitles()
    {
        foreach (var ws in _views.Views)
        {
            foreach (var tab in ws.Tabs)
            {
                if (tab is not WindowTab w) continue;
                if (w.Released || w.GivenBack || w.HelperStopped || w.Saved.ViaHelper) continue;
                if (w.Hwnd == IntPtr.Zero || Settings.Current.HandsOffApps.MatchesOrUnknown(w.ExeFile)) continue;
                try
                {
                    var pid = Native.GetPid(w.Hwnd);
                    if (pid == 0 || pid != w.Saved.Pid || HandsOff.LookPid(pid, w.Saved.Pid) != ZSeen.Fine) continue;
                    if (Native.IsWindow(w.Hwnd)) w.RefreshTitle();
                }
                catch (Exception) { }
            }
        }
    }

    static List<bool> Pickable(IEnumerable<SwitcherItem> items) => items.Select(it => !it.Header).ToList();

    /// The views in most-recent order; the highlighted view stays highlighted when a view is deleted.
    void RebuildCycle(List<Workspace> order)
    {
        order.RemoveAll(v => !_views.Views.Contains(v));
        if (order.Count == 0) { CloseSoon(); return; }
        var items = order.Select(ws => SwitcherItem.ForView(ws, ws == _front,
            () => { if (_views.Open(ws) == null) throw new InvalidOperationException("Open gave no window"); })).ToList();
        var at = _picked != null ? order.IndexOf(_picked) : -1;
        List.ItemsSource = items;
        List.SelectedIndex = Math.Max(0, at);
    }

    /// Alt+` again (back: Alt+Shift+`): move the highlight and show the list if it isn't yet.
    public void Step(bool back)
    {
        if (List.Items.Count == 0 || !_s.Step()) return;
        Move(back);
        if (Cycling) Reveal(fromTimer: false);
    }

    /// The row after (or before) the highlighted one, wrapping; headings are skipped.
    void Move(bool back) => List.SelectedIndex =
        TabSearch.Step(List.SelectedIndex, back ? -1 : 1, Pickable(List.Items.OfType<SwitcherItem>()));

    /// The highlight is RevealMs old, or Alt+` was pressed again (Alt is down: that press says so, even
    /// when Windows hides Alt's state).
    void Reveal(bool fromTimer)
    {
        // The timer keeps ticking until Alt can be read and trusted (CycleSession.RevealOnTimer): an
        // unconfirmed Alt may be a tap that ended over the elevated window, so it doesn't show the list.
        if (fromTimer && !_s.RevealOnTimer) return;
        _reveal?.Stop();
        if (_s.Closing || Root.Opacity > 0) return;
        if (_s.ReadsLetGo) // a missed key-up: switch rather than flash the list (after keys already in the queue)
        {
            ReleaseIfLetGo();
            return;
        }
        Root.Opacity = 1;
        _s.MarkShown();
        Appear();
    }

    /// The AltCheckMs tick (CycleSession.OnTick).
    void CheckAlt()
    {
        switch (_s.OnTick())
        {
            case CycleSession.Tick.Released: AltReleased(); break;
            case CycleSession.Tick.TapFallback:
                Store.Log($"view cycle: no foreground {CycleSession.UnknownMs} ms after the last press and Alt can't be read; switching as a tap");
                Commit();
                break;
            case CycleSession.Tick.StaleFallback:
                Store.Log($"view cycle: Alt unconfirmed and no key-up {_s.StaleLimitMs} ms after the last press"
                    + $" (list {(_s.Shown ? "shown" : "not shown")}; let go while the elevated window had the keyboard?); switching as a tap");
                Commit();
                break;
        }
        EndHold();
    }

    /// Alt let go (or Enter): switch to the highlighted view.
    void Commit()
    {
        if (_s.Closing) return;
        if (List.SelectedItem is SwitcherItem item) Pick(item);
        else CloseSoon();
    }

    /// Alt reads as up: switch, unless the keyboard went to another desktop (Win+L, a UAC prompt), where
    /// every key reads as up while it may still be held: then nothing switches behind the user's back.
    /// No foreground window at all is the secure desktop starting, or a moment mid-activation: look
    /// again on the next AltCheckMs tick, and cancel if it lasts.
    void AltReleased()
    {
        if (!_s.AltUp()) { EndHold(); return; }
        var other = Native.InputOnOtherDesktop();
        if (!other && Native.GetForegroundWindow() == IntPtr.Zero)
        {
            if (++_noForeground < NoForegroundTicks) return;
            other = true;
        }
        if (!other) { Commit(); return; }
        Store.Log("view cycle: the keyboard went to another desktop (lock screen or UAC), cancelled");
        Cancel();
    }

    /// Esc: no switch. The keyboard goes back to the window that had it (Focus has the foreground, so
    /// it may hand it on), or to the view that was in front.
    void Cancel()
    {
        if (_s.Closing) return;
        StopWatching();
        Store.Log("view cycle: cancelled");
        // Without the foreground the keyboard never left that window: leave it there.
        if (IsActive)
        {
            var back = _returnTo != IntPtr.Zero && Native.IsWindow(_returnTo) && Native.SetForegroundWindow(_returnTo);
            if (!back && _front != null)
                try { _views.Open(_front); }
                catch (Exception ex) { Store.Log($"view cycle: going back to {_front.Name} failed: {ex}"); }
        }
        CloseSoon();
    }

    void StopWatching()
    {
        _watch?.Dispose();
        _watch = null;
        _altCheck?.Stop();
        _reveal?.Stop();
    }

    void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        Rebuild();
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is not SwitcherItem item) return;
        if (_cycle != null && List.SelectedIndex < _cycle.Count) _picked = _cycle[List.SelectedIndex];
        List.ScrollIntoView(item);
        Announce.Text = item.AccessibleName;
        AutomationProperties.SetLiveSetting(Announce, AutomationLiveSetting.Polite);
        UIElementAutomationPeer.FromElement(Announce)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void Item_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as ListBoxItem)?.DataContext is SwitcherItem { Header: false } item) { e.Handled = true; Pick(item); }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var count = List.Items.Count;
        if (Cycling)
        {
            // Alt is held: WPF reports the key as System, and gives no text for it.
            switch (e.Key == Key.System ? e.SystemKey : e.Key)
            {
                case Key.Escape: Cancel(); break;
                case Key.Enter: Commit(); break;
                case Key.Down when count > 0: Move(back: false); break;
                case Key.Up when count > 0: Move(back: true); break;
                default:
                    var space = e.SystemKey == Key.Space;
                    if (TypedWithAlt(e) is { } first && _s.StartSearch(IsActive, withAlt: e.Key == Key.System, space))
                        StartSearch(space ? "" : first);
                    break;
            }
            e.Handled = true; // nothing else: Alt+keys mustn't reach WPF's menu handling
            return;
        }
        // Alt still held from the cycle: the same keys, and what the others type.
        var alt = _s.AltHeld && e.Key == Key.System;
        var key = alt ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Escape when alt: Cancel(); break; // the hook failed, or missed it
            case Key.Escape:
                CloseSoon();
                break;
            case Key.Down when count > 0: Move(back: false); break;
            case Key.Up when count > 0: Move(back: true); break;
            case Key.Enter when List.SelectedItem is SwitcherItem { Header: false } item:
                Pick(item);
                break;
            case >= Key.D0 and <= Key.D9 or >= Key.NumPad0 and <= Key.NumPad9
                when Filter.Text.Length == 0 && _mode == SwitcherMode.Views && Keyboard.Modifiers == (alt ? ModifierKeys.Alt : ModifierKeys.None):
                var digit = (key >= Key.NumPad0 ? key - Key.NumPad0 : key - Key.D0).ToString();
                if (List.Items.OfType<SwitcherItem>().FirstOrDefault(it => it.Key == digit) is { } numbered) Pick(numbered);
                break;
            case Key.Back when alt: // Alt+Backspace would undo
                System.Windows.Documents.EditingCommands.Backspace.Execute(null, Filter);
                break;
            case Key.Space when _s.SpaceHeld: break;
            default:
                if (alt) // nothing else: Alt+keys mustn't reach WPF's or Windows' menu handling
                {
                    if (TypedWithAlt(e) is { } text) Insert(text);
                    break;
                }
                base.OnPreviewKeyDown(e);
                return;
        }
        e.Handled = true;
    }

    static string? TypedWithAlt(KeyEventArgs e) =>
        e.Key == Key.System ? Hotkeys.TypedWithAlt((uint)KeyInterop.VirtualKeyFromKey(e.SystemKey)) : null;

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        var key = e.Key switch { Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, _ => e.Key };
        if (key == Key.Space) _s.SpaceUp();
        // Alt's release can come as Key.System (SystemKey Alt) or as LeftAlt/RightAlt itself, depending on
        // whether Windows sent it as WM_SYSKEYUP or WM_KEYUP: either commits when AltReleaseWatch missed it.
        // In the search it only ends AltHeld; handled, so no menu opens and the box keeps the keyboard.
        if (_s.Stepping && key is Key.LeftAlt or Key.RightAlt)
        {
            if (_s.AltUp()) { Commit(); return; }
            EndHold();
            e.Handled = true;
        }
        else base.OnPreviewKeyUp(e);
    }

    /// Runs the row while the switcher is still in front, so Focus keeps the right to bring a window
    /// forward; the window that comes up deactivates the switcher, which closes it.
    void Pick(SwitcherItem item)
    {
        if (!_s.BeginPick()) return;
        StopWatching(); // before the switch: a slow one mustn't keep the keyboard hook
        var ok = false;
        try { item.Run(); ok = true; }
        catch (Exception ex) { Store.Log($"quick switcher: {item.Kind} row failed: {ex}"); }
        finally { _s.EndPick(); }
        if (Cycling && ok) Store.Log($"view cycle: switched to {item.Label}");
        try { if (!_s.Closed) Close(); }
        catch (InvalidOperationException ex)
        {
            // Mid-close already (the switch deactivated it): it finishes on its own. Logged: a switcher
            // that never closes would swallow later presses until ViewManager starts a new one.
            Store.Log($"quick switcher: close after a {item.Kind} row failed: {ex.Message}");
        }
    }

    /// Esc, a click outside, or the hotkey again. Not from inside Deactivated or a key handler
    /// directly: WPF may still be using the window.
    /// The hook goes at once: at app exit the posted close may never run.
    public void Dismiss()
    {
        StopWatching();
        CloseSoon();
    }

    void CloseSoon()
    {
        if (!_s.BeginClose()) return;
        StopWatching();
        Dispatcher.BeginInvoke(() => { if (!_s.Closed) Close(); }, DispatcherPriority.Input);
    }
}
