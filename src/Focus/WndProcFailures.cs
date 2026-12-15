namespace FocusApp;

/// Exceptions caught in Focus's window hooks (ViewWindow.WndProc, OverlayWindow.WndProc), which would
/// otherwise end Focus. Logged once per window kind and message: a failing hook can see a message many
/// times a second.
static class WndProcFailures
{
    static readonly HashSet<(string, int)> Logged = [];

    public static void Log(string window, int msg, Exception ex)
    {
        lock (Logged)
            if (!Logged.Add((window, msg))) return;
        Store.Log($"{window} WndProc: message 0x{msg:X4} failed (logged once): {ex}");
    }
}
