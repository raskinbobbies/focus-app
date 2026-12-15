namespace FocusApp;

/// Which classic-Outlook explorer window (Inbox, Calendar, People, a folder opened in a new window) is
/// Outlook's main window. Only the main window stays on the desktop (build plan 2i, changed 2026-11-26);
/// the other explorers are ordinary app windows that can join views.
///
/// The rule: the main window is the oldest explorer still open. Outlook quits when its last explorer
/// closes, so closing the main window hands the role to the next oldest.
/// - Connected to Outlook (OutlookService): the first item of Application.Explorers, which Outlook keeps
///   in opening order.
/// - Not connected: Focus works it out itself. When Outlook creates a window and exactly one other
///   explorer exists (shown or hidden to the tray; tabs don't count), that one is the main window; so is
///   the only explorer when there is just one. Otherwise it can't be told.
/// - When unsure, refuse: with several explorers and no answer, every one is refused (as before this
///   change), and so is every other one while the noted main window is hidden.
/// A tab that becomes the main window goes back to the desktop (ViewManager.CheckOutlookTabs): Outlook
/// must never sit hidden inside Focus as its only explorer.
static class OutlookMainWindow
{
    public const string ExplorerClass = "rctrl_renwnd32";

    /// Outlook's own answer while Focus is connected (OutlookService.MainExplorer), else zero.
    public static Func<IntPtr>? FromCom { get; set; }

    /// An Outlook window was created (by process pid): OutlookService attaches then, rather than polling
    /// for Outlook every few seconds.
    public static Action<uint>? WindowCreated { get; set; }

    // Per OUTLOOK.EXE process, the main window as last worked out. UI thread only.
    static readonly Dictionary<uint, IntPtr> Known = new();

    /// hwnd is an explorer of Outlook process pid: is it the main window? True when it can't be told.
    public static bool IsMain(IntPtr hwnd, uint pid)
    {
        if (Com(pid) is { } com) return hwnd == com;
        var open = Explorers(pid);
        if (Live(pid) is { } known)
            return hwnd == known || (!Native.IsWindowVisible(known) && open.Any(h => h != known));
        if (open.Count != 1) return true;
        Remember(pid, open[0]);
        return hwnd == open[0];
    }

    /// For a tab: true only when it surely is the main window now (Outlook says so, or no explorer of pid
    /// is left on the desktop, shown or hidden).
    public static bool SurelyMain(IntPtr hwnd, uint pid) =>
        Com(pid) is { } com ? hwnd == com : Explorers(pid).Count == 0;

    static IntPtr? Com(uint pid)
    {
        var com = FromCom?.Invoke() ?? IntPtr.Zero;
        return com != IntPtr.Zero && Native.IsWindow(com) && Native.GetPid(com) == pid ? com : null;
    }

    /// EVENT_OBJECT_CREATE for any window: cheap unless it is an Outlook window. The new window is not the
    /// oldest, so with exactly one other explorer open, that one is the main window.
    public static void NoteCreated(IntPtr hwnd)
    {
        if (Native.GetClass(hwnd) != ExplorerClass) return;
        var pid = Native.GetPid(hwnd);
        WindowCreated?.Invoke(pid);
        if (Live(pid) != null) return;
        var others = Explorers(pid).Where(h => h != hwnd).ToList();
        if (others.Count == 1) Remember(pid, others[0]);
    }

    static void Remember(uint pid, IntPtr hwnd)
    {
        foreach (var dead in Known.Where(k => !Native.IsWindow(k.Value)).Select(k => k.Key).ToList()) Known.Remove(dead);
        Known[pid] = hwnd;
        Store.Log($"Outlook main window: \"{Native.GetTitle(hwnd)}\"");
    }

    /// The main window noted for pid, if it is still open (and the handle not reused by another window).
    static IntPtr? Live(uint pid) =>
        Known.TryGetValue(pid, out var h) && Native.IsWindow(h) && Native.GetPid(h) == pid && Native.GetClass(h) == ExplorerClass
            && IsExplorerTitle(Native.GetTitle(h)) ? h : null;

    /// pid's explorers on the desktop, shown or hidden: unowned (not a tab) and titled "… - Outlook".
    static List<IntPtr> Explorers(uint pid)
    {
        var found = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (Native.GetPid(h) == pid && Native.GetWindow(h, Native.GW_OWNER) == IntPtr.Zero
                && Native.GetClass(h) == ExplorerClass && IsExplorerTitle(Native.GetTitle(h)))
                found.Add(h);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// Explorers' titles end with "Outlook" ("Calendar - me@x.com - Outlook"); email windows' don't.
    public static bool IsExplorerTitle(string title) =>
        !string.IsNullOrWhiteSpace(title) && title.TrimEnd().EndsWith("Outlook", StringComparison.OrdinalIgnoreCase);
}
