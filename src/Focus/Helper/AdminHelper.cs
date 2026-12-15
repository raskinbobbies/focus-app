using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using static FocusApp.HelperInstall;

namespace FocusApp;

/// The admin helper as the rest of Focus sees it (docs/ELEVATED_APPS.md, step 2): the install offer and the
/// per-session start when an admin window is dropped on the strip, and Install/Update/Remove in settings.
/// Every prompt follows a click or drop by the user, and only one runs at a time. UI thread only.
static class AdminHelper
{
    public delegate void Tell(string text, string? action = null, Action? onAction = null);

    static HelperClient? _client;
    static bool _busy;
    /// The helper exited 22 (NotParent) after an approved prompt: runas didn't record Focus as its parent, so
    /// every further prompt this session would fail the same way. No more starts until Focus restarts.
    static bool _parentFailed;
    const string ParentFailed = "Admin helper couldn't start (parent check), see debug.log.";

    /// The everyday prompt is unsigned ("publisher unknown"), so a copied one looks the same: say what to check.
    public static string CheckPrompt => $"Windows will ask: check that it says {InstalledExe} (Show more details).";

    static AdminHelper() =>
        HelperInstall.Log = s => Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Store.Log(s));

    /// The running helper, for step 3's routing.
    public static HelperClient? Client => _client is { Alive: true } c ? c : null;

    public static State Check()
    {
        var s = HelperInstall.Check(out var why);
        if (why != null) Store.Log($"admin helper: {s}: {why}");
        return s;
    }

    /// An admin window was dropped on Focus's strip. Offers the install, or starts the helper (its prompt).
    /// False: nothing to offer (running already, or no helper in this build), so the plain refusal stands.
    public static bool OnAdminDrop(string process, IntPtr owner, Tell tell)
    {
        if (Native.SelfElevated || Client != null) return false;
        if (_busy) { tell("Focus is waiting for the admin helper."); return true; }
        if (_parentFailed) { tell(ParentFailed); return true; }
        switch (Check())
        {
            case State.NotInstalled:
                tell($"{process} runs as administrator. To hold it, Focus installs a small helper in Program Files.", DropAction(State.NotInstalled), async () =>
                {
                    // Checked again at the click: another offer or Settings may have installed it meanwhile.
                    if (Check() is var now && now != State.NotInstalled) { Store.Log($"admin helper: install offer clicked, not needed now: {now}"); tell(Describe(now)); return; }
                    tell(await Install(owner) ?? $"Admin helper installed. Drag {process} onto the strip again.");
                });
                return true;
            case State.Mismatch:
                // Update, not Remove (DropAction): Install overwrites the old copy, one prompt, then the drop again.
                tell($"{process} runs as administrator. The admin helper doesn't match this build: update it to hold it? Approve only right after you put this build here yourself.", DropAction(State.Mismatch), async () =>
                {
                    // Checked again at the click: never a second update, or one of a helper updated meanwhile.
                    if (Check() is var now && now != State.Mismatch) { Store.Log($"admin helper: update offer clicked, not needed now: {now}"); tell(Describe(now)); return; }
                    tell(await Install(owner) ?? $"Admin helper updated. Drag {process} onto the strip again.");
                });
                return true;
            case State.Unsafe:
                tell("The admin helper's folder isn't safe to use, so Focus won't use it. See debug.log.");
                return true;
            case State.Installed:
                tell($"{process} runs as administrator. Start the admin helper? {CheckPrompt}", DropAction(State.Installed), () => _ = Start(process, owner, tell));
                return true;
            default:
                return false;
        }
    }

    /// Restart helper (docs/ELEVATED_APPS.md, step 5): the helper died with windows still owned by Focus, or
    /// the last session left admin windows hidden. Started then takes those windows back (ViewManager).
    /// Only from a click by the user, as every prompt.
    /// orphans: from the offer to show admin windows an earlier session left hidden (the helper's orphan mode,
    /// the only one in which it runs ShowOrphan). A helper already running (started for a drop, or in orphan
    /// mode past its minute) is stopped first, which gives its windows back, then started again in orphan mode.
    public static void Restart(IntPtr owner, Tell tell, bool orphans = false)
    {
        if (Native.SelfElevated || (Client != null && !orphans)) return;
        if (_busy) { tell("Focus is waiting for the admin helper."); return; }
        if (_parentFailed) { tell(ParentFailed); return; }
        var s = Check();
        if (s == State.Installed) { _ = Client != null ? RestartForOrphans(owner, tell) : Start(null, owner, tell, orphans); return; }
        Store.Log($"admin helper: not started{(orphans ? " (orphan mode)" : "")}: {s}");
        tell(s == State.NotInstalled ? "The admin helper isn't installed any more. Install it in Settings." : Describe(s));
    }

    /// Settings' Start admin helper: the same start, prompt and CheckPrompt as a drop's Start offer.
    /// Only from the user's click there, as every prompt.
    public static Task StartFromSettings(IntPtr owner, Tell tell)
    {
        if (Native.SelfElevated || Client != null) return Task.CompletedTask;
        if (_busy) { tell("Focus is waiting for the admin helper."); return Task.CompletedTask; }
        if (_parentFailed) { tell(ParentFailed); return Task.CompletedTask; }
        var s = Check();
        if (s != State.Installed) { Store.Log($"admin helper: not started from Settings: {s}"); tell(Describe(s)); return Task.CompletedTask; }
        Store.Log("admin helper: start asked in Settings");
        return Start(null, owner, tell);
    }

    /// Stops the running helper (it gives every window back and exits on the closed pipe, keeping its record of
    /// held windows), then starts one in orphan mode. Restarting: Stopped's handler says nothing meanwhile.
    static async Task RestartForOrphans(IntPtr owner, Tell tell)
    {
        if (_busy || _client is not { } c) return;
        _busy = true;
        Restarting = true;
        try
        {
            Store.Log("admin helper: stopping it to start again in orphan mode");
            _client = null;
            _orphansSince = 0;
            c.Dispose();
            await Task.WhenAny(c.Ended, Task.Delay(3000));
            Stopped?.Invoke(); // its tabs: given back (or dimmed while still owned, taken back once it runs again)
        }
        finally { _busy = false; Restarting = false; }
        await Start(null, owner, tell, orphans: true);
    }

    /// A running helper stopped by RestartForOrphans, until Stopped's handlers ran.
    public static bool Restarting { get; private set; }

    /// The running helper is in orphan mode, early enough for ShowOrphan (the helper allows 60 s from its own
    /// start, a little before Focus's connect: 45 s leaves room for the replies).
    public static bool OrphanModeOpen => Client != null && _orphansSince != 0 && Environment.TickCount64 - _orphansSince < 45_000;
    static long _orphansSince;

    /// Settings' Show hidden admin windows: ViewManager shows them (ShowHiddenAdminWindows).
    public static event Action? ShowOrphansAsked;
    public static void AskShowOrphans() => ShowOrphansAsked?.Invoke();

    /// process: the admin app just dropped, or null for Restart helper.
    static async Task Start(string? process, IntPtr owner, Tell tell, bool orphans = false)
    {
        if (_busy || _parentFailed || Client != null) return; // the toast's Start may be clicked late
        _busy = true;
        try
        {
            var pipe = RandomNumberGenerator.GetHexString(32); // 128 bits
            var (o, p, why) = await OffUi(() => HelperInstall.Start(pipe, owner, orphans), (Outcome.Failed, null, null));
            if (orphans) Store.Log($"admin helper: orphan-mode start: {o}{(why != null ? $" ({why})" : "")}");
            if (o == Outcome.Declined)
            {
                tell(process == null ? "The admin helper didn't start: Focus needs your permission for it." : $"{process} runs as administrator. Focus needs your permission to hold it.");
                return;
            }
            if (o != Outcome.Ok) { tell(why ?? "Couldn't start the admin helper."); return; }
            HelperClient.LastExit = -1;
            var c = await OffUi(() => HelperClient.Connect(pipe, p!), null);
            if (c == null)
            {
                if (orphans) Store.Log("admin helper: orphan-mode start: didn't connect");
                _parentFailed |= HelperClient.LastExit == 22;
                tell(_parentFailed ? ParentFailed : "The admin helper didn't start. See debug.log.");
                return;
            }
            _client = c;
            _orphansSince = orphans ? Environment.TickCount64 : 0;
            var ui = Application.Current.Dispatcher;
            c.Event += (e, h, v) => ui.BeginInvoke(() => { if (_client == c) Events?.Invoke(e, h, v); });
            _ = c.Ended.ContinueWith(_ => ui.BeginInvoke(() =>
            {
                if (_client != c) return; // stopped on purpose (Remove, Quit)
                _client = null;
                Stopped?.Invoke();
            }), TaskScheduler.Default);
            Started?.Invoke(orphans); // takes back windows a dead helper left owned by Focus (Restart helper)
            if (process != null) tell("Helper started. Drop it again to add it."); // memory first-admin-drop: the helper must see the drop itself
        }
        finally { _busy = false; }
    }

    /// The helper's events, on the UI thread. Started: connected (send it the strip), with true in orphan mode.
    /// Stopped: it died or closed the pipe mid-session (not when Focus stopped it).
    public static event Action<HelperEvent, IntPtr, int>? Events;
    public static event Action<bool>? Started;
    public static event Action? Stopped;

    /// Quit or logoff, before any host window closes (an owner's end would take its owned windows with it):
    /// the helper gives every window back, then closes. Up to waitMs for the reply, then up to waitMs more
    /// for stillOwned (any helper window still owned by Focus) to turn false. UI thread, bounded.
    public static void LetGo(Action<string> log, Func<bool> stillOwned, int waitMs = 1000)
    {
        if (_client is not { } c) return;
        _client = null;
        var reply = c.Call(HelperOp.ReleaseAll, timeoutMs: waitMs);
        // Call never captures the UI thread's context (ConfigureAwait(false)), so this wait can't deadlock.
        var (s, _) = reply.Wait(waitMs + 500) ? reply.Result : (HelperStatus.Dead, 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (s == HelperStatus.Ok && stillOwned() && sw.ElapsedMilliseconds < waitMs) Thread.Sleep(20);
        log($"admin helper: ReleaseAll {s}; {(stillOwned() ? "a window is still owned by Focus" : "every window given back")}");
        c.Dispose();
    }

    /// Install or update (the Windows Command Processor prompt). Null when installed, else what to tell the user.
    public static Task<string?> Install(IntPtr owner) => Prompted(() => HelperInstall.Install(owner));

    /// Remove (the cmd prompt). Stops this session's helper first, so its exe isn't in use.
    public static Task<string?> Remove(IntPtr owner) => Prompted(() => HelperInstall.Remove(owner), stopFirst: true);

    /// An Install, Update or Remove finished (from Settings or a drop's offer), whatever its outcome:
    /// an open Settings shows the new state.
    public static event Action? InstallChanged;

    static async Task<string?> Prompted(Func<(Outcome, string?)> run, bool stopFirst = false)
    {
        if (_busy) return "Focus is waiting for the admin helper.";
        _busy = true;
        try
        {
            if (stopFirst && _client is { } c)
            {
                _client = null;
                c.Dispose(); // the helper gives windows back and exits on the closed pipe
                await Task.WhenAny(c.Ended, Task.Delay(3000));
                Stopped?.Invoke(); // its tabs: given back
            }
            var (o, why) = await OffUi(run, (Outcome.Failed, "Something went wrong. See debug.log."));
            return o == Outcome.Ok ? null : why;
        }
        finally { _busy = false; InstallChanged?.Invoke(); }
    }

    /// ShellExecuteEx needs COM (an STA thread), and a UAC prompt must not freeze Focus's windows.
    /// Never throws: onError stands in for a failure (logged).
    static Task<T> OffUi<T>(Func<T> f, T onError)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { done.SetResult(f()); }
            catch (Exception e) { HelperInstall.Log($"admin helper: {e.GetType().Name}: {e.Message}"); done.SetResult(onError); }
        }) { IsBackground = true, Name = "Admin helper prompt" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    /// The settings page's line for a state.
    public static string Describe(State s) => s switch
    {
        State.NotInstalled => "Focus can hold apps that run as administrator with a small helper in Program Files. Installing it shows a Windows Command Processor (Microsoft Windows) prompt: approve it only right after you put this build here yourself.",
        State.Installed => $"The admin helper is installed. The first admin window you drag in each session asks to start it, or start it here. {CheckPrompt}",
        State.Mismatch => "The installed admin helper doesn't match this build. Update it (only right after you put this build here yourself) or remove it.",
        State.Unsafe => $"{InstallDir} isn't safe to use (a link, a folder Focus could change, or files other than the helper in it), so Focus won't use it. Remove it by hand. See debug.log.",
        _ => "This build has no admin helper.",
    };
}
