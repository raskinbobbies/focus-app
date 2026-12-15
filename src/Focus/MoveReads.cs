namespace FocusApp;

/// MoveCheck's reads, in their own file so that the tests can build it with fakes.
static class MoveReads
{
    /// savedPid, savedStart: the window's when it was attached (AttachedWindow).
    public static MoveSeen Check(IntPtr hwnd, uint savedPid, long savedStart) => MoveCheck.Check(savedPid, savedStart,
        () => Native.GetPid(hwnd), HandsOff.LookPid, Native.StartTimeToUndo, () => WindowOps.OwnedByFocus(hwnd));
}
