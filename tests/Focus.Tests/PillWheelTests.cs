using System.Text.RegularExpressions;
using FocusApp;
using Xunit;
using static FocusApp.PillWheel;

namespace Focus.Tests;

public class PillWheelTests
{
    [Fact]
    public void StepWrapsBothWays()
    {
        Assert.Equal(1, Step(0, 1, 3));
        Assert.Equal(0, Step(2, 1, 3));   // past the last: the first
        Assert.Equal(2, Step(0, -1, 3));  // before the first: the last
        Assert.Equal(1, Step(0, 4, 3));   // several notches at once
        Assert.Equal(0, Step(1, -7, 3));
        Assert.Equal(0, Step(0, 1, 1));   // a single item stays
    }

    [Fact]
    public void StepFromNoneStartsAtAnEnd()
    {
        Assert.Equal(0, Step(-1, 1, 4));
        Assert.Equal(3, Step(-1, -1, 4));
        Assert.Equal(1, Step(-1, 2, 4));
        Assert.Equal(0, Step(9, 1, 4));   // a stale index counts as none
    }

    [Fact]
    public void StepInAnEmptyListIsNothing() => Assert.Equal(-1, Step(0, 1, 0));

    [Fact]
    public void WholeNotchesAreOneStepEach()
    {
        var w = new WheelSteps();
        Assert.Equal(1, w.Add(-120));     // down: next
        Assert.Equal(-1, w.Add(120));     // up: previous
        Assert.Equal(2, w.Add(-240));
    }

    [Fact]
    public void HighResolutionDeltasAddUpToANotch()
    {
        var w = new WheelSteps();
        Assert.Equal(0, w.Add(-40));
        Assert.Equal(0, w.Add(-40));
        Assert.Equal(1, w.Add(-50));      // 130: one step, 10 left over
        Assert.Equal(0, w.Add(-100));     // 110
        Assert.Equal(1, w.Add(-10));      // 120
    }

    [Fact]
    public void TurningBackDropsTheLeftover()
    {
        var w = new WheelSteps();
        Assert.Equal(0, w.Add(-100));
        Assert.Equal(0, w.Add(40));       // the other way: starts afresh, not 60 short of a step down
        Assert.Equal(-1, w.Add(80));
        w.Reset();
        Assert.Equal(0, w.Add(-119));
    }

    [Fact]
    public void NextSkipsItemsThatAreNotStops()
    {
        var all = new List<string> { "a", "x", "b", "y", "c" };
        bool Stop(string s) => s is "a" or "b" or "c";
        Assert.Equal("b", Next(all, Stop, "a", 1));
        Assert.Equal("a", Next(all, Stop, "c", 1));     // wraps
        Assert.Equal("c", Next(all, Stop, "a", -1));
        Assert.Equal("c", Next(all, Stop, "a", 2));
        Assert.Equal("b", Next(all, Stop, "x", 1));     // from a greyed one: the stop after it
        Assert.Equal("a", Next(all, Stop, "x", -1));    // or the one before it
        Assert.Equal("c", Next(all, Stop, "y", 1));
        Assert.Equal("a", Next(new List<string> { "x", "a" }, Stop, "x", 1));
        Assert.Equal("a", Next(new List<string> { "a", "x" }, Stop, "x", 1)); // wraps from after the last stop
        Assert.Equal("a", Next(new List<string> { "x", "a" }, Stop, "x", -1)); // wraps from before the first
        Assert.Equal("a", Next(all, Stop, null, 1));    // from none: the first
        Assert.Equal("c", Next(all, Stop, "gone", -1)); // from none: the last
        Assert.Null(Next(new List<string> { "x", "y" }, Stop, "x", 1));
    }

    [Fact]
    public void OnlyTabBarTabsThatAreReadyAreStops()
    {
        Assert.True(IsStop(isEmail: false, isClosed: false, helperStopped: false));
        Assert.True(IsStop(isEmail: true, isClosed: false, helperStopped: false));
        Assert.False(IsStop(isEmail: false, isClosed: true, helperStopped: false));   // greyed, admin placeholder too
        Assert.False(IsStop(isEmail: false, isClosed: false, helperStopped: true));
    }

    [Fact]
    public void ByAreaIsTopThenLeftByGroupThenBottom()
    {
        // (name, area, group)
        var tabs = new[] { ("b1", 2, 0), ("t1", 0, 5), ("l-web", 1, 2), ("l-app", 1, 1), ("t2", 0, 0), ("l-app2", 1, 1) };
        var order = ByArea(tabs, t => t.Item2, t => t.Item3).Select(t => t.Item1);
        Assert.Equal(new[] { "t1", "t2", "l-app", "l-app2", "l-web", "b1" }, order);
    }

    [Fact]
    public void FromKeepsTheLastPickWhileNothingElseWasShown()
    {
        string a = "a", b = "b", c = "c";
        var offered = new List<string> { a, b, c };
        Assert.Equal(b, From(offered, a, b, a));          // b was picked (popped out: a still shown): from b
        Assert.Equal(c, From(offered, c, b, a));          // c shown since: from c
        Assert.Equal(a, From(new List<string> { a, c }, a, b, a)); // b went: from what is shown
        Assert.Equal(a, From<string>(offered, a, null, null));
        Assert.Null(From<string>(offered, null, null, null));
    }

    [Fact]
    public void WaitMsKeepsSwitchesApart()
    {
        Assert.Equal(0, WaitMs(1000, long.MinValue / 2)); // never switched: now
        Assert.Equal(0, WaitMs(1000, 1000 - MinSwitchGapMs)); // the gap has passed
        Assert.Equal(0, WaitMs(5000, 1000));
        Assert.Equal(MinSwitchGapMs, WaitMs(1000, 1000)); // just switched: the whole gap
        Assert.Equal(MinSwitchGapMs - 30, WaitMs(1030, 1000));
        Assert.Equal(0, WaitMs(900, 1000)); // a clock that went back: now, never a long wait
    }

    [Fact]
    public void FrontNoteOnlyWhenTheViewDidNotTakeTheForeground()
    {
        Assert.Null(FrontNote(activated: true, raised: true, tabRaised: true, "HwndWrapper"));
        Assert.Equal("in front, not activated (Windows kept the keyboard on Chrome_WidgetWin_1)",
            FrontNote(activated: false, raised: true, tabRaised: true, "Chrome_WidgetWin_1"));
        Assert.Equal("in front, not activated, but the shown tab stays below Notepad",
            FrontNote(activated: false, raised: true, tabRaised: false, "Notepad"));
        Assert.Equal("front refused (MapleStoryClass stays above)",
            FrontNote(activated: false, raised: false, tabRaised: false, "MapleStoryClass"));
    }

    [Fact]
    public void AHandsOffWindowInFrontIsNeverAskedItsClass()
    {
        Assert.Equal("a Hands off app", FrontName(false, () => true, () => throw new InvalidOperationException("asked")));
        Assert.Equal("Notepad", FrontName(false, () => false, () => "Notepad"));
        Assert.Equal("no window", FrontName(true, () => throw new InvalidOperationException("asked"), () => ""));
    }

    [Fact]
    public void WheelRunsEndAfterAGap()
    {
        Assert.False(NewRun(10_000, 10_000 - RunGapMs + 1)); // still the same run
        Assert.True(NewRun(10_000, 10_000 - RunGapMs));
        Assert.True(NewRun(10_000, long.MinValue / 2));      // the first switch
        Assert.True(NewRun(10_000, 20_000));                 // a clock that went back
    }

    [Fact]
    public void PoppedOutViewsAreStopsButParkedOnesAreNot()
    {
        // The rule takes no popped-out flag: a popped-out view is a stop like any other.
        Assert.True(IsViewStop(parked: false));
        Assert.False(IsViewStop(parked: true));
    }

    [Fact]
    public void WheelAndRowClickShareOpenForPoppedOutViews()
    {
        // A row click runs ViewManager.Open(ws) (the view overlay's list); the wheel's switch, over the overlay's
        // views half and the Focus window's view pill alike (one ViewWheel), is that same call, then WheelFront.
        // Comments are stripped first, so only code counts.
        var wheel = Code("ViewWheel.cs");
        var step = wheel[wheel.IndexOf("void Step(int steps)", StringComparison.Ordinal)..];
        var open = step.IndexOf("if (_views.Open(to) == null)", StringComparison.Ordinal);
        var front = step.IndexOf("else _views.WheelFront(to, _log);", StringComparison.Ordinal);
        Assert.True(open >= 0 && front > open, "the wheel's switch is Open(to), then WheelFront(to)");
        Assert.Equal(1, Regex.Count(wheel, @"_views\.Open\("));
        // The overlay's rows (where a click on a view's row runs) call Open for every view, popped out or not.
        var overlay = Code("ViewOverlay.xaml.cs");
        Assert.Contains("SwitcherItem.ForView(ws, ws == last, () => _views.Open(ws))", overlay);
        Assert.DoesNotContain("PoppedOut", overlay[overlay.IndexOf("List<SwitcherItem> Rows()", StringComparison.Ordinal)..][..400]);
        // No second path for popped-out views: the only test is the shared rule, with no pill-specific skip.
        Assert.DoesNotContain("passPoppedOut", wheel);
        Assert.Contains("PillWheel.IsViewStop(v.Parked)", step);
        Assert.DoesNotContain("PoppedOut", wheel);
        // Both pills use the one ViewWheel.
        Assert.Contains("new ViewWheel(_views, Dispatcher, () => closed, \"view pill\", () => _ws)", Code("ViewWindow.xaml.cs"));
        Assert.Contains("new ViewWheel(views, Dispatcher, () => _closed, \"view overlay\", () => _views.LastView)", overlay);
        // The pacing and the apps half are untouched: ViewWheel still goes through WheelPacer, and PillWheel keeps its gap.
        Assert.Contains("new WheelPacer(dispatcher, Step,", wheel);
        Assert.Equal(90, MinSwitchGapMs);
        // No input injection in any file this change touches.
        foreach (var file in new[] { "ViewWheel.cs", "PillWheel.cs", "ViewOverlay.xaml.cs", "ViewWindow.xaml.cs", "ViewManager.Overlay.cs" })
        {
            var code = Code(file);
            Assert.DoesNotContain("SendInput", code);
            Assert.DoesNotContain("keybd_event", code);
            Assert.DoesNotContain("mouse_event", code);
        }
    }

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(-1.0, true)]
    [InlineData(0.5, true)]
    [InlineData(0.51, false)]
    [InlineData(38.0, false)]
    [InlineData(200.0, false)]
    public void ShouldDismissListOnWheel_OnlyWhenListDoesNotNeedVerticalScrolling(double scrollableHeight, bool expected) =>
        Assert.Equal(expected, ShouldDismissListOnWheel(scrollableHeight));

    [Fact]
    public void PillMenusAndOverlayList_DismissAndStepViewsOnMouseWheel()
    {
        var window = SourceText.Read("ViewWindow.xaml.cs");
        var pillClick = SourceText.Body(window, "void Pill_Click(");
        Assert.Contains("menu.PreviewMouseWheel += (_, we) => { if (!IsInSubmenu(we.OriginalSource as DependencyObject, menu)) DismissMenuOnWheel(menu, we); };", pillClick);

        var ctor = SourceText.Body(window, "public ViewWindow(");
        Assert.Contains("ctx.PreviewMouseWheel += (_, we) => DismissMenuOnWheel(ctx, we);", ctor);

        // TabMenu and ShowWindowPicker must NOT dismiss on mouse wheel so users can scroll them normally.
        Assert.DoesNotContain("DismissMenuOnWheel", SourceText.Body(window, "void TabMenu("));
        Assert.DoesNotContain("DismissMenuOnWheel", SourceText.Body(window, "void ShowWindowPicker("));

        var dismiss = SourceText.Body(window, "void DismissMenuOnWheel(");
        Assert.Contains("we.Handled = true;", dismiss);
        Assert.Contains("menu.IsOpen = false;", dismiss);
        Assert.Contains("Dispatcher.BeginInvoke(() => TurnPillWheel(we.Delta));", dismiss);

        var turn = SourceText.Body(window, "void TurnPillWheel(");
        Assert.Contains("if (!_pillWheelClosed && !_views.Quitting && !_renaming) _pillWheel?.Turn(delta);", turn);

        var overlay = SourceText.Read("ViewOverlay.xaml.cs");
        var wheel = SourceText.Body(overlay, "void Wheel(");
        Assert.Contains("if (apps ? _tabWheel.Turn(delta) : _viewWheel.Turn(delta)) CloseList(\"wheel\");", wheel);

        var toggleList = SourceText.Body(overlay, "void ToggleList(");
        Assert.Contains("delta => Wheel(apps, delta)", toggleList);

        var listClass = SourceText.Body(overlay, "sealed class ViewOverlayList : Window");
        Assert.Contains("PreviewMouseWheel += (_, e) =>", listClass);
        Assert.Contains("!PillWheel.ShouldDismissListOnWheel(ScrollableHeight())", listClass);
        Assert.Contains("e.Handled = true;", listClass);
        Assert.Contains("_onWheel(e.Delta);", listClass);
    }

    // A source file with its // comments (and so their text) removed.
    static string Code(string file) => Regex.Replace(Read(file), @"//[^\n]*", "");

    static string Read(string file, [System.Runtime.CompilerServices.CallerFilePath] string me = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", file)).ReplaceLineEndings("\n");
}
