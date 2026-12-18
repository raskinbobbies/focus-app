using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// "Close view and windows": pure rules and source wiring (pill right-click menu + ViewManager execution).
public class CloseViewAndWindowsTests
{
    [Fact]
    public void NameAndTimingConstantsMatchSpec()
    {
        Assert.Equal("Close view and windows", CloseNames.CloseViewAndWindows);
        Assert.Equal(100, CloseViewWindowsRule.PollIntervalMs);
        Assert.True(CloseViewWindowsRule.PerWindowWaitMs >= 6000);
        Assert.Equal("“Work” stayed open — finish closing its open window(s) first.", CloseViewWindowsRule.StayedOpenToast("Work"));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]  // parked view must not offer Close view and windows
    [InlineData(false, true, false)]
    public void ShowMenuItemOnlyWhenViewIsNotParkedAndHasClosableWindows(bool hasClosableWindows, bool parked, bool expected)
    {
        Assert.Equal(expected, CloseViewWindowsRule.ShowMenuItem(hasClosableWindows, parked));
    }

    [Theory]
    [InlineData(false, false, true, 1, false, true)]   // last view can now be closed
    [InlineData(false, false, true, 2, false, true)]
    [InlineData(false, false, true, 5, false, true)]
    [InlineData(false, false, true, 2, true, false)]   // parked view must not run
    [InlineData(true, false, true, 2, false, false)]   // quitting
    [InlineData(false, true, true, 2, false, false)]   // releasing
    [InlineData(false, false, false, 2, false, false)] // view already gone
    [InlineData(false, false, true, 0, false, false)]  // no views
    public void CanRunEnforcesAllGuards(bool quitting, bool releasing, bool viewExists, int viewCount, bool parked, bool expected)
    {
        Assert.Equal(expected, CloseViewWindowsRule.CanRun(quitting, releasing, viewExists, viewCount, parked));
    }

    [Theory]
    [InlineData(false, false, true, 1, false, true, true)]
    [InlineData(false, false, true, 2, false, false, false)] // user switched views or minimized host
    [InlineData(false, false, true, 2, true, true, false)]   // view parked
    [InlineData(true, false, true, 2, false, true, false)]   // quitting
    public void ShouldContinueRequiresActiveVisibleUnparkedView(
        bool quitting, bool releasing, bool viewExists, int viewCount, bool parked, bool activeVisibleOnHost, bool expected)
    {
        Assert.Equal(expected, CloseViewWindowsRule.ShouldContinue(quitting, releasing, viewExists, viewCount, parked, activeVisibleOnHost));
    }

    [Theory]
    [InlineData(false, false, true, 1, 0, false, true)]   // last view with all windows closed
    [InlineData(false, false, true, 2, 0, false, true)]
    [InlineData(false, false, true, 4, 0, false, true)]
    [InlineData(false, false, true, 2, 0, true, false)]   // parked view must not finish
    [InlineData(false, false, true, 1, 1, false, false)]  // last view still has an open window
    [InlineData(false, false, true, 2, 1, false, false)]  // one window stayed open (e.g., Save prompt)
    [InlineData(false, false, true, 2, 3, false, false)]  // multiple windows stayed open
    [InlineData(true, false, true, 2, 0, false, false)]   // quitting
    [InlineData(false, true, true, 2, 0, false, false)]   // releasing
    [InlineData(false, false, false, 2, 0, false, false)] // view already closed (e.g., auto-closed)
    [InlineData(false, false, true, 0, 0, false, false)]  // no views
    public void ShouldFinishCloseViewOnlyWhenZeroWindowsRemainAndGuardsPass(
        bool quitting, bool releasing, bool viewExists, int viewCount, int remaining, bool parked, bool expected)
    {
        Assert.Equal(expected, CloseViewWindowsRule.ShouldFinishCloseView(quitting, releasing, viewExists, viewCount, remaining, parked));
    }

    [Fact]
    public void AddViewOptionsAddsCloseViewAndWindowsRightAfterCloseView()
    {
        var code = Read("ViewWindow.xaml.cs");
        var options = Body(code, "void AddViewOptions(");
        RestoreListedTests.InOrder(options,
            "Header = \"Close view\", IsEnabled = _workspaces.Count >= 1",
            "menu.Items.Add(close);",
            "if (!ws.Parked && CloseViewWindowsRule.ShowMenuItem(ws.Tabs.Any(t => t is WindowTab { CanCloseWindow: true, Released: false }), ws.Parked))",
            "Header = CloseNames.CloseViewAndWindows",
            "IsEnabled = _workspaces.Count >= 1",
            "\"Close this view and politely close its app windows (apps prompt for unsaved work)\"",
            "Dispatcher.BeginInvoke(() => _ = _views.CloseViewAndWindowsAsync(ws));",
            "menu.Items.Add(closeAll);");
        Assert.DoesNotContain("The last view can't be closed", options);

        var helper = Body(code, "internal void SelectWindowForClose(WindowTab w)");
        Assert.Contains("if (_ws != null && _ws.Tabs.Contains(w)) Select(w, cause: \"its window is closing\");", helper);
    }

    [Fact]
    public void CloseViewAndWindowsAsyncRunsSequentiallyAndChecksParkedAndHostVisibility()
    {
        var code = Read("ViewManager.cs");
        var body = Body(code, "public async Task CloseViewAndWindowsAsync(Workspace ws)");
        RestoreListedTests.InOrder(body,
            "if (ws.Parked || !CloseViewWindowsRule.CanRun(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked)) return;",
            "if (!_closingWithWindows.Add(ws)) return;",
            "var windows = ws.Tabs.OfType<WindowTab>().Where(t => t.CanCloseWindow && !t.Released).ToList();",
            "if (windows.Count == 0)",
            "CloseViewNow(ws);",
            "bool IsActiveVisibleOnHost() => IsShowing(ws) && HostWindowOf(ws) is IViewHost { IsShown: true };",
            "if (!IsActiveVisibleOnHost())",
            "Open(ws, \"close view and windows\");",
            "foreach (var w in windows)",
            "if (!CloseViewWindowsRule.ShouldContinue(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked, IsActiveVisibleOnHost()))",
            "stopped = true;",
            "if (!ws.Tabs.Contains(w) || w.Released) continue;",
            "CloseWindow(w, () => HostWindowOf(ws)?.SelectWindowForClose(w));",
            "while (waited < CloseViewWindowsRule.PerWindowWaitMs",
            "&& CloseViewWindowsRule.ShouldContinue(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked, IsActiveVisibleOnHost())",
            "&& ws.Tabs.Contains(w) && !w.Released)",
            "await Task.Delay(CloseViewWindowsRule.PollIntervalMs);",
            "if (ws.Tabs.Contains(w) && !w.Released)",
            "stalled = true;",
            "break;",
            "if (!stalled && !stopped",
            "&& CloseViewWindowsRule.ShouldFinishCloseView(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, remaining, ws.Parked)",
            "&& IsActiveVisibleOnHost())",
            "CloseViewNow(ws);",
            "if (!stopped && CloseViewWindowsRule.CanRun(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, ws.Parked))",
            "HostWindowOf(ws)?.ShowToast(CloseViewWindowsRule.StayedOpenToast(ws.Name));",
            "_closingWithWindows.Remove(ws);");
        Assert.DoesNotContain("PostMessage", body);
        Assert.DoesNotContain("WM_CLOSE", body);
        Assert.Contains("readonly HashSet<Workspace> _closingWithWindows = [];", code);
    }
}
