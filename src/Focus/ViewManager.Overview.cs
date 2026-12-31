using System.Collections.Specialized;
using System.Windows;
using System.Windows.Threading;

namespace FocusApp;

/// Opening and leaving the overview (fractal PR 9a), and the last-seen pictures it shows (LastSeen).
/// When pictures are taken: each time the overview opens (LastSeen.OverviewOpening, the tabs on screen then), and,
/// only while Settings → Overview shortcut (Alt+Q) is on and the overview has been opened in this run, at most once a
/// minute per tab on screen in the view in front, while no tab is dragged and the overview is closed (RefreshLastSeen).
/// Hands off windows never: LastSeen's gate comes first.
public sealed partial class ViewManager
{
    /// Checks the refresh more often than its minute, so a tick a little early doesn't put it off a whole minute.
    readonly DispatcherTimer _lastSeenTimer = new() { Interval = TimeSpan.FromMilliseconds(LastSeenRules.PeriodMs / 4) };
    /// The overview has been opened this run: background pictures only from then on (OverviewKeys.BackgroundCaptures).
    bool _overviewOpened;

    void StartOverview()
    {
        _lastSeenTimer.Tick += (_, _) => RefreshLastSeen();
        foreach (var ws in Views) ws.Tabs.CollectionChanged += TabsForLastSeen;
        Views.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Move) return;
            foreach (var ws in e.NewItems?.Cast<Workspace>() ?? []) ws.Tabs.CollectionChanged += TabsForLastSeen;
            foreach (var ws in e.OldItems?.Cast<Workspace>() ?? [])
                { ws.Tabs.CollectionChanged -= TabsForLastSeen; ForgetSoon(ws.Tabs.OfType<WindowTab>().Select(t => t.Hwnd).ToList()); }
        };
        Settings.ReadLateMerged += () => Application.Current?.Dispatcher.BeginInvoke(ApplyOverviewSetting);
        LastSeen.Captured += OnLastSeenCaptured;
        Application.Current.Exit += (_, _) =>
        {
            _lastSeenTimer.Stop();
            LastSeen.Captured -= OnLastSeenCaptured;
        };
        ApplyOverviewSetting();
    }

    void OnLastSeenCaptured(IntPtr hwnd)
    {
        if (Quitting) return;
        if (FindWindowTab(hwnd) is { Ws: { } ws })
            _main?.InvalidateTaskbarView(ws);
    }

    /// Re-evaluates whether the background LastSeen refresh timer should run (e.g. when taskbar tabs activate/deactivate).
    internal void SyncLastSeenTimer() => ApplyOverviewSetting();

    /// Settings → Overview shortcut (Alt+Q): false if it couldn't be saved (it still applies until Focus quits).
    public bool SetOverviewShortcut(bool on)
    {
        Settings.Current.OverviewShortcut = on;
        ApplyOverviewSetting();
        return Settings.Current.Save();
    }

    void ApplyOverviewSetting()
    {
        var on = Settings.Current.OverviewShortcut;
        _hotkeys?.SetOverviewOn(on);
        _lastSeenTimer.IsEnabled = OverviewKeys.BackgroundCaptures(on, _overviewOpened, _main?.HasTaskbarTabs == true) && !Quitting;
    }

    /// A tab left its view: its picture goes, unless it only moved to another view (looked at once the move is done).
    void TabsForLastSeen(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace)
            ForgetSoon(e.OldItems?.OfType<WindowTab>().Select(t => t.Hwnd).ToList() ?? []);
    }

    void ForgetSoon(List<IntPtr> hwnds) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        foreach (var h in hwnds) if (FindWindowTab(h) == null) LastSeen.Forget(h);
    });

    /// The throttled refresh (LastSeen.Refresh decides per tab). Runs while overview background captures or multi-view taskbar tabs are active.
    void RefreshLastSeen()
    {
        if (!OverviewKeys.BackgroundCaptures(Settings.Current.OverviewShortcut, _overviewOpened, _main?.HasTaskbarTabs == true) || Quitting) { _lastSeenTimer.Stop(); return; }
        if (OverviewWindow.Current != null) return;
        var fg = Native.GetForegroundWindow();
        var front = FindWindowTab(fg)?.Ws;
        foreach (var ws in Views)
        {
            if (HostOf(ws) is not { } host) continue;
            var inFront = ws == front || (fg == host.Handle && host.CurrentView == ws);
            foreach (var t in ws.Tabs.OfType<WindowTab>().Where(t => OnScreen(ws, t)).ToList())
                LastSeen.Refresh(t, host.Handle, inFront, _dragHwnd != IntPtr.Zero, () => OnScreen(ws, t));
        }
    }

    /// Right before a view's windows hide on a view switch: snapshot its visible tabs (behind LastSeen's gate and
    /// throttle, non-blocking) so hidden views already have a preview the first time the overview opens.
    internal void CaptureLeaving(Workspace ws)
    {
        if (Quitting || OverviewWindow.Current != null) return;
        if (HostOf(ws) is not { } h) return;
        var onScreen = ws.Tabs.OfType<WindowTab>().Where(t => OnScreen(ws, t)).ToList();
        if (onScreen.Count > 0) LastSeen.ViewLeaving(onScreen, h.Handle, _dragHwnd != IntPtr.Zero, t => FindWindowTab(t.Hwnd)?.Tab == t);
    }

    /// Alt+Q, the chrome and pill buttons, Ctrl+wheel over a tab strip: opens the overview over the view window in
    /// front, or closes it if it's open. Never over a Hands off or unknown app in front (only its pid and exe name
    /// are looked at, as for Alt+`).
    public void ToggleOverview(string how)
    {
        if (OverviewWindow.Current is { } open)
        {
            if (!open.Leaving) open.Close();
            return;
        }
        if (Quitting || Views.Count == 0) return;
        var fg = Native.GetForegroundWindow();
        var pid = fg == IntPtr.Zero ? 0u : Native.GetPid(fg);
        var own = pid == (uint)Environment.ProcessId;
        var seen = fg == IntPtr.Zero || own ? (ZSeen?)ZSeen.Fine : HandsOff.LookPid(pid, HeldPids().GetValueOrDefault(fg));
        if (!OverviewKeys.MayOpen(fg == IntPtr.Zero, own, seen))
        {
            Store.Log($"overview ({how}) not opened: a Hands off or unknown app is in front");
            return;
        }
        _switcher?.Dismiss();
        var host = FrontWindow ?? (Views.FirstOrDefault() is { } first ? Open(first, "overview") : null);
        if (host == null) return;
        if (host.WindowState == WindowState.Minimized) host.WindowState = WindowState.Normal;
        var shown = new HashSet<TabBase>();
        foreach (var ws in Views)
        {
            var onScreen = ws.Tabs.OfType<WindowTab>().Where(t => OnScreen(ws, t)).ToList();
            shown.UnionWith(onScreen);
            if (onScreen.Count > 0 && HostOf(ws) is { } h) LastSeen.OverviewOpening(onScreen, h.Handle, t => OnScreen(ws, t));
        }
        Store.Log($"overview opened ({how})");
        _overviewOpened = true;
        ApplyOverviewSetting();
        OverviewWindow.Open(host, Views, ((IViewHost)host).CurrentView, shown.Contains, (ws, pane) =>
        {
            // Landed on a pane (9b): that view, then that pane focused in its window.
            if (Views.Contains(ws) && Open(ws, "overview") is { } w && pane is { } p) w.LandOnPane(p);
        }, (ws, tab) => PickTab(ws, tab, "overview"), CloseViewNow);
    }
}
