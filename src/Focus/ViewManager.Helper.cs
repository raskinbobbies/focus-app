using System.Buffers.Binary;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusApp;

/// Admin windows through the admin helper (docs/ELEVATED_APPS.md, build step 3): the helper's own drop strip
/// (StripSetup), its drop events (Dropped, then Adopt), and what its other events and its end mean for tabs.
public sealed partial class ViewManager
{
    // What the last StripSetup the helper took offered, by target index: a view, or null for New view (always
    // last). Set only on its Ok, so it always matches the helper's strip.
    List<Workspace?> _helperTargets = [];
    byte[]? _helperSetup;
    long _helperSetupAt;
    bool _helperSetupSending; // a StripSetup is waiting for its reply: a drop now may name either setup
    bool _helperSetupAgain; // asked for while one was on its way: sent again once it's answered
    byte[]? _helperSetupRefused; // logged once
    string? _handsOffUnsentTold; // the Hands off entries the helper can't get, told once
    bool _helperOverflowLogged;
    // The admin window whose drag the helper's strip shows: Focus's own strip stays hidden for it.
    IntPtr _helperStrip;
    DispatcherTimer? _helperSetupTimer;

    void HookHelper()
    {
        AdminHelper.Started += orphans =>
        {
            WindowOps.HelperStarted();
            _helperSetup = null;
            _helperSetupRefused = null;
            // Sent on every change (views, settings, theme; below). The timer is a slow safety net for a change
            // with no event, and retries a refused setup every 2 s (SendStripSetupCore sets its interval).
            // Started before the first send, so a refusal of that one is retried in 2 s too.
            HelperResendIn(HelperResendSlow);
            SendStripSetup();
            _ = TakeBackAdminWindows(orphans);
            if (!orphans && WindowGuard.HiddenAdminOrphanCount is var n and > 0)
                Store.Log($"admin helper started in normal mode: {n} hidden admin windows still wait (tray: Show hidden admin windows)");
        };
        AdminHelper.Stopped += OnHelperStopped;
        AdminHelper.Events += OnHelperEvent;
        AdminHelper.ShowOrphansAsked += ShowHiddenAdminWindows;
        ViewsChanged += SendStripSetup;
        Theme.Changed += SendStripSetup;
        // The Hands off list goes with the setup (Decision 18): the helper follows no drag of a listed app.
        Settings.Current.HandsOffApps.Changed += () => Application.Current?.Dispatcher.InvokeAsync(SendStripSetup, DispatcherPriority.Background);
        // The strip's edge. Saved may come from another thread; the setup reads WPF resources and the views.
        Settings.Saved += () => Application.Current?.Dispatcher.InvokeAsync(SendStripSetup, DispatcherPriority.Background);
    }

    static readonly TimeSpan HelperResendSlow = TimeSpan.FromSeconds(30), HelperResendRefused = TimeSpan.FromSeconds(2);

    /// Retry soon after a refusal, else only the slow safety resend. Setting Interval restarts the timer;
    /// it is made (or started again) here if it isn't running, so no retry waits on Started.
    void HelperResendIn(TimeSpan t)
    {
        if (_helperSetupTimer is not { } timer)
        {
            _helperSetupTimer = new DispatcherTimer(t, DispatcherPriority.Background, (_, _) => SendStripSetup(), Application.Current.Dispatcher);
            return; // this constructor starts it
        }
        if (timer.Interval != t) timer.Interval = t;
        if (!timer.IsEnabled) timer.Start();
    }

    /// The helper's strip: the edge from settings, the cursor's monitor, theme colours, then each view (at most
    /// 15) and New view, then the Hands off list (HelperClient.HandsOffPayload). Sent only when it changed: a changed setup hides the helper's strip mid-drag. Taken
    /// only on its Ok: a refusal (or no reply) leaves _helperSetup as it was, and it's tried again in 2 s.
    async void SendStripSetup()
    {
        try { await SendStripSetupCore(); }
        catch (Exception ex) { Store.Log($"admin helper: strip setup failed: {ex.Message}"); HelperResendIn(HelperResendRefused); }
    }

    async Task SendStripSetupCore()
    {
        if (Quitting || AdminHelper.Client is not { } c) { _helperSetupTimer?.Stop(); return; }
        if (_helperSetupSending) { _helperSetupAgain = true; return; }
        var targets = Views.Take(15).Cast<Workspace?>().Append(null).ToList();
        const int Head = 20, TargetSize = 72, MaxLabel = 32;
        var list = HelperClient.HandsOffSetup(Settings.Current.HandsOffApps.Entries, out var unsent);
        var p = new byte[Head + targets.Count * TargetSize + list.Length];
        list.CopyTo(p, Head + targets.Count * TargetSize);
        string[] keys = ["Surface", "Stroke", "Subtle", "Fg", "Muted"];
        // GDI has no alpha: Subtle and Stroke are translucent (#0F000000 in the light theme), so each colour is
        // laid on Surface as Focus's own strip shows it, or the helper's rows come out black (white when dark).
        var surface = Opaque(Application.Current.TryFindResource("Surface"), Colors.White);
        for (var i = 0; i < keys.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(i * 4), Rgb(Opaque(Application.Current.TryFindResource(keys[i]), surface)));
        for (var i = 0; i < targets.Count; i++)
        {
            var t = p.AsSpan(Head + i * TargetSize, TargetSize);
            var ws = targets[i];
            var label = HelperClient.Label(ws?.Name ?? "New view", MaxLabel);
            BinaryPrimitives.WriteUInt32LittleEndian(t, Rgb(Opaque(ws == null ? Application.Current.TryFindResource("Accent") : ViewColour(ws.Colour), surface)));
            BinaryPrimitives.WriteUInt16LittleEndian(t[4..], (ushort)(ws == null ? 1 : 0)); // "+" for New view
            BinaryPrimitives.WriteUInt16LittleEndian(t[6..], (ushort)label.Length);
            for (var k = 0; k < label.Length; k++) BinaryPrimitives.WriteUInt16LittleEndian(t[(8 + k * 2)..], label[k]);
        }
        var edge = (int)Settings.Current.StripPosition;
        var key = p.Append((byte)edge).ToArray();
        if (_helperSetup != null && key.AsSpan().SequenceEqual(_helperSetup))
        {
            // Back to what the helper already has (a refused change undone): nothing to retry.
            _helperSetupRefused = null;
            HelperResendIn(HelperResendSlow);
            return;
        }
        _helperSetupSending = true;
        HelperStatus s;
        // arg bit 0: the monitor under the cursor at drag start, as Focus's own strip does (Native.WorkAreaAt).
        try { (s, _) = await c.Call(HelperOp.StripSetup, arg: 1, a: edge, b: targets.Count, payload: p); }
        finally
        {
            _helperSetupSending = false;
            // Something changed while this one was on its way: send what's current next.
            if (_helperSetupAgain)
            {
                _helperSetupAgain = false;
                Application.Current?.Dispatcher.InvokeAsync(SendStripSetup, DispatcherPriority.Background);
            }
        }
        if (AdminHelper.Client != c) return; // it stopped meanwhile; Started sends again
        if (s != HelperStatus.Ok)
        {
            if (_helperSetupRefused == null || !key.AsSpan().SequenceEqual(_helperSetupRefused))
                Store.Log($"admin helper: strip setup {s}; the helper keeps its last one, retried every 2 s");
            _helperSetupRefused = key;
            HelperResendIn(HelperResendRefused);
            return;
        }
        HelperResendIn(HelperResendSlow);
        _helperSetup = key;
        _helperSetupRefused = null;
        _helperTargets = targets;
        _helperSetupAt = Environment.TickCount64;
        var unsentKey = string.Join("\n", unsent);
        if (unsent.Count > 0 && unsentKey != _handsOffUnsentTold)
        {
            Store.Log($"admin helper: can't send these Hands off entries (too many, too long or not a plain name), so it follows no admin window: {string.Join(", ", unsent)}");
            var more = unsent.Count > 1 ? $" and {unsent.Count - 1} more" : "";
            Tell($"The Hands off entry \"{HelperClient.OneLine(unsent[0])}\"{more} can't go to the admin helper (more than 64 entries, over 63 characters, a path, or odd characters), so it holds no new admin window until you fix it in Settings → Hands off.");
        }
        _handsOffUnsentTold = unsent.Count > 0 ? unsentKey : null;
        if (Views.Count > 15 && !_helperOverflowLogged)
            Store.Log($"admin helper: strip shows the first 15 of {Views.Count} views; the rest aren't on it");
        _helperOverflowLogged = Views.Count > 15;
    }

    static object? ViewColour(string? hex)
    {
        try { return hex != null ? ColorConverter.ConvertFromString(hex) : null; }
        catch (FormatException) { return null; }
    }

    /// The colour (grey when the resource isn't one) laid on an opaque background: what it looks like there.
    internal static Color Opaque(object? o, Color under)
    {
        var c = o switch { SolidColorBrush b => b.Color, Color k => k, _ => Colors.Gray };
        byte Mix(byte top, byte bottom) => (byte)((top * c.A + bottom * (255 - c.A) + 127) / 255);
        return Color.FromRgb(Mix(c.R, under.R), Mix(c.G, under.G), Mix(c.B, under.B));
    }

    /// 0x00BBGGRR.
    internal static uint Rgb(Color c) => (uint)(c.R | c.G << 8 | c.B << 16);

    (IntPtr Hwnd, long At, bool Admin) _dragAdmin;

    /// A drag started (MOVESIZESTART): its 400 ms run from here. Cleared when the drag ends.
    void NoteHelperDrag(IntPtr hwnd) =>
        _dragAdmin = AdminHelper.Client == null || IsLiveTab(hwnd) ? default : (hwnd, Environment.TickCount64, WindowOps.NeedsHelper(hwnd));

    /// Focus's own strip waits up to 400 ms into an admin drag for the helper's (StripShown), so the two never
    /// both flash up. Not for a window that is a tab already: the helper doesn't offer those.
    bool HelperStripLikely(IntPtr hwnd)
    {
        if (AdminHelper.Client == null || IsLiveTab(hwnd)) return false;
        if (_dragAdmin.Hwnd != hwnd) _dragAdmin = (hwnd, Environment.TickCount64, WindowOps.NeedsHelper(hwnd));
        return _dragAdmin.Admin && Environment.TickCount64 - _dragAdmin.At < 400;
    }

    void OnHelperEvent(HelperEvent e, IntPtr hwnd, int value)
    {
        switch (e)
        {
            case HelperEvent.StripShown:
                _helperStrip = hwnd;
                if (_stripShown && hwnd == _dragHwnd) { _stripShown = false; _strip.Hide(); }
                break;
            case HelperEvent.Dropped:
                _helperStrip = IntPtr.Zero;
                OnHelperDropped(hwnd, value);
                break;
            case HelperEvent.RecordBusy:
                Tell("An older admin helper is still running, so Focus can't record which admin windows it holds. Restart Windows, or end the older FocusHelper.exe in Task Manager.");
                break;
            case HelperEvent.Gone or HelperEvent.ReleasedHungHost:
                // The helper dropped its record (the window went, or the HWND is now another window) or gave it
                // back (Focus's window hung): the tab goes, without a give-back of Focus's own.
                if (FindWindowTab(hwnd) is { Tab: { Released: false, Saved.ViaHelper: true } t } f)
                {
                    Store.Log($"admin tab 0x{hwnd.ToInt64():X} [{t.Process}] dropped: helper {e}");
                    t.Saved.MarkGiven();
                    ForgetWindow(f.Ws, t);
                }
                break;
        }
    }

    /// The user dropped an admin window on target index of the helper's strip: Adopt (within the helper's
    /// 5 s), then the tab, as AddWindow makes one. Every way out leaves the window either a tab or given back.
    async void OnHelperDropped(IntPtr hwnd, int index)
    {
        HelperClient? c = null;
        var what = $"admin drop 0x{hwnd.ToInt64():X}";
        try
        {
            if (Quitting || AdminHelper.Client is not { } client) return;
            c = client;
            var process = Native.GetProcessName(hwnd);
            what += $" [{process}]";
            if (!Native.IsWindow(hwnd) || !Native.IsAppWindow(hwnd) || !WindowOps.NeedsHelper(hwnd) || IsLiveTab(hwnd)) { Store.Log($"{what}: ignored"); return; }
            if (RefusalFor(hwnd, process) is { Admin: false } no) { Store.Log($"{what}: {no.Why}"); if (no.Toast) Tell(no.Why); return; }
            // A setup sent just now may have crossed the drop: its index could name another view.
            if (_helperSetupSending || index < 0 || index >= _helperTargets.Count || Environment.TickCount64 - _helperSetupAt < 1000)
            {
                Store.Log($"{what}: target {index} not current");
                Tell("Focus's views just changed. Drop it again.");
                return;
            }
            var target = _helperTargets[index];
            if (target != null && !Views.Contains(target)) { Store.Log($"{what}: its view closed"); return; }
            var made = target == null ? AddWorkspace(ShortName(Native.GetTitle(hwnd))) : null;
            var ws = made ?? target!;
            if ((HostWindowOf(ws) ?? Open(ws)) is not IViewHost host) { if (made != null) DropUnusedView(made); return; }
            var (s, _) = await c.Call(HelperOp.Adopt, hwnd, host.Handle.ToInt64(), timeoutMs: 3000);
            _attachRefusalTold = false; // set by Attach when it refuses the window and says so itself
            if (s == HelperStatus.Ok && !Quitting && HostWindowOf(ws) == host && Views.Contains(ws) && Native.IsWindow(hwnd))
                AddWindow(hwnd, ws, refusalChecked: true, viaHelper: true, manual: true, opener: TakeAdminOpener(hwnd));
            if (!IsLiveTab(hwnd))
            {
                Store.Log($"{what}: not added ({s})");
                if (!Quitting && !_attachRefusalTold) Tell($"Focus couldn't hold {process}. See debug.log.");
            }
            if (made != null) DropUnusedView(made);
        }
        catch (Exception ex) { Store.Log($"{what} failed: {ex}"); }
        finally
        {
            if (c != null)
            {
                c.ForgetDrop(hwnd); // not adopted: the drop can't be used later (Adopt used it up otherwise)
                // Adopted (or maybe, after a timeout) but no tab, whichever way out: give it back now.
                if (!IsLiveTab(hwnd) && c.Held(hwnd)) { Store.Log($"{what}: held but no tab, given back"); _ = c.Call(HelperOp.Release, hwnd); }
            }
        }
    }

    /// The helper died or closed mid-session; any program running as the user can kill it, so this is an
    /// ordinary event. A window it gave back (no longer owned by Focus) loses its tab. One still owned by
    /// Focus keeps its tab, dimmed (HelperStopped): Focus can't move, hide or give it back (UIPI) until
    /// Restart helper re-adopts it (TakeBackAdminWindows). It stays shown where it is, owned by its host.
    void OnHelperStopped()
    {
        _helperSetupTimer?.Stop();
        _helperSetup = null;
        _helperStrip = IntPtr.Zero;
        var kept = new List<WindowTab>();
        foreach (var ws in Views.ToList())
            foreach (var t in ws.Tabs.OfType<WindowTab>().Where(t => !t.Released && t.Saved.ViaHelper).ToList())
            {
                var ours = WindowOps.OwnedByFocus(t.Hwnd);
                Store.Log($"admin helper gone: 0x{t.Hwnd.ToInt64():X} [{t.Process}] {(ours ? "kept (still owned by Focus)" : "given back, tab dropped")}");
                if (ours) { kept.Add(t); t.HelperStopped = true; continue; }
                t.Saved.MarkGiven();
                ForgetWindow(ws, t);
            }
        if (Quitting || AdminHelper.Restarting) return;
        if (kept.Count == 0) Tell("The admin helper stopped.");
        else TellRestart($"The admin helper stopped. {Names(kept)} {(kept.Count == 1 ? "stays where it is" : "stay where they are")} until it runs again.");
    }

    static string Names(List<WindowTab> tabs) => tabs.Count == 1 ? tabs[0].Process : $"{tabs.Count} admin windows";

    /// A toast with Restart helper (its UAC prompt). Only ever from the user's click.
    void TellRestart(string text) => TellWith($"{text} {AdminHelper.CheckPrompt}", "Restart helper",
        () => AdminHelper.Restart((FrontWindow as IViewHost)?.Handle ?? IntPtr.Zero, TellWith));

    /// TellHelperStopped calls so far: ViewManager.PickTab tells only if showing the tab didn't already.
    int _helperTells;

    /// A dimmed admin tab was clicked. With a helper running (its Reclaim timed out or was refused), it is
    /// sent again.
    internal void TellHelperStopped(WindowTab t)
    {
        if (Quitting) return;
        _helperTells++;
        if (AdminHelper.Client is { } c) { _ = RetakeOne(c, t); return; }
        TellRestart($"The admin helper stopped, so Focus can't move or give back {t.Process}.");
    }

    async Task RetakeOne(HelperClient c, WindowTab t)
    {
        try
        {
            if (t.Released || Views.FirstOrDefault(v => v.Tabs.Contains(t)) is not { } ws) return;
            var s = await ReclaimOne(c, ws, t);
            if (s == null || Quitting) return;
            if (s != HelperStatus.Ok) { Tell($"Focus couldn't take {t.Process} back from the admin helper. See debug.log."); return; }
            HostWindowOf(ws)?.PlaceActive();
            FinishKeptPopouts();
            Tell($"{t.Process} is back in Focus.");
        }
        catch (Exception ex) { Store.Log($"admin helper: take back failed: {ex}"); }
    }

    /// An admin tab whose give-back the UI awaits before the tab goes (ViewWindow.CloseTab).
    internal static bool AwaitsGiveBack(WindowTab t) => t is { Released: false, Saved: { ViaHelper: true, Given: false } };

    /// The UI's give-back of admin windows (grey ✕, drag-out, view delete), awaited together: a tab goes
    /// only once the helper said Ok (then Release finds it given). One toast for those that stay.
    internal async Task GiveBackAdmins(IEnumerable<WindowTab> tabs)
    {
        var list = tabs.Where(AwaitsGiveBack).ToList();
        var results = await Task.WhenAll(list.Select(t => t.Saved.GiveBackAwaited()));
        var kept = new List<WindowTab>();
        for (var i = 0; i < list.Count; i++)
        {
            if (results[i] == HelperStatus.Ok) continue;
            kept.Add(list[i]);
            Store.Log($"give back 0x{list[i].Hwnd.ToInt64():X} [{list[i].Process}]: {results[i]}, tab kept");
        }
        if (kept.Count == 0 || Quitting) return;
        var why = results.First(r => r != HelperStatus.Ok);
        var stay = kept.Count == 1 ? "stays" : "stay";
        if (AdminHelper.Client == null) TellRestart($"The admin helper isn't running, so {Names(kept)} {stay} in Focus.");
        else if (why == HelperStatus.Unsent) Tell("Focus is busy with the admin helper. Try again.");
        // No reply in time (a stalled helper): still held, so a second try sends the give-back again.
        else if (why == HelperStatus.Dead) Tell($"The admin helper didn't answer, so {Names(kept)} {stay} in Focus. Try again in a moment.");
        else Tell($"The admin helper couldn't give {Names(kept)} back ({why}). See debug.log.");
    }

    /// A helper (re)started. A new helper holds nothing, so it takes back the windows a dead one left owned
    /// by Focus (Reclaim: the helper itself checks that a Focus window owns each), with the placement Focus
    /// recorded at the first adoption for the give-back. Then any pop-out kept alive for an admin window
    /// it still owned (DestroyWhenRehosted) is finished, and admin windows the last session left hidden
    /// (RestoreOrphans) are shown, in orphan mode only (the start from OfferHiddenAdminOrphans).
    /// An app put on the Hands off list while no helper ran (Decision 18) couldn't be given back then
    /// (GiveBackHandsOff kept its tab): it is taken back only to be given back right away.
    async Task TakeBackAdminWindows(bool orphans)
    {
        try
        {
            if (AdminHelper.Client is not { } c) return;
            var back = 0;
            var handsOff = false;
            var stuck = new List<WindowTab>();
            foreach (var (ws, t) in Views.SelectMany(v => v.Tabs.OfType<WindowTab>().Where(t => t.HelperStopped && !t.Released).Select(t => (v, t))).ToList())
            {
                var s = await ReclaimOne(c, ws, t);
                if (s == HelperStatus.Ok && HandsOff.Pid(t.Saved.Pid)) handsOff = true;
                else if (s == HelperStatus.Ok) back++;
                else if (s != null) stuck.Add(t);
            }
            if (handsOff) GiveBackHandsOff(heldOnly: true); // before PlaceActive: nothing else is asked for them
            foreach (var v in Views) HostWindowOf(v)?.PlaceActive();
            FinishKeptPopouts();
            if (orphans) await ShowOrphans(c);
            if (Quitting) return;
            if (stuck.Count > 0) Tell($"Focus couldn't take {Names(stuck)} back from the admin helper. See debug.log.");
            else if (back > 0) Tell(back == 1 ? "Admin helper restarted." : $"Admin helper restarted with {back} windows.");
        }
        catch (Exception ex) { Store.Log($"admin helper: take back failed: {ex}"); }
    }

    /// One dimmed tab's window back to the helper (Reclaim). Ok: held again, though its owner is left as it is
    /// unless MoveGate.TakeBack's checks pass. Null: gone or no longer owned by
    /// Focus, so its tab was dropped. Anything else: the tab stays dimmed, and a click on it tries again.
    async Task<HelperStatus?> ReclaimOne(HelperClient c, Workspace ws, WindowTab t)
    {
        var what = $"take back 0x{t.Hwnd.ToInt64():X} [{t.Process}]";
        if (!t.Saved.StillSameWindow() || !WindowOps.OwnedByFocus(t.Hwnd))
        {
            Store.Log($"{what}: gone or no longer Focus's, tab dropped");
            t.Saved.MarkGiven();
            ForgetWindow(ws, t);
            return null;
        }
        var p = t.Saved.Placement;
        Native.RECT n;
        if (t.Saved.HasPlacement && p.rcNormalPosition.Right > p.rcNormalPosition.Left && p.rcNormalPosition.Bottom > p.rcNormalPosition.Top) n = p.rcNormalPosition;
        else
        {
            // rcNormal is in workspace coordinates: the screen rect less the taskbar's offset on its monitor.
            Native.GetWindowRect(t.Hwnd, out n);
            var mi = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(Native.MonitorFromWindow(t.Hwnd, Native.MONITOR_DEFAULTTONEAREST), ref mi))
            {
                int dx = mi.rcWork.Left - mi.rcMonitor.Left, dy = mi.rcWork.Top - mi.rcMonitor.Top;
                n = new Native.RECT { Left = n.Left - dx, Top = n.Top - dy, Right = n.Right - dx, Bottom = n.Bottom - dy };
            }
        }
        var show = p.showCmd switch { Native.SW_SHOWMINIMIZED or Native.SW_SHOWMINNOACTIVE => 1, Native.SW_SHOWMAXIMIZED => 2, _ => 0 };
        var (s, _) = await c.Call(HelperOp.Reclaim, t.Hwnd, show, n.Left, n.Top, n.Right - n.Left, n.Bottom - n.Top);
        Store.Log($"{what}: {s}");
        return MoveGate.TakeBack(s, () => t.HelperStopped = false, () => (t.Released, t.GivenBack), () => ws.Tabs.Contains(t),
            () => CheckMove(t), () =>
            {
                // Its owner may still be a pop-out kept alive for it (a move that didn't take): to its view's window.
                if (HostWindowOf(ws) is IViewHost host && Native.GetWindow(t.Hwnd, Native.GW_OWNER) != host.Handle) WindowOps.SetOwner(t.Saved, host.Handle);
            }, why => Store.Log($"{what}: its owner is left as it is: {why}"));
    }

    /// Pop-outs kept (hidden) because they still owned an admin window no helper could move. Each is destroyed
    /// once no admin window is owned by it, after any Rehost from it still waiting (DestroyWhenRehosted).
    void FinishKeptPopouts()
    {
        foreach (var (w, handle) in _keptPopouts.ToList())
        {
            if (WindowOps.RehostsFrom(handle) is { Count: > 0 } moving) { _keptPopouts.Remove((w, handle)); _ = DestroyWhenRehosted(w, handle, moving); continue; }
            if (HelperHwnds().Any(h => Native.GetWindow(h, Native.GW_OWNER) == handle)) continue;
            _keptPopouts.Remove((w, handle));
            Store.Log($"view window 0x{handle.ToInt64():X}: no admin window left on it, destroyed");
            DestroyNow(w, handle);
        }
    }
    readonly List<(ViewWindow W, IntPtr Handle)> _keptPopouts = [];

    bool _showingOrphans;
    DispatcherTimer? _orphanPrune;

    /// Admin windows an earlier session left hidden and unowned (Focus died with their host minimized and the
    /// helper gone): ShowOrphan, which the helper allows only in orphan mode, in its first minute. A record goes
    /// only on Ok, or when its window is shown or gone; any other reply keeps it for the next try.
    async Task ShowOrphans(HelperClient c)
    {
        if (_showingOrphans) return;
        _showingOrphans = true;
        var shown = 0;
        var kept = new List<HelperStatus>();
        try
        {
            foreach (var w in WindowGuard.HiddenAdminOrphans())
            {
                var identity = w.CheckIdentity();
                if (identity == AttachedWindow.WindowIdentity.Different) { WindowGuard.HiddenAdminResolved(w, "gone"); continue; }
                if (identity == AttachedWindow.WindowIdentity.Unverifiable)
                {
                    Store.Log($"show orphan 0x{w.Hwnd:X}: process start time unreadable, keeping record without touching window");
                    continue;
                }
                var h = new IntPtr(w.Hwnd);
                if (Native.IsWindowVisible(h)) { WindowGuard.HiddenAdminResolved(w, "shown already"); continue; }
                var (s, _) = await c.Call(HelperOp.ShowOrphan, h);
                Store.Log($"show orphan 0x{w.Hwnd:X} [{Native.GetProcessName(h)}]: {s}{(s == HelperStatus.Ok ? "" : ", kept for another try")}");
                if (s == HelperStatus.Ok) { WindowGuard.HiddenAdminResolved(w, "shown by the admin helper"); shown++; }
                else kept.Add(s);
            }
        }
        finally { _showingOrphans = false; }
        if (Quitting) return;
        if (kept.Count > 0)
            Tell($"Focus couldn't show {(kept.Count == 1 ? "a hidden admin window" : $"{kept.Count} hidden admin windows")} ({kept[0]}). Focus asks again at its next start, or use Show hidden admin windows in its tray menu. See debug.log.");
        else if (shown > 0)
            Tell(shown == 1 ? "The hidden admin window is shown again." : $"{shown} hidden admin windows are shown again.");
    }

    /// At start, once (asked false), and on request (asked true: the tray, or Settings with a restart to warn of): admin windows an
    /// earlier session left hidden (RestoreOrphans). Offers the helper to show them, in orphan mode. A helper
    /// already running for a drop (normal mode, or orphan mode past its minute) is restarted for it, after the
    /// user's click: a running helper never shows a window it wasn't started to show.
    internal void OfferHiddenAdminOrphans(bool asked = false)
    {
        if (!asked) WatchHiddenAdmin();
        var n = WindowGuard.PruneHiddenAdmin();
        if (n == 0) { if (asked) Tell("No admin window from an earlier session is hidden now."); return; }
        if (Native.SelfElevated) { Store.Log($"hidden admin windows: {n}, not offered (Focus runs as administrator)"); return; }
        // "May": Focus can't tell a window its app hid again on purpose since (between runs) from one still left hidden.
        var text = n == 1 ? "An admin window from an earlier session may still be hidden." : $"{n} admin windows from an earlier session may still be hidden.";
        if (AdminHelper.Check() is var state && state != HelperInstall.State.Installed)
        {
            // Not installed, or an older helper (every helper bump): hidden windows have no taskbar button, so offer the
            // install or update first, then show them (the orphan-mode start asks once more).
            if (HelperInstall.OrphanInstallAction(state) is { } action)
            {
                Store.Log($"hidden admin windows: {n}, admin helper {state}: offered to {action.ToLowerInvariant()}");
                // Not counted toward MaxOffers: until the helper is updated nothing else can show them, so the record
                // keeps its 7 days, as it did before this offer existed.
                var verb = state == HelperInstall.State.Mismatch ? "Update" : "Install";
                Offer($"{text} {verb} the admin helper to show {(n == 1 ? "it" : "them")}? Approve only right after you put this build here yourself.", action, async () =>
                {
                    // Checked again at the click: Settings or a drop's offer may have installed it meanwhile.
                    var now = AdminHelper.Check();
                    string? why = null;
                    if (now != HelperInstall.State.Installed)
                    {
                        if (HelperInstall.OrphanInstallAction(now) is null) { Tell(AdminHelper.Describe(now)); return; }
                        why = await AdminHelper.Install((FrontWindow as IViewHost)?.Handle ?? IntPtr.Zero);
                    }
                    if (why != null) Tell(why); else ShowHiddenAdminWindows();
                });
                return;
            }
            Store.Log($"hidden admin windows: {n}, no admin helper installed to show them");
            Tell($"{text} Open {(n == 1 ? "it" : "them")} from {(n == 1 ? "its" : "their")} tray icon or the taskbar.");
            return;
        }
        if (asked && AdminHelper.OrphanModeOpen && AdminHelper.Client is { } c) { Store.Log("hidden admin windows: shown by the running helper (orphan mode)"); _ = ShowOrphans(c); return; }
        var it = n == 1 ? "it" : "them";
        var running = AdminHelper.Client != null;
        var held = AdminTabs();
        var restart = !running ? "" : held.Count == 0 ? " This restarts the admin helper."
            : $" This restarts the admin helper, so {Names(held)} {(held.Count == 1 ? "goes back to its app" : "go back to their apps")}.";
        Store.Log($"hidden admin windows: {n}, offered ({(running ? $"helper running, {held.Count} admin tabs" : "helper not running")}{(asked ? ", on request" : ", at start")})");
        if (!asked) WindowGuard.HiddenAdminOffered(accepted: false); // MaxOffers starts without an accept: dropped
        // The tabs this offer said would go back (none if the helper wasn't running): a click finds any other first.
        var warned = running ? held : [];
        Offer($"{text} Start the admin helper to show {it}?{restart} {AdminHelper.CheckPrompt}", running ? "Restart helper" : "Start helper", () => ShowHiddenAdminWindows(warned));
    }

    List<WindowTab> AdminTabs() => Views.SelectMany(v => v.Tabs.OfType<WindowTab>()).Where(t => t.Saved.ViaHelper && !t.Released).ToList();

    /// The user accepted (the offer's button, or Settings): the helper in orphan mode, then ShowOrphans (Started).
    /// warned: the admin tabs the offer clicked said would go back (null: no offer, as from Settings). A restart
    /// that would give back any other tab (one dropped in since, or a helper started since by a drop) is offered
    /// again first, with that said: no tab goes back without a warning naming it.
    internal void ShowHiddenAdminWindows() => ShowHiddenAdminWindows(null);

    void ShowHiddenAdminWindows(List<WindowTab>? warned)
    {
        if (Quitting) return;
        Store.Log("hidden admin windows: the user asked to show them");
        if (WindowGuard.PruneHiddenAdmin() == 0) { Tell("No admin window from an earlier session is hidden now."); return; }
        WindowGuard.HiddenAdminOffered(accepted: true);
        if (AdminHelper.OrphanModeOpen && AdminHelper.Client is { } c) { _ = ShowOrphans(c); return; }
        if (AdminHelper.Client != null && AdminTabs().Any(t => warned == null || !warned.Contains(t)))
        {
            Store.Log("hidden admin windows: a restart would give back admin tabs the offer didn't name, offered again");
            OfferHiddenAdminOrphans(asked: true);
            return;
        }
        AdminHelper.Restart((FrontWindow as IViewHost)?.Handle ?? IntPtr.Zero, TellWith, orphans: true);
    }

    /// A toast with a button on a view window, else a balloon that runs it when clicked (Focus started in the tray).
    void Offer(string text, string action, Action onAction)
    {
        if (FrontWindow != null) TellWith(text, action, onAction);
        else _tray?.Notify(text, $"here to {action.ToLowerInvariant()}", onAction, TimeSpan.FromSeconds(20), prompts: true,
            withoutClick: $"{text.Split(". ")[0]}. Show {(text.Contains("admin windows from") ? "them" : "it")} from Settings → ADMIN APPS.");
    }

    /// Every 5 s while records wait: a window shown by its app (or the user) or closed meanwhile is dropped,
    /// so a later offer never shows a window its app has hidden again on purpose.
    void WatchHiddenAdmin()
    {
        if (WindowGuard.HiddenAdminOrphanCount == 0 || _orphanPrune != null) return;
        _orphanPrune = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) =>
        {
            if (WindowGuard.PruneHiddenAdmin() > 0 || _orphanPrune == null) return;
            _orphanPrune.Stop();
            _orphanPrune = null;
        }, Application.Current.Dispatcher);
        _orphanPrune.Start();
    }

    /// Quit or logoff with no helper: an admin window still owned by Focus stays where it is once its host
    /// closes (Windows sets its owner to 0). One hidden only because its host is minimized would stay hidden,
    /// so that host is restored first, which shows its owned windows again. Each is logged. Released tabs too:
    /// Release may have been sent to a helper that died before it ran (still owned by Focus, so not given back).
    void LeaveAdminWindowsShown(string why)
    {
        if (AdminHelper.Client != null) return;
        var held = Views.SelectMany(v => v.Tabs.OfType<WindowTab>()).Where(t => t.Saved.ViaHelper && WindowOps.OwnedByFocus(t.Hwnd)).ToList();
        foreach (var t in held)
        {
            var owner = Native.GetWindow(t.Hwnd, Native.GW_OWNER);
            if (!Native.IsWindowVisible(t.Hwnd) && Native.IsIconic(owner)) Native.ShowWindow(owner, Native.SW_SHOWNOACTIVATE);
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (held.Any(t => !Native.IsWindowVisible(t.Hwnd) && Native.IsWindow(t.Hwnd)) && sw.ElapsedMilliseconds < 300) Thread.Sleep(20);
        foreach (var t in held)
            Store.Log($"{why}: 0x{t.Hwnd.ToInt64():X} [{t.Process}]: no admin helper, left {(Native.IsWindowVisible(t.Hwnd) ? "shown" : "hidden (its app's own doing)")} where it is");
    }

    /// Quit and logoff: is any helper window still owned by a Focus window?
    bool HelperWindowStillOwned() => HelperHwnds().Any(h =>
    {
        var owner = Native.GetWindow(h, Native.GW_OWNER);
        return owner != IntPtr.Zero && Native.GetPid(owner) == (uint)Environment.ProcessId;
    });

    IEnumerable<IntPtr> HelperHwnds() =>
        Views.SelectMany(v => v.Tabs.OfType<WindowTab>()).Where(t => t.Saved.ViaHelper).Select(t => t.Hwnd).ToList();
}
