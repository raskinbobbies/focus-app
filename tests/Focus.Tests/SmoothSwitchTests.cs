using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Smooth window open & view-switch rendering (Council audit Area 2) + gated WebView2 Office Online iframe launch.
public class SmoothSwitchTests
{
    // ── RestoreToRect workspace coordinate conversion ──

    [Theory]
    // Primary monitor, bottom taskbar (work origin == monitor origin): identity
    [InlineData(100, 50, 1100, 850, 0, 0, 0, 0, 100, 50, 1100, 850)]
    // Primary monitor, top taskbar (40 px): shifted up by 40
    [InlineData(100, 100, 1100, 900, 0, 0, 0, 40, 100, 60, 1100, 860)]
    // Primary monitor, left taskbar (60 px): shifted left by 60
    [InlineData(200, 50, 1200, 850, 0, 0, 60, 0, 140, 50, 1140, 850)]
    // Secondary monitor on the left (negative X) with top taskbar (40 px)
    [InlineData(-1800, 100, -200, 900, -1920, 0, -1920, 40, -1800, 60, -200, 860)]
    // Secondary monitor on the right with left-docked taskbar (60 px)
    [InlineData(2100, 50, 3100, 850, 1920, 0, 1980, 0, 2040, 50, 3040, 850)]
    // Secondary monitor above primary (negative Y) with left and top offset
    [InlineData(100, -900, 1300, -100, 0, -1080, 50, -1040, 50, -940, 1250, -140)]
    public void ToWorkspaceRect_shifts_screen_rect_by_monitor_work_area_offset(
        int l, int t, int r, int b,
        int monL, int monT, int workL, int workT,
        int expL, int expT, int expR, int expB)
    {
        var ws = WindowOps.ToWorkspaceRect(l, t, r, b, monL, monT, workL, workT);
        Assert.Equal((expL, expT, expR, expB), ws);
        // Width and height are preserved exactly.
        Assert.Equal(r - l, ws.Right - ws.Left);
        Assert.Equal(b - t, ws.Bottom - ws.Top);
        // Exact inverse of CurrentPlacement's workspace -> screen conversion (+ (work - mon)).
        var dx = workL - monL;
        var dy = workT - monT;
        Assert.Equal((l, t, r, b), (ws.Left + dx, ws.Top + dy, ws.Right + dx, ws.Bottom + dy));
    }

    [Fact]
    public void RestoreToRect_sets_rcNormalPosition_via_SetWindowPlacement_and_falls_back_to_Restore()
    {
        var ops = Read("Helper/WindowOps.cs");
        var restoreTo = Body(ops, "public static void RestoreToRect(");
        RestoreListedTests.InOrder(restoreTo,
            "if (saved.ViaHelper || targetScreenRect.Width <= 0 || targetScreenRect.Height <= 0)",
            "Restore(saved, activate);",
            "if (!Native.GetWindowPlacement(h, ref wp))",
            "Native.MonitorFromRect(ref query, Native.MONITOR_DEFAULTTONEAREST);",
            "ToWorkspaceRect(",
            "wp.rcNormalPosition = new Native.RECT { Left = l, Top = t, Right = r, Bottom = b };",
            "wp.showCmd = Native.SW_SHOWNOACTIVATE;",
            "wp.flags = Posting(saved) ? Native.WPF_ASYNCWINDOWPLACEMENT : 0u;",
            "if (!Native.SetWindowPlacement(h, ref wp))",
            "Restore(saved, activate);",
            "saved.HidePosted = false;");

        var vw = Read("ViewWindow.xaml.cs");
        var placeActive = Body(vw, "bool PlaceActiveTab(");
        RestoreListedTests.InOrder(placeActive,
            "var restoreRect = LayoutRect(win, tl, br, clip ?? AreaOf(tl, br));",
            "WindowOps.RestoreToRect(win.Saved, restoreRect, StrayRule.RestoreActivates(_noKeyboard));");

        var pop = Read("ViewWindow.PopOut.cs");
        var placePopped = Body(pop, "void PlacePopped(");
        RestoreListedTests.InOrder(placePopped,
            "var (x, y, cx, cy) = Fit(t, content);",
            "WindowOps.RestoreToRect(t.Saved, target, activate);");

        var showPopped = Body(pop, "void ShowPopped(WindowTab t");
        RestoreListedTests.InOrder(showPopped,
            "var (x, y, cx, cy) = Fit(t, ContentRect());",
            "if (zoomedGone) WindowOps.RestoreToRect(t.Saved, target, activate: false);");
    }

    // ── Double placement & focus bounce elimination ──

    [Fact]
    public void Open_ShowView_BringToFront_and_ShowAdded_avoid_double_placement_and_focus_bounce()
    {
        var vm = Read("ViewManager.cs");
        var open = Body(vm, "public ViewWindow? Open(");
        RestoreListedTests.InOrder(open,
            "var keepPlacedBySwitch = !positionActive;",
            "if (w.View != ws)",
            "var wasShown = ((IViewHost)w).IsShown;",
            "if (wasShown) w.PrepareForSwitch();",
            "w.SwitchTo(ws, cause);",
            "if (wasShown) positionActive = false;",
            "w.ShowView(positionActive);",
            "if (!keepPlacedBySwitch) w.ClearPlacedBySwitch();");

        var vw = Read("ViewWindow.xaml.cs");
        var prep = Body(vw, "internal void PrepareForSwitch()");
        Assert.Contains("if (OwnsForeground() != true || OwnsTaskbarProxy(Native.GetForegroundWindow())) Activate();", prep);

        var showView = Body(vw, "public void ShowView(bool place = true)");
        RestoreListedTests.InOrder(showView,
            "_inShowView = true;",
            "Show();",
            "if (!wasShown) FlushChromeLayout();",
            "BringToFront(place);",
            "finally { _inShowView = false; }");

        Assert.Contains("if (IsVisible && !_inShowView) Resume();", vw);
        Assert.Contains("if (!_inShowView) Resume();", vw);
        Assert.Contains("if (_inShowView || !IsLoaded || !IsVisible || WindowState == WindowState.Minimized || _ws == null) return;",
            Body(vw, "void Resume()"));

        var bring = Body(vw, "void BringToFront(bool place = true)");
        Assert.Contains("if (!OwnsActiveForeground()) Activate();", bring);

        var showAdded = Body(vw, "void IViewHost.ShowAdded(");
        RestoreListedTests.InOrder(showAdded,
            "var alreadyPlaced = !tab.PoppedOut && ReferenceEquals(_placedBySwitch, tab) && ReferenceEquals(_active, tab) && ((IViewHost)this).IsShown;",
            "_placedBySwitch = null;",
            "if (alreadyPlaced)",
            "if (!OwnsActiveForeground()) Activate();",
            "Select(tab, cause: cause);");
    }

    [Fact]
    public void PlacedBySwitch_is_cleared_on_Activate_Unbind_HideView_TabGone_and_Open()
    {
        var vw = Read("ViewWindow.xaml.cs");
        Assert.Contains("_placedBySwitch = null;", Body(vw, "void Activate(TabBase tab)"));
        Assert.Contains("_placedBySwitch = null;", Body(vw, "public void Unbind()"));
        Assert.Contains("_placedBySwitch = null;", Body(vw, "public void HideView("));
        Assert.Contains("_placedBySwitch = null;", Body(vw, "void IViewHost.TabGone("));
        Assert.Contains("internal void ClearPlacedBySwitch() => _placedBySwitch = null;", vw);

        var vm = Read("ViewManager.cs");
        var open = Body(vm, "public ViewWindow? Open(");
        RestoreListedTests.InOrder(open,
            "var keepPlacedBySwitch = !positionActive;",
            "w.ShowView(positionActive);",
            "if (!keepPlacedBySwitch) w.ClearPlacedBySwitch();");
    }

    // ── Unconditional FlushChromeLayout, BuildPanes(place: false) & split-view unfocused panes ──

    [Fact]
    public void SwitchTo_calls_BuildPanes_without_placing_and_flushes_chrome_layout_unconditionally()
    {
        var vw = Read("ViewWindow.xaml.cs");
        var sw = Body(vw, "public void SwitchTo(");
        Assert.DoesNotContain("addressBefore", sw);
        RestoreListedTests.InOrder(sw,
            "if (_compactEmpty) ExitCompactEmpty();",
            "BuildPanes(place: false);",
            "AddressBar.Visibility = Visibility.Collapsed;",
            "RefreshTaskBar();",
            "WatchEmailTabs(next);",
            "FlushChromeLayout();",
            "Select(show ??",
            "if (_active is not WindowTab && ShownLayout() is Split)",
            "if (_active is WebTab) FlushChromeLayout();",
            "PositionActiveWindow();");

        var strips = Read("ViewWindow.PaneStrips.cs");
        var build = Body(strips, "void BuildPanes(bool place = true)");
        Assert.Contains("if (place) PositionActiveWindow();", build);
    }

    // ── Move-while-hidden, deferred warm WebTab hide, OverlayWindow transitions, EdgeBlockers probe-settle ──

    [Fact]
    public void Hidden_windows_move_before_show_and_warm_WebTab_defers_old_window_hide()
    {
        var vw = Read("ViewWindow.xaml.cs");
        var moveHidden = Body(vw, "static bool MoveWhileHiddenIfNeeded(");
        RestoreListedTests.InOrder(moveHidden,
            "if (saved.ViaHelper) return false;",
            "if (Native.IsWindowVisible(h)) return false;",
            "Native.GetWindowRect(h, out var cur)",
            "WindowOps.Place(saved, r.Left, r.Top, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);");
        Assert.DoesNotContain("SWP_SHOWWINDOW", moveHidden);

        var placeActive = Body(vw, "bool PlaceActiveTab(");
        RestoreListedTests.InOrder(placeActive,
            "var movedHidden = MoveWhileHiddenIfNeeded(win.Saved, r);",
            "WindowOps.Place(win.Saved, r.Left, r.Top, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW)");

        var frameless = Body(vw, "bool PlaceFrameless(");
        RestoreListedTests.InOrder(frameless,
            "var movedHidden = MoveWhileHiddenIfNeeded(win.Saved, r);",
            "WindowOps.Place(win.Saved, r.Left, r.Top, r.Width, r.Height,",
            "Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW)");

        var act = Body(vw, "void Activate(TabBase tab)");
        RestoreListedTests.InOrder(act,
            "deferHideOld = oldWin != null && w.View?.CoreWebView2 != null && w.View.Parent == Host",
            "if (deferHideOld)",
            "Dispatcher.BeginInvoke(() =>",
            "HideWindow(toHide);",
            "DispatcherPriority.Render);");
    }

    [Fact]
    public void OverlayWindow_disables_DWM_transitions_on_SourceInitialized()
    {
        var overlay = Read("OverlayWindow.cs");
        var ctor = Body(overlay, "public OverlayWindow(");
        RestoreListedTests.InOrder(ctor,
            "SourceInitialized += (_, _) =>",
            "_hwnd = new WindowInteropHelper(this).Handle;",
            "Native.SetTransitionsDisabled(_hwnd, true);");
    }

    [Fact]
    public void EdgeBlockers_probe_settle_only_replaces_edges_without_full_PositionActiveWindow()
    {
        var edges = Read("ViewWindow.Edges.cs");
        var init = Body(edges, "void InitEdges()");
        RestoreListedTests.InOrder(init,
            "if (ms > 0) await Task.Delay(ms);",
            "if (ms > 0) ReplaceEdgesOnly(w);",
            "else PositionActiveWindow(focusedOnly: true);");

        var replace = Body(edges, "void ReplaceEdgesOnly(WindowTab win)");
        Assert.Contains("PlaceEdges(win, tl, br, cropped, regionOnly);", replace);
        Assert.DoesNotContain("PositionActiveWindow", replace);

        var panes = Read("ViewWindow.Panes.cs");
        var edgesFor = Body(panes, "EdgeBlockers EdgesFor(");
        RestoreListedTests.InOrder(edgesFor,
            "if (ms > 0) await Task.Delay(ms);",
            "if (ms > 0) ReplaceEdgesOnly(w);",
            "else PositionActiveWindow();");
    }
}
