using System.IO;
using System.Text;
using System.Windows;
using FocusApp.Outlook;

namespace FocusApp;

/// Build plan 4b: emails dragged from Outlook's list join a view, compose windows started from an
/// email tab join its view (Decision 4), and replies that arrive in a view's conversations are "new"
/// until you have looked at that view's panel.
public sealed partial class ViewManager
{
    // Reply/Forward clicked in an email tab: its window and view, until the response window joins or
    // ComposeHoldMs passes. Keeps the view from auto-closing when Outlook closes the original on reply.
    readonly Dictionary<IntPtr, (Workspace Ws, long Until)> _composeFrom = new();
    const long ComposeHoldMs = 6_000;

    // EntryIds of replies tagged into each view (by Id) since you last looked at its panel.
    readonly Dictionary<Guid, HashSet<string>> _newMail = new();

    /// A view's "new" emails changed. Every window listens: the pill shows a dot for other views.
    public event Action<Workspace>? NewMailChanged;

    public IReadOnlyCollection<string> NewMailOf(Workspace ws) =>
        _newMail.TryGetValue(ws.Id, out var s) ? s : Array.Empty<string>();

    /// The view's new emails that are listed (so the button, header and menu agree).
    public int NewMailCount(Workspace ws) =>
        _newMail.TryGetValue(ws.Id, out var s) ? MailOf(ws).Count(m => s.Contains(m.EntryId)) : 0;

    /// True when a view other than ws has new emails.
    public bool NewMailElsewhere(Workspace? ws) => Views.Any(v => v != ws && NewMailCount(v) > 0);

    /// ws is the view in front (its window, or one of its attached windows, has the foreground).
    /// Null: can't tell, as a name in the owner chain can't be read just now.
    public bool? InFront(Workspace ws)
    {
        var chain = Chain(Native.GetForegroundWindow());
        return HostIn(chain) is IViewHost h ? h.CurrentView == ws : chain.Stopped == ZSeen.Unknown ? null : false;
    }

    /// A reply arrived in a view not on screen: it isn't listed until the view is shown, so put it at
    /// the top of the last list now, for the badges. Showing the view lists it again.
    void AddArrived(Workspace ws, OutlookMail mail)
    {
        SetMail(ws, MailOf(ws).Where(m => m.EntryId != mail.EntryId).Prepend(mail).ToList());
        _mailListedAt.Remove(ws.Id);
    }

    void ResponseStarting(ResponseStarting r)
    {
        var now = Environment.TickCount64;
        foreach (var old in _composeFrom.Where(kv => kv.Value.Until < now).Select(kv => kv.Key).ToList()) _composeFrom.Remove(old);
        var from = (r.SourceHwnd != IntPtr.Zero ? FindMailTab(t => t.Hwnd == r.SourceHwnd) : null)
            ?? (r.SourceEntryId is { } id ? FindMailTab(t => t.MailEntryId == id) : null);
        if (from is { } f && r.SourceHwnd != IntPtr.Zero) _composeFrom[r.SourceHwnd] = (f.Ws, now + ComposeHoldMs);
    }

    /// A view a reply is on its way into: hold its auto-close (re-checked when the hold ends).
    bool ComposeHolds(Workspace ws)
    {
        var now = Environment.TickCount64;
        var holds = _composeFrom.Values.Where(h => h.Ws == ws && h.Until > now).ToList();
        if (holds.Count == 0) return false;
        var until = holds.Max(h => h.Until);
        var later = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(until - now + 50) };
        later.Tick += (_, _) => { later.Stop(); TabLeft(ws); };
        later.Start();
        return true;
    }

    void NoteNewMail(Workspace ws, string entryId)
    {
        if (!_newMail.TryGetValue(ws.Id, out var s)) _newMail[ws.Id] = s = new();
        if (s.Add(entryId)) NewMailChanged?.Invoke(ws);
    }

    /// You looked at ws's panel and moved on (switched view, hid the panel, left the window).
    public void SeenMail(Workspace ws)
    {
        if (_newMail.Remove(ws.Id)) NewMailChanged?.Invoke(ws);
    }

    void ForgetNewMail(Workspace ws, string? entryId = null)
    {
        if (!_newMail.TryGetValue(ws.Id, out var s)) return;
        if (entryId == null ? s.Count > 0 : s.Contains(entryId))
        {
            if (entryId == null) _newMail.Remove(ws.Id); else s.Remove(entryId);
            NewMailChanged?.Invoke(ws);
        }
    }

    /// The drag carries emails from Outlook's message list. Only classic Outlook's private format
    /// counts: a .msg dragged from a .zip or an attachment from the reading pane is virtual files only.
    public static bool IsOutlookDrag(IDataObject data)
    {
        try { return data.GetDataPresent("RenPrivateMessages"); }
        catch (Exception) { return false; } // a source that fails the query is not Outlook's list
    }

    /// How many emails the drag carries (its virtual-file count), or 0 when it doesn't say.
    static int DraggedCount(IDataObject data)
    {
        try
        {
            return data.GetDataPresent("FileGroupDescriptorW") && data.GetData("FileGroupDescriptorW") is MemoryStream ms
                && ms.Length >= 4 && ms.ToArray() is var b ? Math.Max(0, BitConverter.ToInt32(b, 0)) : 0;
        }
        catch (Exception) { return 0; }
    }

    /// Emails dropped from Outlook's list: Outlook's selection gets ws's category. No window opens.
    public async void DropMail(Workspace ws, IDataObject data)
    {
        var expected = DraggedCount(data); // read now: the drag data is gone once Drop returns
        if (_outlook is not { IsConnected: true } svc) { HostWindowOf(ws)?.ShowToast("Outlook isn't connected yet. Try again in a moment."); return; }
        if (!CategoryWritesOn) { HostWindowOf(ws)?.ShowCategoryOffToast(CategoryWriteRule.DropOff(0)); return; } // no Outlook call
        try
        {
            var (tagged, elsewhere, selected, mismatch, off) = await svc.TagSelectionAsync(Key(ws), expected);
            if (!Views.Contains(ws)) return;
            if (off) HostWindowOf(ws)?.ShowCategoryOffToast(CategoryWriteRule.DropOff(tagged)); // went off meanwhile
            else if (mismatch) HostWindowOf(ws)?.ShowToast("Outlook's selection changed during the drag. Nothing was added; drag the emails again.");
            else if (tagged == 0) HostWindowOf(ws)?.ShowToast("Outlook couldn't add these emails to the view.");
            else if (selected > OutlookService.MaxDrop)
                HostWindowOf(ws)?.ShowToast(tagged < OutlookService.MaxDrop
                    ? $"Added {tagged} of the first {OutlookService.MaxDrop} of {selected} emails; Outlook couldn't add the others. Drag the rest in smaller groups."
                    : $"Added the first {OutlookService.MaxDrop} of {selected} emails. Drag the rest in smaller groups.");
            else if (tagged < selected)
                HostWindowOf(ws)?.ShowToast($"Added {tagged} of {selected} emails. Outlook couldn't add the others.");
            else if (elsewhere > 0)
                HostWindowOf(ws)?.ShowToast(elsewhere == 1
                    ? "Added. That email isn't in Inbox or Sent Items, so the panel doesn't list it."
                    : $"Added. {elsewhere} of them aren't in Inbox or Sent Items, so the panel doesn't list them.");
        }
        catch (Exception ex)
        {
            Store.Log($"[outlook] drop: {ex.GetType().Name}: {ex.Message}");
            HostWindowOf(ws)?.ShowToast("Outlook couldn't add these emails to the view.");
        }
        RefreshMail(ws, force: true);
    }

    /// Decision 4: a Reply, Reply all, Forward or New started from an email tab becomes a tab in that
    /// tab's view, with its category (AddWindow tags it: in memory, so it goes out with the message).
    /// async void: an exception escaping it would reach the dispatcher and take Focus down (joining runs
    /// AddWindow), so it's logged here instead.
    async void ComposeOpened(InspectorOpened e)
    {
        try { await JoinComposeView(e); }
        catch (Exception ex)
        {
            Store.Log($"compose window join failed: {ex}");
            GiveBackUntabbed(e.Hwnd, "compose window join failed");
        }
    }

    async Task JoinComposeView(InspectorOpened e)
    {
        if (e.Kind == InspectorKind.Opened || Quitting || ShowingAll) return;
        var held = e.SourceHwnd != IntPtr.Zero && _composeFrom.Remove(e.SourceHwnd, out var h)
            && h.Until > Environment.TickCount64 && Views.Contains(h.Ws) ? h.Ws : null;
        var ws = held
            ?? (e.SourceHwnd != IntPtr.Zero ? FindMailTab(t => t.Hwnd == e.SourceHwnd)?.Ws : null)
            ?? (e.SourceEntryId is { } id ? FindMailTab(t => t.MailEntryId == id)?.Ws : null);
        // The original closed on reply (an Outlook option), or a tagged inline reply popped out: its
        // category names the view. Only one on screen, so a reply never switches views under you.
        if (ws == null && e.SourceViewId is { } v && (e.SourceHwnd == IntPtr.Zero || !Native.IsWindow(e.SourceHwnd)))
            ws = Views.FirstOrDefault(x => Key(x) == v && IsShowing(x));
        if (ws == null) return;
        // Keep holding the view's auto-close while the window gets its title.
        if (held != null) _composeFrom[e.SourceHwnd] = (held, Environment.TickCount64 + ComposeHoldMs);
        try { await JoinCompose(e, ws); }
        finally { if (held != null) _composeFrom.Remove(e.SourceHwnd); }
        if (held != null) TabLeft(ws); // if it never joined, the empty view may auto-close now
    }

    async Task JoinCompose(InspectorOpened e, Workspace ws)
    {
        // The title comes a moment after the window, and an untitled Outlook window isn't taken for an email.
        for (var i = 0; i < 20 && Native.IsWindow(e.Hwnd) && Native.GetTitle(e.Hwnd).Length == 0; i++)
            await Task.Delay(100);
        if (!Native.IsWindow(e.Hwnd) || !Views.Contains(ws) || FindWindowTab(e.Hwnd) != null || Quitting || ShowingAll) return;
        // You switched views since clicking Reply: don't pull you back. The reply still gets the view's
        // category (in memory, sent with it) but stays on the desktop.
        if (!IsShowing(ws))
        {
            if (!CategoryWritesOn) { Store.Log($"compose window for \"{ws.Name}\" left on the desktop untagged (view not showing, category writes off)"); return; }
            if (_outlook is { IsConnected: true } svc) Log(svc.TagInspectorAsync(Key(ws), e.Hwnd), "tag reply");
            Store.Log($"compose window tagged for \"{ws.Name}\", left on the desktop (view not showing)");
            return;
        }
        Store.Log($"compose window joins \"{ws.Name}\" ({e.Kind})");
        AddWindow(e.Hwnd, ws);
    }
}
