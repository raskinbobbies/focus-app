using System;
using System.Runtime.InteropServices;
using static FocusHelper.Native;

namespace FocusHelper;

/// The helper's own WinEvent hook (out of context, on the pumping main thread):
/// - MOVESIZESTART / MOVESIZEEND: the user started / finished dragging a window. At the end, cursor and
///   the helper's own strip targets are read right now, never reused from an earlier reading (Ops.NoteDrop).
/// - OBJECT_DESTROY: an adopted window closed; its record goes, so a reused HWND number is never touched.
/// Any process can raise these events for any HWND (NotifyWinEvent), and Windows reports the window's own
/// thread for them, so a move/size event counts only if that thread really is in its move loop for the
/// window (Ops.InMoveSize, GetGUIThreadInfo).
static unsafe class Hooks
{
    static bool _drag, _destroy; // pump thread only

    /// After the client check (Program.Serve): an adopted or reclaimed window's end. Opens no process (Ops.Forget).
    public static void InstallDestroy()
    {
        if (_destroy) return;
        _destroy = true;
        SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_DESTROY, IntPtr.Zero, &OnEvent, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    /// Once Focus's Hands off list is in (Program.ListArrived): before it, the helper follows no drag at all.
    public static void InstallDrag()
    {
        if (_drag) return;
        _drag = true;
        SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, &OnEvent, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    [UnmanagedCallersOnly] // x64 has one calling convention
    static void OnEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            Strip.Poll(); // first: any event, forged or not, keeps the strip's ticks coming
            if (idObject != OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero) return;
            if (ev == EVENT_SYSTEM_MOVESIZESTART) Ops.NoteDragStart(hwnd, thread);
            else if (ev == EVENT_SYSTEM_MOVESIZEEND) Ops.NoteDrop(hwnd, thread);
            else if (ev == EVENT_OBJECT_DESTROY) Ops.Forget(hwnd, thread);
        }
        catch { /* never let an exception cross into user32 */ }
    }
}
