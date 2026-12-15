namespace FocusApp;

/// Where a held window's writes go (docs/ELEVATED_APPS.md, build step 3). An admin window adopted by the admin
/// helper (AttachedWindow.ViaHelper) goes through the helper, because UIPI blocks Focus's own writes; every other
/// window goes straight to Win32, exactly as before. Helper calls are fire-and-forget or have a short timeout,
/// so the UI thread never waits on the helper. With the helper gone nothing is sent and the window stays as it is
/// (ViewManager.OnHelperStopped).
static class WindowOps
{
    /// An admin window only the helper can change (Focus itself isn't elevated).
    public static bool NeedsHelper(IntPtr hwnd) => !Native.SelfElevated && Native.IsElevated(Native.GetPid(hwnd));

    static HelperClient? Helper(AttachedWindow w, string what)
    {
        if (AdminHelper.Client is { } c) return c;
        // Once per helper death: a dead helper would otherwise log every layout of every admin tab. Never on
        // the crash path (WindowGuard.Releasing: no file IO there).
        if (!_goneLogged && !WindowGuard.Releasing) { _goneLogged = true; Store.Log($"admin helper gone: {what} 0x{w.Hwnd:X} not done (and any more until it restarts)"); }
        return null;
    }
    static volatile bool _goneLogged;

    /// A helper started: its first refused op is logged again.
    public static void HelperStarted() => _goneLogged = false;

    /// Make host the window's owner (Rehost: Move to view, pop out and back in). The helper's Rehost is
    /// recorded with the owner it leaves until its reply, so that owner's window isn't destroyed meanwhile
    /// (RehostsFrom).
    public static void SetOwner(AttachedWindow w, IntPtr host)
    {
        var h = new IntPtr(w.Hwnd);
        if (!w.ViaHelper) { Native.SetWindowLongPtr(h, Native.GWLP_HWNDPARENT, host); return; }
        var from = Native.GetWindow(h, Native.GW_OWNER);
        var reply = Helper(w, "rehost")?.Call(HelperOp.Rehost, h, host.ToInt64())
            ?? Task.FromResult((HelperStatus.Unsent, 0));
        if (reply.IsCompleted) return;
        lock (Rehosts) Rehosts.Add((from, h, reply));
        _ = reply.ContinueWith(_ => { lock (Rehosts) Rehosts.RemoveAll(r => r.Reply == reply); }, TaskScheduler.Default);
    }
    static readonly List<(IntPtr From, IntPtr Hwnd, Task<(HelperStatus Status, int Value)> Reply)> Rehosts = [];

    /// Helper Rehosts still waiting for their reply, of windows host owned.
    public static List<(IntPtr Hwnd, Task<(HelperStatus Status, int Value)> Reply)> RehostsFrom(IntPtr host)
    {
        lock (Rehosts) return Rehosts.Where(r => r.From == host).Select(r => (r.Hwnd, r.Reply)).ToList();
    }

    /// An admin window is never hidden: a helper that dies or hangs could never show it again, and Focus
    /// can't (UIPI), so it would be lost. It stays shown at the content area, behind the active tab (Raise);
    /// still owned by the host, so it minimises with it.
    /// Any other window is hidden only if HideRule's checks pass: except for a give-back (ReleaseHidden), only this
    /// may hide another app's window. givenBack: WindowTab.GivenBack. On the UI thread.
    public static HideEnd Hide(AttachedWindow w, Func<bool> givenBack)
    {
        var h = new IntPtr(w.Hwnd);
        var end = HideRule.Run(givenBack, w.ViaHelper, w.Pid,
            pid: () => Native.GetPid(h), seen: pid => HandsOff.LookPid(pid, w.Pid),
            // Asked only once the checks passed (never a Hands off window): a hung app's hide is posted (HungRule), and
            // remembered until a show, as the window reads visible till it lands (HidePending).
            hide: () =>
            {
                w.RaisedOverPendingHide = false;
                if (w.HidePosted = Posting(w)) Native.ShowWindowAsync(h, Native.SW_HIDE); else Native.ShowWindow(h, Native.SW_HIDE);
            },
            releasing: () => WindowGuard.Releasing, given: () => w.Given, hiddenByApp: () => w.HiddenByApp,
            showAgain: () => Native.ShowWindowAsync(h, Native.SW_SHOWNA));
        if (HideRule.LogLine(end, WindowGuard.Releasing, HideLog, Environment.TickCount64) is { } line) Store.Log(line);
        return end;
    }
    static readonly LogLimit HideLog = new(3, 600_000);

    /// To the top of the host's owned windows (the tab was just activated), above any admin window left
    /// shown behind it. The helper's Place without NOZORDER inserts after 0, which is HWND_TOP.
    /// Done once the raise has been made: at once for a local window; for an admin one, when the helper has
    /// answered a Hello sent after it (it handles requests in order; the move itself is async, so the caller
    /// allows a little more). Never faults.
    public static Task Raise(AttachedWindow w)
    {
        var h = new IntPtr(w.Hwnd);
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        if (!w.ViaHelper) { Native.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, HungRule.PlaceFlags(flags, Posting(w))); return Task.CompletedTask; }
        if (Helper(w, "raise") is not { } c || !c.Post(HelperOp.Place, h, flags)) return Task.CompletedTask;
        return c.Call(HelperOp.Hello, timeoutMs: 1000);
    }

    /// Out of minimized or maximized, so it can be laid out. The helper allows no SW_RESTORE (it activates):
    /// SW_SHOWNOACTIVATE restores without that. activate false: the same without the helper (a restore behind
    /// another Focus window, StrayRule.RestoreActivates).
    public static void Restore(AttachedWindow w, bool activate = true)
    {
        var h = new IntPtr(w.Hwnd);
        var cmd = activate ? Native.SW_RESTORE : Native.SW_SHOWNOACTIVATE;
        if (w.ViaHelper) Helper(w, "restore")?.Post(HelperOp.Show, h, a: Native.SW_SHOWNOACTIVATE);
        else if (Posting(w)) { Native.ShowWindowAsync(h, cmd); w.HidePosted = false; }
        else { Native.ShowWindow(h, cmd); w.HidePosted = false; }
    }

    /// Its calls are posted (HungRule): the app has stopped answering, or answers again since under
    /// HungRule.KeepPostingMs (PostedCalls). The Hands off check comes first: a window whose record's pid is Hands off
    /// is never asked (no new call takes its handle) and keeps the waiting call it always had.
    public static bool Posting(AttachedWindow w) =>
        !HandsOff.Pid(w.Pid) && w.Posted.Post(Native.IsHungAppWindow(new IntPtr(w.Hwnd)), Environment.TickCount64);

    /// A hide was posted and may not have landed: the window can read visible although it will hide (review-290 M1).
    /// Forgotten once its calls aren't posted any more (the hide has landed by then).
    public static bool HidePending(AttachedWindow w) => w.HidePosted && (w.HidePosted = Posting(w));

    /// Into the z-order slot right under insertAfter (zero: the top), not activated, its owner left where it is
    /// (HungRule.RaiseOverPendingHide); posted when its own calls are. Not for an admin window.
    public static void PutUnder(AttachedWindow w, IntPtr insertAfter) =>
        Native.SetWindowPos(new IntPtr(w.Hwnd), insertAfter, 0, 0, 0, 0, HungRule.PlaceFlags(
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER, Posting(w)));

    /// A show (ShowWindowAsync) that lands after any posted hide, for a window that reads visible (HungRule.NeedsShow).
    public static void ShowPosted(AttachedWindow w)
    {
        Native.ShowWindowAsync(new IntPtr(w.Hwnd), Native.SW_SHOWNA);
        w.HidePosted = false;
    }

    /// SetWindowPos without a z-order (Raise is the one with). The helper's is always async (SWP_ASYNCWINDOWPOS) and allows only
    /// NOZORDER, NOACTIVATE, NOSIZE, NOMOVE, SHOWWINDOW, HIDEWINDOW and ASYNCWINDOWPOS.
    /// True when the move was posted (HungRule): it lands later, so a read of the window now is not where it was
    /// asked to go.
    public static bool Place(AttachedWindow w, int x, int y, int cx, int cy, uint flags)
    {
        var h = new IntPtr(w.Hwnd);
        if (w.ViaHelper) { Helper(w, "place")?.Post(HelperOp.Place, h, flags & PlaceFlags, x, y, cx, cy); return false; }
        var post = Posting(w);
        Native.SetWindowPos(h, IntPtr.Zero, x, y, cx, cy, HungRule.PlaceFlags(flags, post));
        if ((flags & Native.SWP_SHOWWINDOW) != 0) w.HidePosted = false; // shows it after any posted hide
        return post;
    }
    const uint PlaceFlags = 0x1 | 0x2 | 0x4 | 0x10 | 0x40 | 0x80 | 0x4000;

    /// The helper's give-back (crop off, original owner, saved placement, shown or left hidden): the record it
    /// made at Adopt, not Focus's. Not awaited, so it is safe on any thread, the crash path included; a helper
    /// that has died gave every window back already, or Restart helper re-adopts the ones still owned by Focus.
    /// True only when the request was queued: with no helper, or a full queue, nothing was sent and the
    /// caller keeps the tab (Call returns Unsent synchronously, before its first await).
    public static bool GiveBack(AttachedWindow w, bool hidden)
    {
        if (Helper(w, "give back") is not { } c) return false;
        var h = new IntPtr(w.Hwnd);
        // A helper that doesn't hold it (its record went, or a restarted helper never adopted it): given back
        // already unless a Focus window still owns it, and then only a helper that holds it can (step 5).
        if (!c.Held(h))
        {
            var ours = OwnedByFocus(h);
            if (!WindowGuard.Releasing) // the crash handler's ReleaseRemaining: no file IO there
                Store.Log($"admin helper: give back 0x{w.Hwnd:X}: not held by the helper{(ours ? ", still owned by Focus: kept" : "")}");
            return !ours;
        }
        var t = c.Call(hidden ? HelperOp.ReleaseHidden : HelperOp.Release, h);
        return !(t.IsCompletedSuccessfully && t.Result.Status == HelperStatus.Unsent);
    }

    /// Owned by a window of this Focus process: held still, whatever the helper's state.
    public static bool OwnedByFocus(IntPtr h)
    {
        var owner = Native.GetWindow(h, Native.GW_OWNER);
        return owner != IntPtr.Zero && Native.GetPid(owner) == (uint)Environment.ProcessId;
    }
}
