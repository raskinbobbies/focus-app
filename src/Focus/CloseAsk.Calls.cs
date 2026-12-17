using System.Runtime.InteropServices;

namespace FocusApp;

/// The real Windows calls. The tests never compile this file: they compile CloseAsk.cs with fake calls instead.
static partial class CloseAsk
{
    const uint WM_CLOSE = 0x0010;
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    // The gated start time, never the one for give-backs.
    static readonly CloseCalls Calls = new(Native.GetPid, HandsOff.LookPid, Native.GetProcessStartTime,
        h => PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero), OfficeDocs.TryCloseWorkbookAsync);
}
