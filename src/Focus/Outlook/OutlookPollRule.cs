namespace FocusApp.Outlook;

/// How often OutlookService checks on Outlook (pure, unit-tested). Events do most of the work: Quit,
/// NewExplorer and an explorer's Close while connected, and an Outlook window being created while not
/// (OutlookMainWindow.NoteCreated). The poll is only a safety net, fast for a short while after one of
/// those, so Focus attaches as soon as a starting Outlook lets it and catches the main window up.
public static class OutlookPollRule
{
    public const long FastMs = 3000, SlowMs = 30_000;
    /// An Outlook window appeared: Outlook may take a while before it can be attached to (it registers
    /// for COM late), so try every FastMs for this long.
    public const long AttachHurryMs = 120_000;
    /// An explorer opened or closed: its window, or its leaving the list, can lag the event.
    public const long ExplorerHurryMs = 10_000;

    /// The poll interval. denied: an elevated Outlook refused us (it stays that way until it restarts).
    /// hurryUntil: on the same clock as now; fast until then.
    public static long IntervalMs(bool connected, bool denied, long now, long hurryUntil) =>
        !connected && denied ? SlowMs : now < hurryUntil ? FastMs : SlowMs;

    /// An Outlook window was created by process pid: worth checking on Outlook now? While connected, only
    /// for a window of another process than the connected one (connectedPid): ours went away without a
    /// Quit and a new one started. Not connected: unless it's the Outlook that refused us (deniedPid; 0
    /// when none did).
    public static bool AttachOnWindow(bool connected, uint pid, uint connectedPid, uint deniedPid) =>
        pid != 0 && (connected ? pid != connectedPid : pid != deniedPid);

    /// The attach found Outlook running but not ready for COM yet (starting) in process pid: poll fast for
    /// a while? Once per process (hurriedPid: the one hurried for last), so an Outlook that never gets
    /// ready (another integrity level, say) isn't polled fast forever.
    public static bool HurryWhileStarting(bool starting, uint pid, uint hurriedPid) =>
        starting && pid != 0 && pid != hurriedPid;
}
