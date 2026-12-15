using FocusApp;
using Xunit;
using static FocusApp.OverlayDismissRule;

namespace Focus.Tests;

public class ViewOverlayDismissTests
{
    static readonly IntPtr Overlay = new(0x1000);
    static readonly IntPtr List = new(0x2000);
    static readonly IntPtr PreviousApp = new(0x3000);
    static readonly IntPtr OtherApp = new(0x4000);

    [Fact]
    public void ShouldCloseOnForeground_keeps_list_open_during_grace_window()
    {
        Assert.Equal(250, OpenGraceMs);
        Assert.False(ShouldCloseOnForeground(OtherApp, Overlay, List, PreviousApp, nowMs: 1000, keepUntilMs: 1250));
        Assert.False(ShouldCloseOnForeground(OtherApp, Overlay, List, PreviousApp, nowMs: 1249, keepUntilMs: 1250));
        // Once the grace window expires, a genuine new foreground window closes the list.
        Assert.True(ShouldCloseOnForeground(OtherApp, Overlay, List, PreviousApp, nowMs: 1250, keepUntilMs: 1250));
        Assert.True(ShouldCloseOnForeground(OtherApp, Overlay, List, PreviousApp, nowMs: 1500, keepUntilMs: 1250));
    }

    [Fact]
    public void ShouldCloseOnForeground_ignores_zero_and_self_windows()
    {
        Assert.False(ShouldCloseOnForeground(IntPtr.Zero, Overlay, List, PreviousApp, nowMs: 2000, keepUntilMs: 0));
        Assert.False(ShouldCloseOnForeground(Overlay, Overlay, List, PreviousApp, nowMs: 2000, keepUntilMs: 0));
        Assert.False(ShouldCloseOnForeground(List, Overlay, List, PreviousApp, nowMs: 2000, keepUntilMs: 0));
        // When no list handle is present yet, a genuine other foreground window still closes.
        Assert.True(ShouldCloseOnForeground(OtherApp, Overlay, IntPtr.Zero, PreviousApp, nowMs: 2000, keepUntilMs: 0));
    }

    [Fact]
    public void ShouldCloseOnForeground_ignores_stale_event_for_window_already_in_front_at_open()
    {
        Assert.False(ShouldCloseOnForeground(PreviousApp, Overlay, List, PreviousApp, nowMs: 5000, keepUntilMs: 0));
        // When no prior foreground window was recorded, another foreground window closes.
        Assert.True(ShouldCloseOnForeground(OtherApp, Overlay, List, IntPtr.Zero, nowMs: 5000, keepUntilMs: 0));
    }

    [Fact]
    public void ShouldCloseOnForeground_closes_for_genuine_new_foreground_window()
    {
        Assert.True(ShouldCloseOnForeground(OtherApp, Overlay, List, PreviousApp, nowMs: 5000, keepUntilMs: 1250));
    }

    [Fact]
    public void ViewOverlay_NoActivate_handles_WM_POINTERACTIVATE_with_PA_NOACTIVATE()
    {
        var code = SourceText.Read("ViewOverlay.xaml.cs");
        Assert.Contains("WM_POINTERACTIVATE = 0x024B", code);
        Assert.Contains("PA_NOACTIVATE = 3", code);

        var noActivate = SourceText.Body(code, "internal static void NoActivate(");
        Assert.Contains("if (msg == WM_MOUSEACTIVATE) { handled = true; return new IntPtr(MA_NOACTIVATE); }", noActivate);
        Assert.Contains("if (msg == WM_POINTERACTIVATE) { handled = true; return new IntPtr(PA_NOACTIVATE); }", noActivate);
    }

    [Fact]
    public void ViewOverlay_ForegroundMoved_and_ToggleList_wire_OverlayDismissRule()
    {
        var code = SourceText.Read("ViewOverlay.xaml.cs");

        var fgMoved = SourceText.Body(code, "void ForegroundMoved(IntPtr fg)");
        Assert.Contains("OverlayDismissRule.ShouldCloseOnForeground(fg, _hwnd, _list?.Hwnd ?? _taskPopover?.Hwnd ?? IntPtr.Zero, _listOpenedOverFg, Environment.TickCount64, _keepListUntil)", fgMoved);
        Assert.Contains("CloseList(\"foreground\")", fgMoved);
        Assert.DoesNotContain("_keepListUntil = 0;", fgMoved);

        var toggleList = SourceText.Body(code, "void ToggleList(bool apps)");
        Assert.Contains("_listOpenedOverFg = Native.GetForegroundWindow();", toggleList);
        Assert.Contains("Math.Max(_keepListUntil, Environment.TickCount64 + OverlayDismissRule.OpenGraceMs)", toggleList);
        Assert.Contains("CloseList(\"toggle\")", toggleList);
        Assert.Contains("l.Closed += (_, _) => { if (_list == l) { _list = null; _listOpenedOverFg = IntPtr.Zero; } };", toggleList);

        var togglePopover = SourceText.Body(code, "void ToggleTaskPopover()");
        Assert.Contains("_listOpenedOverFg = Native.GetForegroundWindow();", togglePopover);
        Assert.Contains("Math.Max(_keepListUntil, Environment.TickCount64 + OverlayDismissRule.OpenGraceMs)", togglePopover);
        Assert.Contains("pop.Closed += (_, _) => { if (_taskPopover == pop) { _taskPopover = null; if (_list == null) _listOpenedOverFg = IntPtr.Zero; } };", togglePopover);

        var closeList = SourceText.Body(code, "void CloseList(string reason = \"\")");
        Assert.Contains("_listOpenedOverFg = IntPtr.Zero;", closeList);
        Assert.Contains("_list?.Dismiss(reason);", closeList);

        var closePopover = SourceText.Body(code, "void CloseTaskPopover()");
        Assert.Contains("if (_taskPopover != null && _list == null) _listOpenedOverFg = IntPtr.Zero;", closePopover);

        var listClass = SourceText.Body(code, "sealed class ViewOverlayList : Window");
        Assert.Contains("internal IntPtr Hwnd => _hwnd;", listClass);
        Assert.Contains("public void Dismiss(string reason = \"\")", listClass);
        Assert.Contains("Store.Log($\"view overlay list: dismissed ({reason})\")", listClass);
        Assert.Contains("Dismiss(\"escape\")", listClass);
        Assert.Contains("Dismiss(\"outside click\")", listClass);
        Assert.Contains("Dismiss(\"row click\")", listClass);

        var popoverCode = SourceText.Read(Path.Combine("Tasks", "TaskPillPopover.cs"));
        Assert.Contains("internal IntPtr Hwnd => _hwnd;", popoverCode);

        var checkFullScreen = SourceText.Body(code, "void CheckFullScreen()");
        Assert.Contains("CloseList(\"hidden\")", checkFullScreen);

        var move = SourceText.Body(code, "void Move()");
        Assert.Contains("Math.Max(Native.GetSystemMetrics(SM_CXDRAG), Px(4))", move);
        Assert.Contains("Math.Max(Native.GetSystemMetrics(SM_CYDRAG), Px(4))", move);
        Assert.Contains("CloseList(\"drag\")", move);
    }
}
