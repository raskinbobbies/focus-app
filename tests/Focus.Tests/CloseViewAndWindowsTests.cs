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
        Assert.Equal(2500, CloseViewWindowsRule.MaxWaitMs);
    }

    [Fact]
    public void ShowMenuItemOnlyWhenViewHasClosableWindows()
    {
        Assert.True(CloseViewWindowsRule.ShowMenuItem(hasClosableWindows: true));
        Assert.False(CloseViewWindowsRule.ShowMenuItem(hasClosableWindows: false));
    }

    [Theory]
    [InlineData(false, false, true, 2, true)]
    [InlineData(false, false, true, 5, true)]
    [InlineData(true, false, true, 2, false)]   // quitting
    [InlineData(false, true, true, 2, false)]   // releasing
    [InlineData(false, false, false, 2, false)] // view already gone
    [InlineData(false, false, true, 1, false)]  // last view
    [InlineData(false, false, true, 0, false)]  // no views
    public void CanRunEnforcesAllGuards(bool quitting, bool releasing, bool viewExists, int viewCount, bool expected)
    {
        Assert.Equal(expected, CloseViewWindowsRule.CanRun(quitting, releasing, viewExists, viewCount));
    }

    [Theory]
    [InlineData(false, false, true, 2, 0, true)]
    [InlineData(false, false, true, 4, 0, true)]
    [InlineData(false, false, true, 2, 1, false)]  // one window stayed open (e.g., Save prompt)
    [InlineData(false, false, true, 2, 3, false)]  // multiple windows stayed open
    [InlineData(true, false, true, 2, 0, false)]   // quitting
    [InlineData(false, true, true, 2, 0, false)]   // releasing
    [InlineData(false, false, false, 2, 0, false)] // view already closed (e.g., auto-closed)
    [InlineData(false, false, true, 1, 0, false)]  // became last view meanwhile
    public void ShouldFinishCloseViewOnlyWhenZeroWindowsRemainAndGuardsPass(
        bool quitting, bool releasing, bool viewExists, int viewCount, int remaining, bool expected)
    {
        Assert.Equal(expected, CloseViewWindowsRule.ShouldFinishCloseView(quitting, releasing, viewExists, viewCount, remaining));
    }

    [Fact]
    public void AddViewOptionsAddsCloseViewAndWindowsRightAfterCloseView()
    {
        var code = Read("ViewWindow.xaml.cs");
        var options = Body(code, "void AddViewOptions(");
        RestoreListedTests.InOrder(options,
            "Header = \"Close view\"",
            "menu.Items.Add(close);",
            "if (CloseViewWindowsRule.ShowMenuItem(ws.Tabs.Any(t => t is WindowTab { CanCloseWindow: true, Released: false })))",
            "Header = CloseNames.CloseViewAndWindows",
            "IsEnabled = _workspaces.Count > 1",
            "\"Close this view and politely close its app windows (apps prompt for unsaved work)\"",
            "\"The last view can't be closed\"",
            "ToolTipService.SetShowOnDisabled(closeAll, true);",
            "Dispatcher.BeginInvoke(() => _ = _views.CloseViewAndWindowsAsync(ws));",
            "menu.Items.Add(closeAll);");

        var helper = Body(code, "internal void SelectWindowForClose(WindowTab w)");
        Assert.Contains("if (_ws != null && _ws.Tabs.Contains(w)) Select(w, cause: \"its window is closing\");", helper);
    }

    [Fact]
    public void CloseViewAndWindowsAsyncRoutesThroughSafeCloseWindowAndCloseViewNow()
    {
        var code = Read("ViewManager.cs");
        var body = Body(code, "public async Task CloseViewAndWindowsAsync(Workspace ws)");
        RestoreListedTests.InOrder(body,
            "if (!CloseViewWindowsRule.CanRun(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count)) return;",
            "if (!_closingWithWindows.Add(ws)) return;",
            "var windows = ws.Tabs.OfType<WindowTab>().Where(t => t.CanCloseWindow && !t.Released).ToList();",
            "if (windows.Count == 0)",
            "CloseViewNow(ws);",
            "foreach (var w in windows)",
            "if (!CloseViewWindowsRule.CanRun(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count)) break;",
            "if (!ws.Tabs.Contains(w) || w.Released) continue;",
            "CloseWindow(w, () => HostWindowOf(ws)?.SelectWindowForClose(w));",
            "CloseViewWindowsRule.MaxWaitMs",
            "await Task.Delay(CloseViewWindowsRule.PollIntervalMs);",
            "CloseViewWindowsRule.ShouldFinishCloseView(Quitting, WindowGuard.Releasing, Views.Contains(ws), Views.Count, remaining)",
            "CloseViewNow(ws);",
            "_closingWithWindows.Remove(ws);");
        Assert.DoesNotContain("PostMessage", body);
        Assert.DoesNotContain("WM_CLOSE", body);
        Assert.Contains("readonly HashSet<Workspace> _closingWithWindows = [];", code);
    }
}
