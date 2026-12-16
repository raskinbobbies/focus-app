using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

/// Launching an email from Task: one placement of the new tab, no stale layout, an inspector grabbed quickly.
public class SmoothEmailLaunchTests
{
    [Theory]
    [InlineData(0, 15)]
    [InlineData(9, 15)]
    [InlineData(10, 100)]
    [InlineData(29, 100)]
    public void TitlePollDelayMs_is_quick_first_then_slow(int attempt, int expected)
        => Assert.Equal(expected, TaskMailRules.TitlePollDelayMs(attempt));

    [Fact]
    public void TitlePoll_covers_the_old_two_second_wait()
    {
        var total = Enumerable.Range(0, TaskMailRules.TitlePollAttempts).Sum(TaskMailRules.TitlePollDelayMs);
        Assert.InRange(total, 2000, 2300);
    }

    [Fact]
    public void Both_outlook_title_waits_use_the_helper()
    {
        var src = SourceText.Read("ViewManager.Outlook.cs");
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(src, @"TaskMailRules\.TitlePollDelayMs\(i\)").Count);
        Assert.DoesNotContain("Task.Delay(100)", src);
    }

    static string Body(string src, string start)
    {
        var i = src.IndexOf(start, StringComparison.Ordinal);
        Assert.True(i >= 0, start);
        var open = src.IndexOf('{', i);
        var depth = 0;
        for (var j = open; j < src.Length; j++)
        {
            if (src[j] == '{') depth++;
            else if (src[j] == '}' && --depth == 0) return src[open..(j + 1)];
        }
        throw new InvalidOperationException(start);
    }

    [Fact]
    public void ShowAdded_raises_the_window_then_selects_once_without_BringToFront()
    {
        var body = Body(SourceText.Read("ViewWindow.xaml.cs"), "void IViewHost.ShowAdded(");
        var activate = body.IndexOf("Activate();", StringComparison.Ordinal);
        var select = body.IndexOf("Select(tab, cause: cause);", StringComparison.Ordinal);
        Assert.True(activate >= 0 && select > activate);
        Assert.Contains("WindowState.Minimized", body);
        Assert.Contains("Show();", body);
        Assert.DoesNotContain("BringToFront", body);
        Assert.DoesNotContain("PositionActiveWindow", body);
    }

    [Fact]
    public void AddWindowNow_opens_without_placing_the_previous_tab()
    {
        var vm = SourceText.Read("ViewManager.cs");
        var body = Body(vm, "void AddWindowNow(");
        Assert.Contains("Open(target, cause, positionActive: false)", body);
        Assert.True(body.IndexOf("positionActive: false", StringComparison.Ordinal) < body.IndexOf("ShowAdded(", StringComparison.Ordinal));
        Assert.Contains("w.ShowView(positionActive);", vm);
        var vw = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("if (place) PositionActiveWindow(activate: true);", vw);
    }

    [Fact]
    public void Chrome_visibility_changes_flush_layout_before_placing()
    {
        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var flush = Body(vw, "void FlushChromeLayout(");
        Assert.Contains("_suppressHostResize = true;", flush);
        Assert.Contains("UpdateLayout();", flush);
        Assert.Contains("finally { _suppressHostResize = false; }", flush);
        Assert.Contains("if (!_suppressHostResize) PositionActiveWindow();", vw);

        var sw = Body(vw, "public void SwitchTo(");
        Assert.True(sw.IndexOf("FlushChromeLayout();", StringComparison.Ordinal) is var a && a > sw.IndexOf("RefreshTaskBar();", StringComparison.Ordinal));
        Assert.True(a < sw.IndexOf("Select(show ??", StringComparison.Ordinal));

        var act = Body(vw, "void Activate(TabBase tab)");
        var f = act.IndexOf("FlushChromeLayout();", StringComparison.Ordinal);
        Assert.True(f >= 0 && f < act.IndexOf("PositionActiveWindow(activate: true, focusedOnly: true);", StringComparison.Ordinal));
    }
}
