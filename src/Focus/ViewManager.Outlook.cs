using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using FocusApp.Outlook;
using FocusApp.Tasks;

namespace FocusApp;

/// Build plan 4a: each view has an Outlook category ("Focus: name", kept in step with the view's name
/// and colour), and its email panel lists the emails that carry it.
public sealed partial class ViewManager
{
    OutlookService? _outlook;
    // The last list per view (by Id), so switching views shows it at once; refreshed in the background.
    readonly Dictionary<Guid, IReadOnlyList<OutlookMail>> _mail = new();
    readonly Dictionary<Guid, long> _mailListedAt = new();
    // Bumped per request, so a slow answer never replaces a newer one.
    readonly Dictionary<Guid, int> _mailGen = new();
    int _mailGenNext;
    // At most one list in flight per view; a refresh asked for meanwhile runs once when it's done.
    readonly HashSet<Guid> _mailBusy = new(), _mailAgain = new();
    // Emails being opened (by EntryId): a double-click opens one window.
    readonly HashSet<string> _opening = new(StringComparer.OrdinalIgnoreCase);
    // Task emails whose initial open failed (e.g. Classic Outlook was closed/crashed), eligible for retry on re-launch.
    readonly TaskMailRetryTracker _failedTaskMails = new();
    const long MailRefreshMs = 10_000;
    // How long a deleted view's category stays reserved for its Undo (the toast lasts 10 s).
    static readonly TimeSpan UndoReserve = TimeSpan.FromSeconds(30);
    // The latest deletion per view: an older timer (deleted, undone, deleted again) must not end the newer reservation.
    readonly Dictionary<Guid, int> _deletedMark = new();
    int _deletedNext;

    /// A view's tagged-email list changed (or was emptied because Outlook went away).
    public event Action<Workspace>? MailChanged;

    public IReadOnlyList<OutlookMail> MailOf(Workspace ws) => _mail.GetValueOrDefault(ws.Id) ?? [];

    static string Key(Workspace ws) => ws.Id.ToString();

    static Color ColourOf(Workspace ws)
    {
        try { return ws.Colour is { } hex && ColorConverter.ConvertFromString(hex) is Color c ? c : Colors.SlateGray; }
        catch (FormatException) { return Colors.SlateGray; }
    }

    void StartOutlook()
    {
        // The gate is set before the first Ensure, so nothing reaches Outlook's categories while it's off.
        var svc = new OutlookService(new DispatcherSynchronizationContext(Application.Current.Dispatcher))
            { CategoryWrites = CategoryWritesOn };
        _outlook = svc;
        // A late settings read can't turn it on (Settings.ChangeOutlookCategories), but the gate follows the
        // setting whatever changed it, on the UI thread.
        Settings.ReadLateMerged += () => Application.Current?.Dispatcher.BeginInvoke(ApplyCategoryWrites);
        OutlookMainWindow.FromCom = () => _outlook is { IsConnected: true } s ? s.MainExplorer : IntPtr.Zero;
        OutlookMainWindow.WindowCreated = pid => _outlook?.OutlookWindowCreated(pid);
        // Registered before Outlook runs: Connect creates the categories, then sweeps every view so
        // reply auto-tagging (Decision 3) covers conversations from before this session.
        foreach (var ws in Views) Ensure(svc, ws);
        Views.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Move) return;
            foreach (var ws in e.OldItems?.Cast<Workspace>() ?? [])
            {
                // Deleted: its emails keep the category, reserved so no other view takes it, and Undo
                // (same Id) brings them back. Once Undo has expired the view is gone for good.
                Log(svc.ForgetViewAsync(Key(ws)), "forget");
                ForgetNewMail(ws);
                SetMail(ws, []);
                _mail.Remove(ws.Id);
                var id = ws.Id;
                var mark = _deletedMark[id] = ++_deletedNext;
                var gone = new DispatcherTimer { Interval = UndoReserve };
                gone.Tick += (_, _) =>
                {
                    gone.Stop();
                    if (_deletedMark.GetValueOrDefault(id) != mark || Views.Any(v => v.Id == id) || _outlook != svc) return;
                    _deletedMark.Remove(id);
                    Log(svc.ReleaseViewAsync(id.ToString()), "release");
                    if (Settings.Current.OutlookCategory.Remove(id)) Settings.Current.Save();
                };
                gone.Start();
            }
            foreach (var ws in e.NewItems?.Cast<Workspace>() ?? [])
            {
                Ensure(svc, ws);
                if (IsShowing(ws)) RefreshMail(ws, force: true);
            }
        };
        svc.ConnectionChanged += (_, connected) =>
        {
            foreach (var ws in Views)
            {
                if (!connected) { SetMail(ws, []); ForgetNewMail(ws); _mailListedAt.Remove(ws.Id); continue; } // list again on reconnect
                // A rename made while Outlook was closed (this run or an earlier one) applies now; a
                // no-op otherwise. Only views on screen list now; the others list when they're shown.
                Accepted(ws, svc.RenameCategoryAsync(Key(ws), TaskLinks.CategoryNameOf(ws), ColourOf(ws)), "rename");
                if (IsShowing(ws)) RefreshMail(ws, force: true);
            }
        };
        svc.TaggedReplyArrived += (_, r) =>
        {
            if (Views.FirstOrDefault(v => Key(v) == r.ViewId) is not { } ws) return;
            if (IsShowing(ws)) RefreshMail(ws, force: true);
            else AddArrived(ws, r.Mail);
            NoteNewMail(ws, r.Mail.EntryId);
        };
        svc.Rules = () => Settings.Current.SortRules;
        svc.RuleTagged += (_, t) => Store.Log($"sort rule {t.Rule:N} for \"{Views.FirstOrDefault(v => Key(v) == t.ViewId)?.Name}\" tagged new mail");
        svc.SenderBlocked += (_, _) => Tell("Outlook was slow or refused to share sender addresses, so mail rules by sender are paused until Focus restarts.");
        svc.NewInspector += (_, e) => ComposeOpened(e);
        svc.ResponseStarted += (_, r) => ResponseStarting(r);
    }

    /// "Let Focus change Outlook categories" (off on every start). The service checks its own copy on the COM
    /// thread before every write; this one lets the UI say what didn't happen.
    internal static bool CategoryWritesOn => Settings.Current.ChangeOutlookCategories;

    /// The switch changed: the email panels show or hide their "isn't changing Outlook categories" line.
    public event Action? CategoryWritesChanged;

    /// The settings page's switch: never saved, so it lasts for this run.
    public void SetCategoryWrites(bool on)
    {
        Settings.Current.ChangeOutlookCategories = on;
        ApplyCategoryWrites();
        CategoryWritesChanged?.Invoke();
    }

    /// Pushes the setting to the service. Going on: the renames made while off and any missing master
    /// categories are applied, as at every reconnect. Nothing else is done after the fact; going off undoes nothing.
    void ApplyCategoryWrites()
    {
        if (_outlook is not { } svc) return;
        var was = svc.CategoryWrites;
        svc.CategoryWrites = CategoryWritesOn;
        Store.Log($"[outlook] category writes {(CategoryWritesOn ? "on" : "off")}");
        if (was || !CategoryWritesOn || !svc.IsConnected) return; // not connected: the next connect does it
        foreach (var ws in Views)
        {
            Accepted(ws, svc.RenameCategoryAsync(Key(ws), TaskLinks.CategoryNameOf(ws), ColourOf(ws)), "rename");
            if (IsShowing(ws)) RefreshMail(ws, force: true);
        }
    }

    void StopOutlook()
    {
        var svc = _outlook;
        _outlook = null;
        svc?.Dispose();
    }

    /// Registers the view's category, starting from the one Outlook last accepted for it.
    void Ensure(OutlookService svc, Workspace ws) => Accepted(ws,
        svc.EnsureCategoryAsync(Key(ws), TaskLinks.CategoryNameOf(ws), ColourOf(ws), Settings.Current.OutlookCategory.GetValueOrDefault(ws.Id)), "ensure");

    /// Saves the category the view now uses (Ensure, or a rename Outlook accepted) for the next start.
    async void Accepted(Workspace ws, Task<string> t, string what)
    {
        string cat;
        try { cat = await t; }
        catch (Exception ex) { Store.Log($"[outlook] {what}: {ex.GetType().Name}: {ex.Message}"); return; }
        if (!Views.Contains(ws) || Settings.Current.OutlookCategory.GetValueOrDefault(ws.Id) == cat) return;
        Settings.Current.OutlookCategory[ws.Id] = cat;
        Settings.Current.Save();
    }

    static async void Log(Task t, string what)
    {
        try { await t; }
        catch (Exception ex) { Store.Log($"[outlook] {what}: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// The view was renamed or recoloured: so is its category, in Outlook and on its emails.
    async void CategoryChanged(Workspace ws)
    {
        if (_outlook is not { } svc || !CategoryWritesOn) return; // off: applied when it's turned on
        var t = svc.RenameCategoryAsync(Key(ws), TaskLinks.CategoryNameOf(ws), ColourOf(ws));
        Accepted(ws, t, "rename");
        try { await t; } catch { return; } // logged by Accepted
        RefreshMail(ws, force: true);
    }

    /// Lists the view's tagged emails again. Without force, at most every 10 s (window activation).
    public async void RefreshMail(Workspace ws, bool force = false)
    {
        if (_outlook is not { IsConnected: true } svc || !Views.Contains(ws)) return;
        var now = Environment.TickCount64;
        if (!force && _mailListedAt.TryGetValue(ws.Id, out var at) && now - at < MailRefreshMs) return;
        if (!_mailBusy.Add(ws.Id)) { _mailAgain.Add(ws.Id); return; } // one list per view on the COM thread
        _mailListedAt[ws.Id] = now;
        var gen = _mailGen[ws.Id] = ++_mailGenNext;
        try
        {
            var list = await svc.ListAsync(Key(ws));
            if (_mailGen.GetValueOrDefault(ws.Id) == gen && Views.Contains(ws)) SetMail(ws, list);
        }
        catch (Exception ex) { Store.Log($"[outlook] list \"{ws.Name}\": {ex.GetType().Name}: {ex.Message}"); }
        finally { _mailBusy.Remove(ws.Id); }
        if (_mailAgain.Remove(ws.Id)) RefreshMail(ws, force: true);
    }

    void SetMail(Workspace ws, IReadOnlyList<OutlookMail> list)
    {
        _mailGen[ws.Id] = ++_mailGenNext; // an answer still on its way is older than this
        _mail[ws.Id] = list;
        MailChanged?.Invoke(ws);
    }

    /// A tagged email was clicked: show its tab in whichever view has it, else open it in its own Outlook
    /// window and add that window to ws like a drop on the strip (it goes to the email panel). A click
    /// never changes categories.
    public async void OpenMail(Workspace ws, OutlookMail mail)
    {
        // async void: anything thrown here would reach the dispatcher and end Focus.
        try { await OpenMailAsync(ws, mail); }
        catch (Exception ex) { Store.Log($"[outlook] open {mail.EntryId}: {ex}"); }
    }

    /// How long an Outlook open runs before Focus says Outlook isn't answering (sweep 2 #5, review-293 M1). The call
    /// is never given up: once Outlook answers, its window joins as it always did, and the email stays in _opening
    /// until then, so a second click never queues a second open.
    const int OpenLimitMs = 15_000;
    const string NotAnswering = "Outlook isn't answering.";

    /// Outlook's open of an email; slow runs once (on the caller's thread) if it takes longer than OpenLimitMs.
    static async Task<IntPtr> OpenTellingIfSlow(OutlookService svc, string entryId, string? storeId, Action slow)
    {
        var open = svc.OpenAsync(entryId, storeId);
        if (await Task.WhenAny(open, Task.Delay(OpenLimitMs)) != open) slow();
        return await open;
    }

    // Emails whose open has run past OpenLimitMs: a click on one says so again.
    readonly HashSet<string> _slowOpens = new(StringComparer.OrdinalIgnoreCase);

    async Task OpenMailAsync(Workspace ws, OutlookMail mail)
    {
        ForgetNewMail(ws, mail.EntryId); // you've seen it now
        if (FindMailTab(t => t.MailEntryId == mail.EntryId) is { } open) { ShowFound(open); return; }
        if (_outlook is not { IsConnected: true } svc) return;
        if (!_opening.Add(mail.EntryId))
        {
            if (_slowOpens.Contains(mail.EntryId)) HostWindowOf(ws)?.ShowToast(NotAnswering);
            return;
        }
        try
        {
            IntPtr hwnd;
            try
            {
                hwnd = await OpenTellingIfSlow(svc, mail.EntryId, mail.StoreId, () =>
                {
                    Store.Log("[outlook] open: no answer in time, still waiting");
                    _slowOpens.Add(mail.EntryId);
                    HostWindowOf(ws)?.ShowToast(NotAnswering);
                });
            }
            catch (Exception ex)
            {
                Store.Log($"[outlook] open: {ex.GetType().Name}: {ex.Message}");
                hwnd = IntPtr.Zero;
            }
            // The title comes a moment after the window, and an untitled Outlook window isn't taken for an email.
            for (var i = 0; i < TaskMailRules.TitlePollAttempts && hwnd != IntPtr.Zero && Native.IsWindow(hwnd) && Native.GetTitle(hwnd).Length == 0; i++)
                await Task.Delay(TaskMailRules.TitlePollDelayMs(i));
            if (!Views.Contains(ws)) return;
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd))
            {
                HostWindowOf(ws)?.ShowToast("Outlook couldn't open this email.");
                RefreshMail(ws, force: true); // it may have been deleted or moved
                return;
            }
            // Already a tab whose email Focus didn't know (dropped before Outlook connected): show it there.
            if (FindMailTab(t => t.Hwnd == hwnd) is { } known)
            {
                (known.Tab.MailEntryId, known.Tab.MailStoreId) = (mail.EntryId, mail.StoreId);
                ShowFound(known);
                MailChanged?.Invoke(known.Ws);
                return;
            }
            AddWindow(hwnd, ws, tagEmail: false, cause: "its email was opened", manual: true); // a click never changes categories
            if (FindWindowTab(hwnd) is { } found && found.Ws == ws)
            {
                (found.Tab.MailEntryId, found.Tab.MailStoreId) = (mail.EntryId, mail.StoreId);
                MailChanged?.Invoke(ws); // it leaves "In Outlook" now that it's open
            }
            if (!mail.Unread) return;
            await Task.Delay(1500); // Outlook marks it read once it's shown
            RefreshMail(ws, force: true);
        }
        finally { _opening.Remove(mail.EntryId); _slowOpens.Remove(mail.EntryId); }
    }

    const string TaskMailNoOutlook = "Couldn't open the task's email — Outlook isn't connected.";
    const string TaskMailOpenFailed = "Outlook couldn't open the task's email.";

    /// Focus + Task step 1: opens a task's email in the newly linked view (only when the link is made).
    async void OpenTaskMail(Workspace ws, string entryId)
    {
        // async void: anything thrown here would reach the dispatcher and end Focus.
        try { await OpenTaskMailAsync(ws, entryId); }
        catch (Exception ex) { Store.Log($"[outlook] open task mail {entryId}: {ex}"); }
    }

    async Task OpenTaskMailAsync(Workspace ws, string entryId)
    {
        async Task FillIds(OutlookService outlook, WindowTab tab)
        {
            InspectorItem? ids = null;
            try { ids = await outlook.InspectorIdsAsync(tab.Hwnd); }
            catch (Exception ex) { Store.Log($"[outlook] task mail ids: {ex.GetType().Name}: {ex.Message}"); }
            if (Quitting || tab.Released || FindWindowTab(tab.Hwnd) is not { } current || !ReferenceEquals(current.Tab, tab)) return;
            tab.MailEntryId = ids?.EntryId ?? tab.MailEntryId ?? entryId;
            tab.MailStoreId = ids?.StoreId ?? tab.MailStoreId;
            Save();
            MailChanged?.Invoke(current.Ws);
        }

        var existing = TaskMailRules.FindExistingMailTab(Views, ws, entryId);
        if (existing.Kind == ExistingMailKind.InTarget) { _failedTaskMails.Clear(entryId); ShowFound((ws, existing.LiveTab!)); return; }
        if (existing.Kind is ExistingMailKind.InOtherView or ExistingMailKind.ClosedInOtherView) { _failedTaskMails.Clear(entryId); return; }
        ClosedTab? replaceClosed = existing.Kind == ExistingMailKind.ClosedInTarget ? existing.ClosedTab : null;
        string? storeId = replaceClosed?.StoreId;

        if (!_opening.Add(entryId))
        {
            if (_slowOpens.Contains(entryId) && _hotkeys?.IsQuietInFront() != true)
                HostWindowOf(ws)?.ShowToast(NotAnswering);
            return;
        }
        var markedOpening = false;
        try
        {
            if (_outlook is { IsConnected: false } pending)
            {
                try
                {
                    await pending.EnsureConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException) { Store.Log("[outlook] on-demand connect: timed out"); }
                catch (Exception ex) { Store.Log($"[outlook] on-demand connect: {ex.GetType().Name}: {ex.Message}"); }
                if (Quitting || !Views.Contains(ws)) return;
                existing = TaskMailRules.FindExistingMailTab(Views, ws, entryId);
                if (existing.Kind == ExistingMailKind.InTarget)
                {
                    _failedTaskMails.Clear(entryId);
                    if (_hotkeys?.IsQuietInFront() != true) ShowFound((ws, existing.LiveTab!));
                    return;
                }
                if (existing.Kind is ExistingMailKind.InOtherView or ExistingMailKind.ClosedInOtherView)
                {
                    _failedTaskMails.Clear(entryId);
                    return;
                }
                replaceClosed = existing.Kind == ExistingMailKind.ClosedInTarget ? existing.ClosedTab : null;
                storeId = replaceClosed?.StoreId;
            }

            if (_outlook is not { IsConnected: true } svc)
            {
                _failedTaskMails.RecordFailure(entryId);
                if (replaceClosed != null && ws.Tabs.Contains(replaceClosed)) replaceClosed.State = ClosedState.NoOutlook;
                if (_hotkeys?.IsQuietInFront() != true) HostWindowOf(ws)?.ShowToast(TaskMailNoOutlook);
                return;
            }
            if (replaceClosed != null)
            {
                replaceClosed.Parked = false;
                if (replaceClosed.State != ClosedState.Opening) { replaceClosed.State = ClosedState.Opening; markedOpening = true; }
            }
            IntPtr hwnd;
            try
            {
                hwnd = await OpenTellingIfSlow(svc, entryId, storeId, () =>
                {
                    Store.Log("[outlook] open task mail: no answer in time, still waiting");
                    _slowOpens.Add(entryId);
                    if (!Quitting && Views.Contains(ws) && _hotkeys?.IsQuietInFront() != true)
                        HostWindowOf(ws)?.ShowToast(NotAnswering);
                });
            }
            catch (Exception ex)
            {
                Store.Log($"[outlook] open task mail: {ex.GetType().Name}: {ex.Message}");
                hwnd = IntPtr.Zero;
            }
            // The title comes a moment after the window, and an untitled Outlook window isn't taken for an email.
            for (var i = 0; i < TaskMailRules.TitlePollAttempts && hwnd != IntPtr.Zero && Native.IsWindow(hwnd) && Native.GetTitle(hwnd).Length == 0; i++)
                await Task.Delay(TaskMailRules.TitlePollDelayMs(i));
            if (Quitting || !Views.Contains(ws)) return;
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd))
            {
                _failedTaskMails.RecordFailure(entryId);
                if (replaceClosed != null && ws.Tabs.Contains(replaceClosed))
                    replaceClosed.State = svc.IsConnected ? ClosedState.Missing : ClosedState.NoOutlook;
                if (_hotkeys?.IsQuietInFront() != true) HostWindowOf(ws)?.ShowToast(TaskMailOpenFailed);
                return;
            }
            _failedTaskMails.Clear(entryId);
            // S1: re-check Hands-off / full-screen app and whether ws is still showing after the slow Outlook open.
            var quiet = TaskMailRules.ShouldJoinQuietly(_hotkeys?.IsQuietInFront() == true, IsShowing(ws));
            // Already a tab whose email Focus didn't know (dropped before Outlook connected): leave it where it is.
            if (FindMailTab(t => t.Hwnd == hwnd) is { } known)
            {
                var needsIds = known.Tab.MailEntryId == null || known.Tab.MailStoreId == null;
                known.Tab.MailEntryId ??= entryId;
                known.Tab.MailStoreId ??= storeId;
                if (known.Ws == ws && replaceClosed != null && ws.Tabs.Contains(replaceClosed))
                {
                    if (replaceClosed.GlobalPin) known.Tab.GlobalPin = true;
                    if (known.Tab.PoppedOut && HostOf(ws) is { } host && host.CurrentView == ws && ShownRules.HostShows(host, ws, replaceClosed))
                    {
                        host.TabGone(ws, replaceClosed);
                        if (!quiet) host.ShowPopped(known.Tab, front: true);
                    }
                    else
                    {
                        HostOf(ws)?.TabRemoving(replaceClosed);
                        ws.Tabs.Remove(replaceClosed);
                    }
                    if (known.Tab.GlobalPin) NotifyGlobalPinsChanged();
                    Save();
                }
                if (known.Ws == ws && !quiet) ShowFound(known);
                else
                {
                    if (!ShownRules.HostShows(HostOf(known.Ws), known.Ws, known.Tab)) HideWindow(known.Tab);
                    HideStrays("task email was opened");
                }
                if (needsIds) await FillIds(svc, known.Tab);
                else MailChanged?.Invoke(known.Ws);
                return;
            }
            AddWindow(hwnd, ws, tagEmail: false, area: replaceClosed?.Area, cause: "task email was opened", manual: true, quiet: quiet);
            if (FindWindowTab(hwnd) is { } found && found.Ws == ws)
            {
                if (replaceClosed != null && ws.Tabs.Contains(replaceClosed))
                {
                    found.Tab.TabId = replaceClosed.TabId;
                    if (replaceClosed.GlobalPin) found.Tab.GlobalPin = true;
                    var at = ws.Tabs.IndexOf(replaceClosed);
                    found.Tab.Area = replaceClosed.Area;
                    ShownRules.Back(ws, found.Tab, replaceClosed.PaneId);
                    if (!found.Tab.PoppedOut) ShownRules.ReplaceShown(null, ws.PaneShown, replaceClosed, found.Tab);
                    var clearedClosed = found.Tab.PoppedOut && HostOf(ws) is { } host && host.CurrentView == ws && ShownRules.HostShows(host, ws, replaceClosed);
                    if (clearedClosed) HostOf(ws)!.TabGone(ws, replaceClosed);
                    else
                    {
                        HostOf(ws)?.TabRemoving(replaceClosed);
                        ws.Tabs.Remove(replaceClosed);
                    }
                    var now = ws.Tabs.IndexOf(found.Tab);
                    if (now >= 0 && at < ws.Tabs.Count && now != at) ws.Tabs.Move(now, at);
                    if (clearedClosed && !quiet) HostOf(ws)?.ShowPopped(found.Tab, front: true);
                    HostOf(ws)?.SyncStrips(ws);
                    if (found.Tab.GlobalPin) NotifyGlobalPinsChanged();
                }
                found.Tab.MailEntryId ??= entryId;
                found.Tab.MailStoreId ??= storeId;
                await FillIds(svc, found.Tab);
            }
        }
        finally
        {
            if (markedOpening && replaceClosed is { State: ClosedState.Opening }) replaceClosed.State = ClosedState.Ready;
            _opening.Remove(entryId);
            _slowOpens.Remove(entryId);
        }
    }

    (Workspace Ws, WindowTab Tab)? FindMailTab(Func<WindowTab, bool> match)
    {
        foreach (var v in Views)
            foreach (var t in v.Tabs.OfType<WindowTab>())
                if (!t.Released && Native.IsWindow(t.Hwnd) && match(t)) return (v, t);
        return null;
    }

    void ShowFound((Workspace Ws, WindowTab Tab) f)
    {
        if (!f.Tab.PoppedOut) ShownRules.EmailPicked(f.Ws, f.Tab); // the focused pane (review M2)
        if (Open(f.Ws, "its email was opened") is IViewHost h) h.ShowTab(f.Ws, f.Tab, "its email was opened");
    }

    /// An email window joined ws (drop, Move to view, or OpenMail): give it ws's category, and take
    /// from's away when it moved from another view.
    async void TagEmail(Workspace ws, WindowTab tab, Workspace? from = null)
    {
        if (_outlook is not { IsConnected: true } svc) return;
        try
        {
            // One call: a compose window has no EntryId to untag by, so both changes go on the open item.
            var untag = from != null && Views.Contains(from) ? Key(from) : null;
            // Off: the ids only (read only), so the tab is saved and restored as on main. TagInspectorAsync
            // also returns them if it went off meanwhile.
            var item = CategoryWritesOn ? await svc.TagInspectorAsync(Key(ws), tab.Hwnd, untag) : await svc.InspectorIdsAsync(tab.Hwnd);
            if (item?.EntryId is { } id && item.StoreId is { } store)
            {
                (tab.MailEntryId, tab.MailStoreId) = (id, store);
                _failedTaskMails.Clear(id);
            }
        }
        catch (Exception ex) { Store.Log($"[outlook] tag: {ex.GetType().Name}: {ex.Message}"); }
        if (from != null && IsShowing(from)) RefreshMail(from, force: true);
        RefreshMail(ws, force: true);
    }

    /// Right-click → Remove from view: the category goes; the email stays in Outlook.
    public async void RemoveMail(Workspace ws, OutlookMail mail)
    {
        if (_outlook is not { IsConnected: true } svc) return;
        // Off: checked before the row goes, so it isn't hidden for an untag that won't happen.
        if (!CategoryWritesOn) { HostWindowOf(ws)?.ShowCategoryOffToast(CategoryWriteRule.RemoveOff); return; }
        ForgetNewMail(ws, mail.EntryId);
        SetMail(ws, MailOf(ws).Where(m => m.EntryId != mail.EntryId).ToList()); // gone at once
        try { await svc.UntagAsync(Key(ws), mail.EntryId, mail.StoreId); }
        catch (CategoryWritesOff) { HostWindowOf(ws)?.ShowCategoryOffToast(CategoryWriteRule.RemoveOff); } // went off meanwhile: the refresh shows it again
        catch (Exception ex)
        {
            Store.Log($"[outlook] untag: {ex.GetType().Name}: {ex.Message}");
            HostWindowOf(ws)?.ShowToast("Outlook couldn't remove this email from the view.");
        }
        RefreshMail(ws, force: true);
    }
}
