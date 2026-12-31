using System.IO;

namespace FocusApp;

/// Build plan 5: reopening a closed tab (a workbook, document or email from before a restart). Only ever
/// on your click: nothing opens at start. The window that opens takes the closed tab's place.
public sealed partial class ViewManager
{
    const int ReopenWaitMs = 30_000, ReopenPollMs = 300;

    /// start: Start in a closed app window's pane (a click on its tab only looks for its window again).
    /// quiet: Resume (Decision 17): unless it is the active tab of the view on screen, the window joins hidden,
    /// in its place, and never brings the view forward.
    public async void Reopen(Workspace ws, ClosedTab tab, bool start = false, bool quiet = false)
    {
        // A missing file or email is checked again: a network drive or an Outlook store may be back.
        if (Quitting || !ws.Tabs.Contains(tab) || tab.State == ClosedState.Opening) return;
        if (tab.IsApp) { ReopenApp(tab, start); return; }
        tab.State = ClosedState.Opening;
        try
        {
            await Task.Yield(); // after the click that asked for it has finished
            var hwnd = tab.IsEmail ? await OpenEmail(tab) : await OpenFile(tab);
            // The view it is in now: it may have been moved meanwhile (removed: the window stays on the desktop).
            if (hwnd != IntPtr.Zero && Native.IsWindow(hwnd) && !Quitting && ViewHolding(tab) is { } now)
                JoinAt(now, tab, hwnd, quiet);
        }
        catch (Exception ex) { Store.Log($"reopen \"{tab.Title}\": {ex.GetType().Name}: {ex.Message}"); }
        if (tab.State == ClosedState.Opening) tab.State = ClosedState.Ready; // still here: it never opened
    }

    /// Outlook opens the email by its EntryId. Outlook must already run: Focus never starts it.
    async Task<IntPtr> OpenEmail(ClosedTab tab)
    {
        if (FindMailTab(t => t.MailEntryId == tab.EntryId) is { } open) return open.Tab.Hwnd; // already a tab elsewhere
        if (tab.LiveGivenBack(h => FindWindowTab(h) != null) is { } back) return back; // Park gave it back (Decision 17)
        if (_outlook is not { IsConnected: true } svc) { tab.State = ClosedState.NoOutlook; return IntPtr.Zero; }
        IntPtr hwnd;
        try
        {
            // The tab stays on Starting until Outlook answers; its window then joins as always (review-293 S1).
            hwnd = await OpenTellingIfSlow(svc, tab.EntryId!, tab.StoreId!, () =>
            {
                Store.Log("[outlook] reopen: no answer in time, still waiting");
                if (ViewHolding(tab) is { } v) HostWindowOf(v)?.ShowToast(NotAnswering);
            });
        }
        catch (Exception ex)
        {
            Store.Log($"[outlook] reopen: {ex.GetType().Name}: {ex.Message}");
            tab.State = svc.IsConnected ? ClosedState.Missing : ClosedState.NoOutlook;
            return IntPtr.Zero;
        }
        if (hwnd == IntPtr.Zero) { tab.State = ClosedState.Missing; return IntPtr.Zero; }
        // The title comes a moment after the window, and an untitled Outlook window isn't taken for an email.
        for (var i = 0; i < 20 && Native.IsWindow(hwnd) && Native.GetTitle(hwnd).Length == 0; i++) await Task.Delay(100);
        return hwnd;
    }

    /// Excel or Word opens the file; then wait for its window (title first, then the path Excel or Word
    /// reports for it, so another file with the same name never takes the tab).
    async Task<IntPtr> OpenFile(ClosedTab tab)
    {
        var path = tab.Path!;
        if (Views.SelectMany(v => v.Tabs.OfType<WindowTab>())
                .FirstOrDefault(t => !t.Released && Native.IsWindow(t.Hwnd) && SamePath(t.FilePath, path)) is { } live)
            return live.Hwnd; // already a tab in some view: it moves here
        if (tab.LiveGivenBack(h => FindWindowTab(h) != null) is { } back) return back; // Park gave it back (Decision 17)
        // Only Office files and https links are handed to Excel or Word (checked before touching the path,
        // so a crafted entry never makes Focus probe a share).
        if (!OfficeDocs.CanOpen(path, tab.App))
        {
            Store.Log($"reopen refused, not an Office file: {path}");
            tab.State = ClosedState.Missing;
            return IntPtr.Zero;
        }
        if (!OfficeDocs.IsUrl(path) && !await Task.Run(() => File.Exists(path))) { tab.State = ClosedState.Missing; return IntPtr.Zero; }
        if (!OfficeDocs.Launch(path, tab.App)) { tab.State = ClosedState.Missing; return IntPtr.Zero; }
        var name = Path.GetFileNameWithoutExtension(OfficeDocs.NameOf(path));
        var tried = new Dictionary<IntPtr, string>(); // window → the title it had when its path didn't match
        var hung = new HashSet<IntPtr>(); // its path read timed out: not asked again, so stuck threads don't pile up
        var start = Environment.TickCount64;
        while (Environment.TickCount64 - start < ReopenWaitMs && tab.State == ClosedState.Opening && !Quitting
               && ViewHolding(tab) != null) // removed meanwhile: stop looking
        {
            await Task.Delay(ReopenPollMs);
            foreach (var (h, title, process) in Native.ListAppWindows(IntPtr.Zero))
            {
                if (!process.Equals(tab.App, StringComparison.OrdinalIgnoreCase)
                    || !title.Contains(name, StringComparison.OrdinalIgnoreCase)
                    || hung.Contains(h) || tried.TryGetValue(h, out var was) && was == title) continue;
                var (p, timedOut) = await OfficeDocs.ReadAsync(h, process);
                if (timedOut) { hung.Add(h); continue; }
                if (SamePath(p, path)) return h;
                // Only a known, different file rules the window out for this title; no answer (still loading,
                // Protected View, busy) is asked again on the next poll.
                if (p != null) tried[h] = title;
            }
        }
        return IntPtr.Zero; // still opening (a sign-in, a "repair?" prompt): the tab stays, ready to try again
    }

    Workspace? ViewHolding(TabBase tab) => Views.FirstOrDefault(v => v.Tabs.Contains(tab));

    static bool SamePath(string? a, string b) =>
        a != null && string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// The reopened window joins ws (from another view, if it was a tab there) and takes the closed tab's place.
    void JoinAt(Workspace ws, ClosedTab tab, IntPtr hwnd, bool quiet = false)
    {
        var manual = !quiet; // you opened it: Resume and Park reopen quietly
        var was = FindWindowTab(hwnd)?.Ws; // already a tab in another view: it moves, and its category with it
        var host = HostOf(ws);
        var hostShows = ShownRules.HostShows(host, ws, tab);
        var wasActive = ShownRules.Shows(ws, tab) || hostShows;
        quiet &= !(wasActive && IsShowing(ws)); // a slow window never pulls you back to a view you left
        using (_tabHistory.BeginNavigating())
            AddWindow(hwnd, ws, tagEmail: false, area: tab.Area, quiet: quiet, cause: "reopened", manual: manual); // an email is tagged below, with the move's untag on the same item
        if (FindWindowTab(hwnd) is not { } f || f.Ws != ws || !ws.Tabs.Contains(tab)) return;
        if (was == null) f.Tab.TabId = tab.TabId;
        if (tab.GlobalPin) f.Tab.GlobalPin = true;
        if (tab.IsEmail)
        {
            (f.Tab.MailEntryId, f.Tab.MailStoreId) = (tab.EntryId, tab.StoreId);
            // The view it was a live tab in, and the one it was moved from while closed and offline.
            TagReopened(ws, f.Tab, [was != null && was != ws ? Key(was) : null, tab.UntagViewId]);
        }
        else f.Tab.FilePath ??= tab.Path;
        var at = ws.Tabs.IndexOf(tab);
        f.Tab.Area = tab.Area;
        ShownRules.Back(ws, f.Tab, tab.PaneId); // the closed tab's pane, else the first
        // Another pane that showed the closed tab shows the window now (before the removal forgets the entry).
        var otherPane = ShownRules.ShowsInOtherPane(ws, tab);
        if (!f.Tab.PoppedOut) ShownRules.ReplaceShown(null, ws.PaneShown, tab, f.Tab);
        var clearClosed = f.Tab.PoppedOut && host != null && host.CurrentView == ws && ShownRules.HostShows(host, ws, tab);
        if (clearClosed) host!.TabGone(ws, tab);
        else
        {
            HostOf(ws)?.TabRemoving(tab);
            ws.Tabs.Remove(tab);
        }
        var now = ws.Tabs.IndexOf(f.Tab);
        if (now >= 0 && at < ws.Tabs.Count && now != at) ws.Tabs.Move(now, at);
        if (quiet && wasActive && !f.Tab.PoppedOut)
        {
            if (!otherPane) ws.ActiveTab = f.Tab; // shown when you come back to the view
            if (hostShows) ShowRestored(host!, ws, f.Tab, "restore");
            if (!hostShows || !host!.IsShown) HideWindow(f.Tab);
        }
        if (clearClosed && !quiet) host!.ShowPopped(f.Tab, front: true);
        if (quiet) HideStrays("restore");
        PopOutAgain(ws, f.Tab, tab.Pop);
        if (tab.IsEmail) MailChanged?.Invoke(ws); // it leaves "In Outlook" now that it's open
        if (f.Tab.GlobalPin) NotifyGlobalPinsChanged();
        Save();
        Store.Log($"reopened \"{tab.Title}\" in \"{ws.Name}\"");
    }

    /// A reopened email gets ws's category, and the views in untag (null entries skipped) lose theirs, on the
    /// open item. One call per view to untag (the add is repeated, which changes nothing).
    async void TagReopened(Workspace ws, WindowTab win, string?[] untag)
    {
        // Off: reopens with its saved ids, no tag. A pending untag goes with the greyed tab, as when not connected.
        if (_outlook is not { IsConnected: true } svc || !CategoryWritesOn) return;
        var views = untag.OfType<string>().Where(k => k != Key(ws)).Distinct().ToList();
        foreach (var u in views.Count == 0 ? [null] : views.Cast<string?>())
        {
            try { await svc.TagInspectorAsync(Key(ws), win.Hwnd, u); }
            catch (Exception ex) { Store.Log($"[outlook] tag reopened: {ex.GetType().Name}: {ex.Message}"); }
        }
        foreach (var old in Views.Where(v => views.Contains(Key(v)) && IsShowing(v))) RefreshMail(old, force: true);
        RefreshMail(ws, force: true);
    }

    /// A closed email moved views: the old view's category comes off now if Outlook is connected; otherwise
    /// the tab remembers it (saved) and it comes off when the email is opened. Its new view's category is
    /// added when it opens (TagReopened).
    async void MoveClosedEmail(ClosedTab tab, Workspace from, Workspace to)
    {
        if (!CategoryWritesOn) return; // off: no Outlook call, and UntagViewId is neither set nor cleared
        var old = tab.UntagViewId ?? Key(from); // the view whose category it still carries
        tab.UntagViewId = null;
        if (old == Key(to)) return; // back in the view it is tagged for
        tab.UntagViewId = old; // kept (and saved) until Outlook has taken the category off
        if (_outlook is not { IsConnected: true } svc) return;
        try
        {
            await svc.UntagAsync(old, tab.EntryId!, tab.StoreId!);
            if (tab.UntagViewId == old) { tab.UntagViewId = null; Save(); } // not moved again meanwhile
        }
        catch (Exception ex) { Store.Log($"[outlook] untag moved email: {ex.GetType().Name}: {ex.Message}"); }
        if (IsShowing(from)) RefreshMail(from, force: true);
    }

    /// Trims any global pins beyond GlobalPinRules.MaxPins (e.g. a hand-edited workspaces.json or restored view).
    /// When <paramref name="trimLast"/> is set (Undo restore), existing pins in other views stay intact and excess on <paramref name="trimLast"/> is trimmed.
    internal void EnforceGlobalPinCap(Workspace? trimLast = null)
    {
        var views = trimLast != null && Views.Contains(trimLast)
            ? Views.Where(v => v != trimLast).Append(trimLast)
            : Views;
        var trimmed = GlobalPinRules.EnforceCap(views.SelectMany(OrderedViewTabs), t => t.GlobalPin, (t, pin) => t.GlobalPin = pin);
        if (trimmed > 0)
        {
            Store.Log($"global pins: trimmed {trimmed} excess pin(s) above {GlobalPinRules.MaxPins}");
            NotifyGlobalPinsChanged();
        }
    }
}
