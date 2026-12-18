using System.Xml.Linq;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Main window taskbar persistence: closing the main window minimizes it instead of hiding from the taskbar,
/// unbound main only hides while another Focus window is visible on the taskbar, every hide/close logs diagnostics,
/// TaskbarCreated/TaskbarButtonCreated recover Focus's DWM iconic previews without blocking WndProc,
/// CloseWithUndo falls back to the tray when minimized, and unbound main with existing views stays actionable.
public class TaskbarPersistenceTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    sealed record FakeHost(string Name, bool IsVisible, bool IsMinimized)
    {
        public bool IsShown => IsVisible && !IsMinimized;
    }

    [Theory]
    [InlineData(true, MainCloseAction.Minimize)]
    [InlineData(false, MainCloseAction.HideToTray)]
    public void CloseAction_minimizes_shared_main_and_hides_popped_out(bool shared, MainCloseAction expected) =>
        Assert.Equal(expected, TaskbarRules.CloseAction(shared));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ShouldHideMainWhenUnbound_only_hides_when_another_host_is_visible(bool anyOtherVisible, bool expected) =>
        Assert.Equal(expected, TaskbarRules.ShouldHideMainWhenUnbound(anyOtherVisible));

    [Theory]
    [InlineData(true, true, "close button")]
    [InlineData(true, false, "close button")]
    [InlineData(false, true, "SC_CLOSE")]
    [InlineData(false, false, "WM_CLOSE")]
    public void CloseSource_distinguishes_button_syscommand_and_external_wm_close(bool fromButton, bool fromSysCommand, string expected) =>
        Assert.Equal(expected, TaskbarRules.CloseSource(fromButton, fromSysCommand));

    [Theory]
    [InlineData(0xC123, 0xC123, true, 1, true)]
    [InlineData(0, 0, true, 1, false)]          // unregistered message (0 == WM_NULL) never matches
    [InlineData(0xC123, 0xC124, true, 1, false)]
    [InlineData(0xC123, 0xC123, false, 1, false)] // hidden window stays hidden
    [InlineData(0xC123, 0xC123, true, 0, false)]  // no HWND yet
    public void ShouldHandleTaskbarCreated_requires_registered_message_visible_window_and_hwnd(
        int registered, int msg, bool visible, int hwnd, bool expected) =>
        Assert.Equal(expected, TaskbarRules.ShouldHandleTaskbarCreated(registered, msg, visible, new IntPtr(hwnd)));

    [Theory]
    [InlineData(0xC456, 0xC456, true, 1, true)]
    [InlineData(0, 0, true, 1, false)]
    [InlineData(0xC456, 0xC457, true, 1, false)]
    [InlineData(0xC456, 0xC456, false, 1, false)]
    [InlineData(0xC456, 0xC456, true, 0, false)]
    public void ShouldHandleTaskbarButtonCreated_requires_registered_message_visible_window_and_hwnd(
        int registered, int msg, bool visible, int hwnd, bool expected) =>
        Assert.Equal(expected, TaskbarRules.ShouldHandleTaskbarButtonCreated(registered, msg, visible, new IntPtr(hwnd)));

    [Fact]
    public void PickUndoHost_returns_null_when_all_hosts_are_minimized_or_hidden_and_picks_first_shown_host()
    {
        var minimizedMain = new FakeHost("main", IsVisible: true, IsMinimized: true);
        var hiddenPopped = new FakeHost("pop1", IsVisible: false, IsMinimized: false);
        var shownPopped = new FakeHost("pop2", IsVisible: true, IsMinimized: false);

        // Minimized main cannot show an in-window Undo toast -> returns null for tray fallback.
        Assert.Null(TaskbarRules.PickUndoHost([minimizedMain, hiddenPopped], h => h.IsShown));

        // When another host is visible and not minimized, it wins over minimized/hidden ones.
        Assert.Equal(shownPopped, TaskbarRules.PickUndoHost([minimizedMain, hiddenPopped, shownPopped], h => h.IsShown));
    }

    [Fact]
    public void DescribeEmptyState_distinguishes_zero_views_from_unbound_main_with_existing_views()
    {
        var zero = TaskbarRules.DescribeEmptyState(hasBoundView: false, totalViews: 0);
        Assert.Equal(EmptyStateKind.NoViews, zero.Kind);
        Assert.Equal("No views yet", zero.Title);
        Assert.False(zero.OverviewEnabled);

        var allElsewhere = TaskbarRules.DescribeEmptyState(hasBoundView: false, totalViews: 2);
        Assert.Equal(EmptyStateKind.AllPoppedOrParked, allElsewhere.Kind);
        Assert.Equal("All views are popped out or parked", allElsewhere.Title);
        Assert.NotEqual("No views yet", allElsewhere.Title);
        Assert.True(allElsewhere.OverviewEnabled);

        var emptyView = TaskbarRules.DescribeEmptyState(hasBoundView: true, totalViews: 1);
        Assert.Equal(EmptyStateKind.HasView, emptyView.Kind);
        Assert.Equal("This view is empty", emptyView.Title);
        Assert.True(emptyView.OverviewEnabled);
    }

    [Fact]
    public void CloseTooltip_and_HelpText_reflect_minimize_on_main_and_hide_on_popped_out()
    {
        Assert.Contains("Minimize", TaskbarRules.CloseTooltip(shared: true), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tray", TaskbarRules.CloseTooltip(shared: true), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Hide", TaskbarRules.CloseTooltip(shared: false), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("taskbar", TaskbarRules.CloseHelpText(shared: true), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Hides", TaskbarRules.CloseHelpText(shared: false), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Main_window_close_preserves_close_all_batch_and_last_popped_out_keeps_main_on_taskbar()
    {
        var vm = SourceText.Read("ViewManager.cs");
        var closeView = SourceText.Body(vm, "public void CloseView(ViewWindow w)");
        RestoreListedTests.InOrder(closeView,
            "var batch = w.IsVisible && DateTime.UtcNow - _lastCloseDone < CloseAllGap;",
            "if (!batch) _closeBatch.Clear();",
            "if (TaskbarRules.CloseAction(w.Shared) == MainCloseAction.Minimize)",
            "ClearPendingCloses(w);",
            "w.MinimizeFromClose();",
            "v.ReopenAtStart = true;",
            "Save();",
            "_lastCloseDone = DateTime.UtcNow;",
            "return;",
            "var last = !AllWindows.Any(v => v != w && v.IsVisible);",
            "if (last) EnsureMainOnTaskbarMinimized(\"last popped-out window closed\");",
            "w.HideView(\"popped-out window close\");",
            "if (!w.Shared && w.View is { } ws) _closeBatch.Add(ws);");

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var minClose = SourceText.Body(vw, "internal void MinimizeFromClose()");
        RestoreListedTests.InOrder(minClose,
            "if (!IsVisible || WindowState == WindowState.Minimized) return;",
            "CaptureBeforeMinimize();",
            "_views.RememberPopped();",
            "WindowState = WindowState.Minimized;");
    }

    [Fact]
    public void Close_button_tooltip_and_unbound_empty_buttons_are_wired_in_ViewWindow()
    {
        var doc = XDocument.Parse(SourceText.Read("ViewWindow.xaml")).Root!;
        var closeBtn = doc.Descendants(P + "Button").Single(b => (string?)b.Attribute(X + "Name") == "CloseButton");
        Assert.Equal("Close_Click", (string?)closeBtn.Attribute("Click"));
        Assert.Contains("Minimize", (string?)closeBtn.Attribute("ToolTip") ?? "", StringComparison.OrdinalIgnoreCase);

        var unboundPanel = doc.Descendants(P + "StackPanel").Single(p => (string?)p.Attribute(X + "Name") == "UnboundViewsButtons");
        Assert.Equal("Collapsed", (string?)unboundPanel.Attribute("Visibility"));
        Assert.Contains(unboundPanel.Descendants(P + "Button"), b => (string?)b.Attribute("Click") == "Overview_Click");
        Assert.Contains(unboundPanel.Descendants(P + "Button"), b => (string?)b.Attribute("Click") == "NewViewEmpty_Click");

        var caption = SourceText.Read("ViewWindow.Caption.cs");
        var closeClick = SourceText.Body(caption, "void Close_Click(");
        RestoreListedTests.InOrder(closeClick,
            "_closeFromButton = true;",
            "SystemCommands.CloseWindow(this);");

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("CloseButton.ToolTip = TaskbarRules.CloseTooltip(shared);", vw);
        Assert.Contains("AutomationProperties.SetHelpText(CloseButton, TaskbarRules.CloseHelpText(shared));", vw);

        var onClosing = SourceText.Body(vw, "protected override void OnClosing(");
        RestoreListedTests.InOrder(onClosing,
            "var source = TaskbarRules.CloseSource(_closeFromButton, _closeFromSysCommand);",
            "_closeFromButton = false;",
            "_closeFromSysCommand = false;",
            "if (_destroying || _views.Quitting) { DisposeWebViews(); return; }",
            "e.Cancel = true;",
            "Store.Log($\"view window ({(Shared ? \"main\" : \"popped out\")}) close ({source}) -> {(Shared ? \"minimize\" : \"hide to tray\")}\");",
            "SavePlacement();",
            "_views.CloseView(this);");

        var hideView = SourceText.Body(vw, "public void HideView(string reason = \"\")");
        RestoreListedTests.InOrder(hideView,
            "Store.Log($\"view window ({(Shared ? \"main\" : \"popped out\")}) hide: {reason}\");",
            "_taskbarButtonReady = false;");
    }

    [Fact]
    public void Unbound_main_window_never_hides_when_no_other_Focus_window_is_visible_and_CloseWithUndo_uses_IsShown()
    {
        var vm = SourceText.Read("ViewManager.cs");
        var helper = SourceText.Body(vm, "void HideMainIfOtherVisible(");
        Assert.Contains("HasOtherVisibleWindow(ViewWindow exclude) => AllWindows.Any(v => v != exclude && v.IsVisible);", vm);
        RestoreListedTests.InOrder(helper,
            "if (TaskbarRules.ShouldHideMainWhenUnbound(HasOtherVisibleWindow(main)))",
            "if (keepToast) KeepToast(main);",
            "main.HideView(reason);");

        var popOut = SourceText.Body(vm, "void PopOutNow(");
        RestoreListedTests.InOrder(popOut,
            "Open(ws);",
            "if (main.View == null) HideMainIfOtherVisible(main, \"pop out left no docked view\");");
        Assert.DoesNotContain("main.HideView(", popOut);

        var closeUndo = SourceText.Body(vm, "void CloseWithUndo(");
        RestoreListedTests.InOrder(closeUndo,
            "host = shown ? Open(",
            "TaskbarRules.PickUndoHost(",
            "((IViewHost)v).IsShown",
            "_main is IViewHost { IsShown: true }",
            "HideMainIfOtherVisible(w, \"delete view left no docked view\", keepToast: true);");
        Assert.DoesNotContain("w.HideView(", closeUndo);

        var restore = SourceText.Body(vm, "void Restore(ClosedView c)");
        RestoreListedTests.InOrder(restore,
            "Open(ws);",
            "if (ws.PoppedOut && _main is { IsVisible: true, View: null }) HideMainIfOtherVisible(_main, \"restore popped-out view\");");
        Assert.DoesNotContain("_main.HideView(", restore);

        var park = SourceText.Body(SourceText.Read("ViewManager.Park.cs"), "async Task ParkAsync(");
        RestoreListedTests.InOrder(park,
            "if (!HasOtherVisibleWindow(w)) EnsureMainOnTaskbarMinimized(\"last popped-out view parked\");",
            "w.HideView(\"park popped-out view\");",
            "w.SuspendView(ws); w.Unbind(); HideMainIfOtherVisible(w, \"park left no docked view\", keepToast: true);");

        var drop = SourceText.Body(SourceText.Read("ViewManager.Guards.cs"), "void DropUnusedView(");
        Assert.Contains("HideMainIfOtherVisible(w, \"drop unused view left no docked view\", keepToast: true);", drop);
        Assert.DoesNotContain("w.HideView(", drop);
    }

    [Fact]
    public void TaskbarCreated_and_TaskbarButtonCreated_follow_MSDN_contract_without_blocking_WndProc()
    {
        var native = SourceText.Read("Native.cs");
        Assert.Contains("RegisterWindowMessage(string name);", native);

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("WM_TASKBARCREATED = Native.RegisterWindowMessage(\"TaskbarCreated\");", vw);
        Assert.Contains("WM_TASKBARBUTTONCREATED = Native.RegisterWindowMessage(\"TaskbarButtonCreated\");", vw);

        var wndProc = SourceText.Body(vw, "IntPtr WndProc(");
        Assert.Contains("if (TaskbarRules.ShouldHandleTaskbarCreated(WM_TASKBARCREATED, msg, IsVisible, _hwnd))", wndProc);
        Assert.Contains("OnTaskbarCreated();", wndProc);
        Assert.Contains("if (TaskbarRules.ShouldHandleTaskbarButtonCreated(WM_TASKBARBUTTONCREATED, msg, IsVisible, _hwnd))", wndProc);
        Assert.Contains("OnTaskbarButtonCreated();", wndProc);
        Assert.Contains("(wParam.ToInt64() & 0xFFF0) == SC_CLOSE) _closeFromSysCommand = true;", wndProc);

        var createdHook = SourceText.Body(vw, "protected virtual void OnTaskbarCreated()");
        Assert.Contains("_taskbarButtonReady = false;", createdHook);
        Assert.Contains("TaskbarCreated?.Invoke();", createdHook);
        Assert.DoesNotContain("TaskbarButtons.Add", createdHook);
        Assert.DoesNotContain("TaskbarButtons.Reset", createdHook);

        var btnHook = SourceText.Body(vw, "protected virtual void OnTaskbarButtonCreated()");
        RestoreListedTests.InOrder(btnHook,
            "_taskbarButtonReady = true;",
            "IconicBitmaps.Enable(_hwnd);",
            "InvalidatePreviews();",
            "TaskbarButtonCreated?.Invoke();");
    }
}
