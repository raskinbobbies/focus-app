using Microsoft.Web.WebView2.Core;

namespace FocusApp;

/// Decision 17: Park puts a whole view to sleep and Resume brings it back as it was. Park closes only what
/// Focus can rebuild exactly: saved workbooks and documents and opened emails become greyed closed tabs
/// (ClosedTab, Parked). Web pages stay as they are, suspended. Everything else stays held, hidden and
/// throttled (Efficiency: a parked view is a hidden one). Opening a parked view in any way resumes it.
public sealed partial class ViewManager
{
    const int ParkAskMs = 5_000, ParkCloseMs = 10_000;
    /// Windows Park asked to close, each with the closed tab that takes its place once it is gone
    /// (ForgetWindow). Kept until the window goes or is given back: it never loses its tab.
    readonly Dictionary<IntPtr, ClosedTab> _parkClosing = new();
    /// Each view's latest Park or Resume: an older Park run stops (its "saved" answers may be stale).
    readonly Dictionary<Workspace, int> _parkRun = new();

    public bool CanPark(Workspace ws) =>
        !Quitting && Views.Contains(ws) && ParkRule.CanPark(ws.Parked, Views.Count(v => v != ws && !v.Parked));

    int NextParkRun(Workspace ws) => _parkRun[ws] = _parkRun.GetValueOrDefault(ws) + 1;

    public async void Park(Workspace ws)
    {
        // An async void: anything that escapes would end Focus.
        try { await ParkAsync(ws); }
        catch (Exception ex) { Store.Log($"park failed: {ex}"); }
    }

    async Task ParkAsync(Workspace ws)
    {
        if (!CanPark(ws)) return;
        ws.Parked = true;
        var run = NextParkRun(ws);
        bool Current() => ws.Parked && !Quitting && Views.Contains(ws) && _parkRun.GetValueOrDefault(ws) == run;
        Store.Log($"park view \"{ws.Name}\"");
        var w = HostWindowOf(ws);
        if (w != null && w.View == ws)
        {
            if (!w.Shared)
            {
                if (!HasOtherVisibleWindow(w)) EnsureMainOnTaskbarMinimized("last popped-out view parked");
                w.HideView("park popped-out view"); // its own window goes to the tray (IsOpen false), as a ✕ would
            }
            else if (NextShared(ws) is { } next) { if (w.IsVisible) Open(next); else w.SwitchTo(next); }
            else { w.SuspendView(ws); w.Unbind(); HideMainIfOtherVisible(w, "park left no docked view", keepToast: true); } // every other view is popped out
        }
        SaveNow(); // written before any file is closed
        var (unsaved, unsent, failed) = (0, 0, 0);
        var asks = new List<(WindowTab Tab, Outlook.MailIds Mail, Task<bool?> Saved)>();
        foreach (var t in ws.Tabs.ToList())
        {
            var step = ParkRule.StepFor(KindOf(t), t is WindowTab x && (x.Saved.ViaHelper || Native.OutranksFocus(x.Saved.Pid) != false),
                Restorable(t), t is WindowTab { FilePath: { } p } f && Views.SelectMany(v => v.Tabs).OfType<WindowTab>().Any(o => o != f && SamePath(o.FilePath, p)));
            if (step == ParkStep.SuspendPage && t is WebTab web) _ = SleepPage(web, Current);
            else if (step == ParkStep.CloseIfSaved && t is WindowTab win) asks.Add((win, win.MailIds, IsSaved(win, win.MailIds)));
            else if (t is WindowTab { IsEmail: true, MailEntryId: null }) unsent++; // a compose window: an unsent draft
        }
        foreach (var (win, mail, ask) in asks)
        {
            var saved = await ask; // resumes on the UI thread
            if (!Current()) return; // resumed, or parked again (that run asks afresh)
            // The window can have changed meanwhile, so it's checked before anything is saved. After a refusal its
            // answer doesn't count, as it may be about another window.
            var check = CloseAsk.Check(win, () => Holds(ws, win));
            if (win.IsEmail) saved = Outlook.MailIdRule.AfterWait(mail, win.MailIds, saved);
            var next = ParkRule.AfterAnswer(check, saved);
            if (check != CloseEnd.Ready && !WindowGuard.Releasing) Store.Log(CloseRule.LogLine(check));
            if (next == ParkNext.Skip) continue;
            if (next == ParkNext.Unsaved) { if (win.IsEmail) unsent++; else unsaved++; continue; }
            if (next == ParkNext.Failed) { failed++; continue; }
            var closed = win.IsEmail ? ClosedTab.Email(win.Title, mail.EntryId!, mail.StoreId!) : ClosedTab.File(win.Process, win.FilePath!, SavedTab.PopOf(win));
            closed.Parked = true;
            // An earlier Park of this tab may have asked it to close too, and it still can: an undo puts that entry back.
            var (was, wasClosing, wasMail) = (_parkClosing.GetValueOrDefault(win.Hwnd), win.ParkClosing, win.ParkMail);
            void Undo()
            {
                if (_parkClosing.GetValueOrDefault(win.Hwnd) != closed) return; // its greyed tab took its place
                if (ParkRule.PutsBack(was, wasClosing) is { } back) _parkClosing[win.Hwnd] = back; else _parkClosing.Remove(win.Hwnd);
                (win.ParkClosing, win.ParkMail) = (wasClosing, wasMail);
            }
            // Saved as a parked closed tab before it closes: a quit or crash meanwhile keeps it. Not saved
            // (workspaces.json can't be written): it stays open, or its greyed tab would be lost. The save takes
            // time, so the window is checked again. Saved: it closes without asking, like the red ✕.
            var (end, undoSaved) = ParkRule.Close(() => { _parkClosing[win.Hwnd] = closed; win.ParkMail = win.IsEmail ? closed : null; win.ParkClosing = true; },
                SaveNow, () => CloseAsk.Run(win, () => Holds(ws, win)), Undo);
            if (end == CloseEnd.Asked) { _ = GiveBackIfStillOpen(win, Current); continue; }
            if (end is not { } no || ParkRule.StaysOpen(no)) failed++;
            if (WindowGuard.Releasing) continue;
            Store.Log(end is { } why ? CloseRule.LogLine(why) : "park: a window was kept open, its closed tab couldn't be saved");
            if (!undoSaved) Store.Log("park: that window's tab may stay saved as parked until a later save works");
        }
        Store.Log($"park view \"{ws.Name}\": {asks.Count} to close; kept {unsaved} unsaved, {unsent} unsent, {failed} unanswered");
        if (!Current()) return;
        var text = ParkRule.Toast(ws.Name, unsaved, unsent, failed);
        if (FrontWindow is { } host && ((IViewHost)host).IsShown) host.ShowToast(text, "Undo", () => Open(ws));
        else _tray?.Notify(text, "to undo", () => Open(ws), TimeSpan.FromSeconds(10));
    }

    /// A page keeps everything (forms, history, scroll): only suspended, with a low memory target. The view
    /// switch already hid it. Failing that, it stays as it is.
    static async Task SleepPage(WebTab web, Func<bool> current)
    {
        if (web.View?.CoreWebView2 is not { } core) return; // never loaded: nothing runs
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await ViewWindow.FreezeWeb(web);
            if (!current()) core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; // resumed meanwhile
        }
        catch (Exception ex) { Store.Log($"park: page \"{web.Title}\": {ex.GetType().Name}: {ex.Message}"); }
    }

    /// Resume: pages back to the normal memory target (the one shown resumes as it shows, the rest when shown).
    static void WakePages(Workspace ws)
    {
        foreach (var core in ws.Tabs.OfType<WebTab>().Select(t => t.View?.CoreWebView2).OfType<CoreWebView2>())
            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; }
            catch (Exception ex) { Store.Log($"resume: page: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// The window is still there after the wait: its app asked something (Save changes?) or is busy. Hidden,
    /// that question could never be answered, so the window goes back to the desktop and its greyed tab takes
    /// its place now (clicking it, or Resume, brings the window back in if it stays open).
    /// current: the Park that asked is still the view's latest; if the view was resumed (or parked again)
    /// meanwhile, the window simply stays a held tab, where its question can be answered in the view.
    async Task GiveBackIfStillOpen(WindowTab win, Func<bool> current)
    {
        await Task.Delay(ParkCloseMs);
        if (Quitting || !Native.IsWindow(win.Hwnd) || !_parkClosing.TryGetValue(win.Hwnd, out var closed)) return;
        if (FindWindowTab(win.Hwnd) is not { } f || f.Tab != win || !current()) { StopParkClose(win, "the view was resumed"); return; }
        Store.Log($"park: 0x{win.Hwnd.ToInt64():X} [{win.Process}] still open after {ParkCloseMs} ms, given back to answer");
        if (!Release(win)) { StopParkClose(win, "it couldn't be given back"); return; }
        _parkClosing.Remove(win.Hwnd);
        win.ParkClosing = false;
        // Clicking the greyed tab or Resume takes this very window back first, while it is open (a second
        // Excel or Outlook asked to open it would only see the modal question, or open a read-only copy).
        closed.GivenBack = (win.Hwnd, win.Saved.Pid, win.Saved.ProcessStart);
        PutClosedInPlace(f.Ws, win, closed);
        var app = win.IsEmail ? "Outlook" : OfficeDocs.IsWord(win.Process) ? "Word" : "Excel";
        var text = ParkRule.AskedText(app, closed.Title, f.Ws.Name);
        if (FrontWindow is { } host) host.ShowToast(text);
        else _tray?.Notify(text, "to open Focus", ShowLast, TimeSpan.FromSeconds(10));
    }

    /// The window stays a held tab, saved as an open one, and closes like any other from now on.
    void StopParkClose(WindowTab win, string why)
    {
        _parkClosing.Remove(win.Hwnd);
        if (!win.ParkClosing) return;
        win.ParkClosing = false;
        Store.Log($"park: 0x{win.Hwnd.ToInt64():X} [{win.Process}] still open after {ParkCloseMs} ms, kept held: {why}");
        Save();
    }

    /// ForgetWindow for a window Park closed: its closed tab takes its place. False: not one of Park's.
    bool ParkedWindowGone(Workspace ws, WindowTab tab) =>
        _parkClosing.Remove(tab.Hwnd, out var closed) && PutClosedInPlace(ws, tab, closed);

    /// The closed tab takes tab's place (area, order, active tab); a view resumed meanwhile reopens it at once.
    bool PutClosedInPlace(Workspace ws, WindowTab tab, ClosedTab closed)
    {
        if (!ws.Tabs.Contains(tab)) return false;
        var host = HostOf(ws);
        var onScreen = ShownRules.HostShows(host, ws, tab); // a popped-out view's hidden window
        if (onScreen) host!.TabRemoving(tab);
        ShownRules.Replace(ws, tab, closed); // the closed tab keeps the area, pane and shown place
        if (onScreen) ShownRules.ShowWhereShown(host!, ws, closed, "parked");
        Store.Log($"park: \"{tab.Title}\" greyed in \"{ws.Name}\"");
        Save();
        if (!ws.Parked) Reopen(ws, closed, quiet: true);
        return true;
    }

    /// Open's first step for a parked view: un-park it, then reopen its parked tabs once its window shows
    /// (each greyed with a spinner until its window comes, as at restart), the active one first.
    void Unpark(Workspace ws)
    {
        ws.Parked = false;
        NextParkRun(ws); // a Park still asking stops
        WakePages(ws);
        Store.Log($"resume view \"{ws.Name}\"");
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (Quitting || ws.Parked || !Views.Contains(ws)) return;
            var tabs = ws.Tabs.ToList();
            foreach (var i in ParkRule.ResumeOrder(tabs.Select(t => t is ClosedTab { Parked: true }).ToList(),
                         ws.ActiveTab is { } a ? tabs.IndexOf(a) : -1))
            {
                var c = (ClosedTab)tabs[i];
                c.Parked = false;
                Reopen(ws, c, quiet: true);
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    static ParkTabKind KindOf(TabBase t) => t switch
    {
        WebTab => ParkTabKind.Web,
        WindowTab { IsEmail: true, MailEntryId: not null } => ParkTabKind.Email,
        WindowTab { IsEmail: true } => ParkTabKind.Compose,
        WindowTab w when OfficeDocs.Handles(w.Process) => ParkTabKind.OfficeFile,
        _ => ParkTabKind.Other, // a default-browser window too: Focus can't read its address to reopen it
    };

    static bool Restorable(TabBase t) => t switch
    {
        WindowTab { IsEmail: true } m => m.MailEntryId != null && m.MailStoreId != null,
        WindowTab { FilePath: { Length: > 0 } p } f => OfficeDocs.CanOpen(p, f.Process),
        _ => false,
    };

    /// Asks Excel, Word or Outlook whether the tab's file or email is saved. Null: no answer in time, or
    /// the file it shows now isn't the tab's (a Save As meanwhile), or the email isn't `mail` (MailIdRule).
    async Task<bool?> IsSaved(WindowTab t, Outlook.MailIds mail)
    {
        try
        {
            if (t.IsEmail)
                return _outlook is { IsConnected: true } svc
                    ? await svc.InspectorSavedAsync(t.Hwnd, mail).WaitAsync(TimeSpan.FromMilliseconds(ParkAskMs)) : null;
            var (saved, path) = await OfficeDocs.SavedAsync(t.Hwnd, t.Process);
            return SamePath(path, t.FilePath!) ? saved : null;
        }
        catch (Exception ex) { Store.Log($"park: saved? {ex.GetType().Name}"); return null; }
    }
}
