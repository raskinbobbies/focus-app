using FocusApp.Outlook;

namespace FocusApp;

/// Decision 20 (owner, 2026-11-28): auto-sort rules. A window shown after Focus started that matches a rule
/// (SortRules) joins the rule's view without being dragged, before Decision 7 gets to it: a rule beats "a new
/// window joins the view it was opened from". Only what the drop strip would take joins (JoinRefusal); an admin
/// window is left to Decision 7's offer. Into a view not on screen it joins hidden, without switching, and a toast
/// on the view in front says so, with Undo (back to the desktop) and, when Decision 7 would have put it in the
/// view in front, Keep it here.
public sealed partial class ViewManager
{
    // Top-level windows made since Focus started, while any rule is on: only a window Focus saw made moments
    // before it showed is sorted (one given back, or an app's window restored from the tray, was made long ago).
    readonly Dictionary<IntPtr, long> _ruleCreated = new();

    static bool AnyRuleOn => Settings.Current.SortRules.Any(r => r.Enabled && SortRules.IsWindowRule(r));

    /// EVENT_OBJECT_CREATE of a top-level window: every window in the system, so only a note.
    void NoteCreatedForRule(IntPtr hwnd)
    {
        if (Quitting || !AnyRuleOn) return;
        var now = Environment.TickCount64;
        if (_ruleCreated.Count > 64)
            foreach (var old in _ruleCreated.Where(c => now - c.Value > ShowWithinMs).Select(c => c.Key).ToList())
                _ruleCreated.Remove(old);
        _ruleCreated[hwnd] = now;
    }

    /// EVENT_OBJECT_SHOW of a window neither Decision 7 path noted: queued like theirs (JoinLater) if Focus saw it
    /// made moments ago and a rule could take its app.
    void NoteShownForRule(IntPtr hwnd)
    {
        if (!_ruleCreated.Remove(hwnd, out var made) || Quitting || _born.ContainsKey(hwnd)) return;
        var now = Environment.TickCount64;
        if (now - made > ShowWithinMs) return;
        // Decision 18: a listed app's window is asked nothing past its pid (sweep 2 #4).
        var pid = Native.GetPid(hwnd);
        if (HandsOff.Pid(pid, ExeNameCache.NewWindowAgeMs)) return;
        if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return;
        var ex = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
        if ((ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)) != 0) return;
        if (pid == (uint)Environment.ProcessId || BrowserLaunchPending(hwnd) || LaunchpadLaunchPending(hwnd)) return;
        var process = Native.GetProcessName(hwnd);
        if (!Settings.Current.SortRules.Any(r => r.Enabled && SortRules.IsWindowRule(r) && (string.IsNullOrWhiteSpace(r.Process) || SortRules.SameApp(r.Process, process)))) return;
        if (RestoreWants(hwnd, process) || Views.Count == 0) return; // a closed tab's window: restore puts it back
        if (!SortRules.CanRule(process) || ShellProcesses.Contains(process)) return;
        _born[hwnd] = new Born(pid, Views[0], now) { RuleOnly = true };
        NoteShown(hwnd);
    }

    /// The window has shown with a title (JoinLater): a rule's view takes it. False: no rule took it, and
    /// Decision 7 decides as before.
    async Task<bool> SortByRule(IntPtr hwnd, Born b)
    {
        var rules = Settings.Current.SortRules;
        if (!AnyRuleOn || Native.GetPid(hwnd) != b.Pid) return false;
        var process = Native.GetProcessName(hwnd);
        // Shared hosts (every Store app is ApplicationFrameHost) and the shell are never sorted, even by a rule
        // written by hand.
        if (!SortRules.CanRule(process) || ShellProcesses.Contains(process)) return false;
        string? path = null;
        if (OfficeDocs.Handles(process) && SortRules.WantsPath(rules, process))
        {
            path = await OfficeDocs.PathAsync(hwnd, process); // resumes on the UI thread
            if (Quitting || !StillThere(hwnd, ExeNameCache.NewWindowAgeMs) || _attached.Contains(hwnd) || Native.GetPid(hwnd) != b.Pid) return true;
        }
        var live = Views.Select(v => v.Id).ToHashSet();
        var subject = new SortSubject(process, path is { Length: > 0 } ? path : null, Native.GetTitle(hwnd));
        if (SortRules.Match(Settings.Current.SortRules, subject, live) is not { } rule) return false;
        var target = Views.First(v => v.Id == rule.ViewId);
        var what = $"rule {rule.Id:N} for \"{target.Name}\" matched new window 0x{hwnd.ToInt64():X} [{process}]";
        if (WindowOps.NeedsHelper(hwnd)) { Store.Log($"{what}: runs as administrator, left to the new-window rule"); return false; }
        if (JoinRefusal(hwnd, b.Pid, process) is { } why) { Store.Log($"{what}: not joined, {why}"); return false; }
        if (ShowingAll) { Store.Log($"{what}: not joined, Show all windows is on"); return false; }
        if (RestoreWants(hwnd, process)) { Store.Log($"{what}: not joined, a closed tab is waiting for it"); return false; }
        if (HostWindowOf(target) == null) { Store.Log($"{what}: not joined, its view's window isn't open"); return false; }
        var here = Decision7Target(hwnd, b, process);
        if (IsShowing(target))
        {
            Store.Log($"{what}: joins (its view is on screen)");
            AddWindow(hwnd, target, cause: "sorted by a rule");
            return true;
        }
        Store.Log($"{what}: joins without switching{(target.Parked ? " (parked: held hidden until Resume)" : "")}");
        AddWindow(hwnd, target, quiet: true);
        if (FindWindowTab(hwnd) is not { Tab.Released: false } added || added.Ws != target) return true; // not attached (logged)
        Save();
        ToldAdded(added.Tab, target, here is { } h && h != target && IsShowing(h) ? h : null);
        return true;
    }

    /// The view Decision 7 would have put the window in, or null: what Keep it here moves it to.
    Workspace? Decision7Target(IntPtr hwnd, Born b, string process)
    {
        if (b.RuleOnly || ShowingAll) return null;
        if (b.Cross != null)
        {
            if (b.ClaimGen != _cross.ClaimGeneration || (b.IsOffice && _cross.IsBrokenByOther(hwnd))) return null;
            var c = new NewWindowRule.Candidate(process, b.At, b.InputAt, false, HoldsProcess(b.Pid),
                Native.GetForegroundWindow() == hwnd, JoinRefusal(hwnd, b.Pid, process));
            return NewWindowRule.Decide(c, b.Cross, Views.Contains(b.Front) && IsShowing(b.Front), false).Join ? b.Front : null;
        }
        if (b.IsOffice && _cross.IsBrokenByOther(hwnd)) return null;
        if (!SameAppDepartureAllows(hwnd, b)) return null;
        var fg = Native.GetForegroundWindow();
        if (ViewInFront(fg) == null && Native.GetPid(fg) != b.Pid) return null;
        return PickView(b);
    }

    /// "Added to “X”" on the view in front: Undo gives the window back; Keep it here (here: Decision 7's view)
    /// moves it there and shows it. Each acts only while the tab is still the one the rule added, in that view.
    /// With Focus behind other apps the toast can't be seen: a tray balloon says it too (as OfferAdminJoin).
    void ToldAdded(WindowTab tab, Workspace target, Workspace? here)
    {
        var text = $"Added to “{target.Name}”";
        var hwnd = tab.Hwnd;
        bool Still() => !Quitting && !tab.Released && FindWindowTab(hwnd) is { } f && f.Tab == tab && f.Ws == target;
        void Undo()
        {
            if (!Still() || HostWindowOf(target) is not { } host) return;
            Store.Log($"rule join undone: 0x{hwnd.ToInt64():X} [{tab.Process}] given back");
            host.GiveBack(target, tab);
        }
        (string, Action)? keep = here is { } h ? ("Keep it here", () =>
        {
            if (!Still() || !Views.Contains(h)) return;
            Store.Log($"rule join moved by Keep it here: 0x{hwnd.ToInt64():X} [{tab.Process}] to \"{h.Name}\"");
            AddWindow(hwnd, h, cause: "sorted by a rule", manual: true);
        }) : null;
        var shown = (here is { } v ? HostWindowOf(v) : FrontWindow) is { IsVisible: true } w ? w : null;
        shown?.ShowToast(text, "Undo", Undo, TimeSpan.FromSeconds(20), keep);
        if (shown == null || HostInFront(Native.GetForegroundWindow()) == null)
            _tray?.Hint($"{tab.Process} window added to “{target.Name}”");
    }

    /// Always put … here (the tab menu): adds the rule, or moves one with the same conditions from another view.
    public void PutSortRule(SortRule rule, string description)
    {
        if (Views.FirstOrDefault(v => v.Id == rule.ViewId) is not { } ws) return;
        var (rules, from) = SortRules.Put(Settings.Current.SortRules, rule);
        Settings.Current.SetSortRules(rules);
        Settings.Current.Save();
        var was = from is { } id ? Views.FirstOrDefault(v => v.Id == id)?.Name : null;
        // The app and the view only: never the folder or title text.
        Store.Log($"sort rule {rule.Id:N} for \"{ws.Name}\": {What(rule)}{(rule.Folder != null ? " in a folder" : "")}{(from != null ? $" (moved from \"{was ?? "a deleted view"}\")" : "")}");
        Tell(from != null ? $"Rule moved to “{ws.Name}”" : $"New {description} will go to “{ws.Name}”");
    }

    /// Stop putting … here (the tab menu).
    public void RemoveSortRule(SortRule rule, string description)
    {
        var rules = Settings.Current.SortRules.Where(r => r.Id != rule.Id).ToList();
        if (rules.Count == Settings.Current.SortRules.Count) return;
        Settings.Current.SetSortRules(rules);
        Settings.Current.Save();
        Store.Log($"sort rule {rule.Id:N} removed: {What(rule)}");
        Tell($"New {description} won't be put here any more");
    }

    /// A rule as the log names it: its app, or "mail" (never an address or subject text).
    static string What(SortRule r) => SortRules.IsMailRule(r) ? "mail" : $"[{r.Process}]";

    /// The sender's address of an email in the panel (its right-click rules), or null when Outlook can't say.
    public async Task<string?> SenderOf(OutlookMail m)
    {
        if (_outlook is not { IsConnected: true } svc) return null;
        try { return await svc.SenderAddressAsync(m.EntryId, m.StoreId); }
        catch (Exception ex) { Store.Log($"sender of an email: {ex.GetType().Name}"); return null; }
    }
}
