using System.Xml.Linq;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskStep2aUiTests
{
    const string TaskA = "0123456789abcdef0123456789abcdef";
    const string TaskB = "fedcba9876543210fedcba9876543210";
    static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FormatRemaining_handles_null_idle_ended_running_clamping_and_hours()
    {
        Assert.Equal("", ActiveTaskDisplay.FormatRemaining(null, Now));
        Assert.Equal("", ActiveTaskDisplay.FormatRemaining(new ActiveTaskSnapshot(ActiveTaskMode.Idle, TaskA, "T", null, null), Now));
        Assert.Equal("00:00", ActiveTaskDisplay.FormatRemaining(new ActiveTaskSnapshot(ActiveTaskMode.Ended, TaskA, "T", null, null), Now));
        Assert.Equal("00:00", ActiveTaskDisplay.FormatRemaining(new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", null, null), Now));

        // Exact positive running durations
        Assert.Equal("08:42", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddMinutes(8).AddSeconds(42), null), Now));
        Assert.Equal("00:01", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddMilliseconds(200), null), Now));
        Assert.Equal("00:00", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now, null), Now));

        // Past EndsAtUtc clamped to 00:00
        Assert.Equal("00:00", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddSeconds(-95), null), Now));

        // >= 1 hour formatted as h:mm:ss
        Assert.Equal("1:00:00", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddHours(1), null), Now));
        Assert.Equal("1:00:00", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddMinutes(59).AddSeconds(59).AddMilliseconds(100), null), Now));
        Assert.Equal("1:05:03", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddHours(1).AddMinutes(5).AddSeconds(3), null), Now));
        Assert.Equal("25:00:00", ActiveTaskDisplay.FormatRemaining(
            new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddHours(25), null), Now));
    }

    [Fact]
    public void ShowBarInView_and_ShowPillChip_match_modes_and_links()
    {
        var idle = new ActiveTaskSnapshot(ActiveTaskMode.Idle, TaskA, "T", null, null);
        var running = new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "T", Now.AddMinutes(10), "Check numbers");
        var ended = new ActiveTaskSnapshot(ActiveTaskMode.Ended, TaskA, "T", null, null);

        Assert.False(ActiveTaskDisplay.ShowPillChip(null));
        Assert.False(ActiveTaskDisplay.ShowPillChip(idle));
        Assert.True(ActiveTaskDisplay.ShowPillChip(running));
        Assert.True(ActiveTaskDisplay.ShowPillChip(ended));

        string[] linkedA = [TaskA];
        string[] linkedUpperA = [TaskA.ToUpperInvariant()];
        string[] linkedB = [TaskB];
        string[] empty = [];

        Assert.False(ActiveTaskDisplay.ShowBarInView(null, linkedA));
        Assert.False(ActiveTaskDisplay.ShowBarInView(idle, linkedA));
        Assert.False(ActiveTaskDisplay.ShowBarInView(running, (IReadOnlyCollection<string>?)null));
        Assert.False(ActiveTaskDisplay.ShowBarInView(running, empty));
        Assert.False(ActiveTaskDisplay.ShowBarInView(running, linkedB));
        Assert.True(ActiveTaskDisplay.ShowBarInView(running, linkedA));
        Assert.True(ActiveTaskDisplay.ShowBarInView(running, linkedUpperA));
        Assert.True(ActiveTaskDisplay.ShowBarInView(ended, linkedA));
        Assert.False(ActiveTaskDisplay.ShowBarInView(ended, linkedB));
    }

    [Fact]
    public void SnoozePresets_has_exact_four_wire_presets()
    {
        Assert.Equal(
            [("15m", "15 minutes"), ("1h", "1 hour"), ("later-today", "Later today"), ("tomorrow", "Tomorrow morning")],
            ActiveTaskDisplay.SnoozePresets);
        foreach (var (preset, label) in ActiveTaskDisplay.SnoozePresets)
        {
            Assert.True(TaskProtocol.IsValidSnoozePreset(preset));
            Assert.False(string.IsNullOrWhiteSpace(label));
        }
    }

    [Fact]
    public void ViewWindow_TaskBar_is_in_Row1_and_cleans_up_on_close()
    {
        var doc = XDocument.Parse(File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(typeof(SourceText).Assembly.Location)!, "..", "..", "..", "..", "..", "src", "Focus", "ViewWindow.xaml")));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var topRow = doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "TopRow");
        Assert.DoesNotContain(topRow.Descendants(), e => (string?)e.Attribute(x + "Name") == "TaskBar");

        var taskBar = doc.Descendants(p + "Border").Single(e => (string?)e.Attribute(x + "Name") == "TaskBar");
        Assert.Equal("36", (string?)taskBar.Attribute("Height"));
        var badge = taskBar.Descendants(p + "Border").Single(e => (string?)e.Attribute(x + "Name") == "TaskTimerBadge");
        Assert.Equal("12", (string?)badge.Attribute("CornerRadius"));
        Assert.Equal("24", (string?)badge.Attribute("Height"));
        Assert.Equal("9,0", (string?)badge.Attribute("Padding"));
        Assert.Equal("0,0,10,0", (string?)badge.Attribute("Margin"));
        Assert.Equal("1", (string?)badge.Attribute("BorderThickness"));
        var timerText = badge.Descendants(p + "TextBlock").Single(e => (string?)e.Attribute(x + "Name") == "TaskTimerText");
        Assert.Equal("14", (string?)timerText.Attribute("FontSize"));
        Assert.Equal("Bold", (string?)timerText.Attribute("FontWeight"));
        Assert.Equal("Tabular", (string?)timerText.Attribute("Typography.NumeralAlignment"));
        var timerDot = badge.Descendants(p + "Ellipse").Single(e => (string?)e.Attribute(x + "Name") == "TaskTimerDot");
        Assert.Equal("7", (string?)timerDot.Attribute("Width"));
        Assert.Equal("7", (string?)timerDot.Attribute("Height"));
        foreach (var el in new[] { badge, timerText, timerDot })
            foreach (var a in el.Attributes().Where(a => a.Name.LocalName is "Background" or "BorderBrush" or "Foreground" or "Fill"))
                Assert.StartsWith("{DynamicResource ", a.Value);
        Assert.Contains("TaskTitleText", taskBar.Descendants().Select(e => (string?)e.Attribute(x + "Name")));
        Assert.Contains("TaskNextSep", taskBar.Descendants().Select(e => (string?)e.Attribute(x + "Name")));
        Assert.Contains("TaskNextStepText", taskBar.Descendants().Select(e => (string?)e.Attribute(x + "Name")));
        Assert.Equal("Collapsed", (string?)taskBar.Attribute("Visibility"));
        foreach (var btnName in new[] { "TaskKeepGoingButton", "TaskDoneButton", "TaskSnoozeButton", "TaskNoteButton" })
        {
            var btn = taskBar.Descendants(p + "Button").Single(e => (string?)e.Attribute(x + "Name") == btnName);
            Assert.False(string.IsNullOrWhiteSpace((string?)btn.Attribute("ToolTip")));
        }
        var row1 = taskBar.Ancestors(p + "Grid").FirstOrDefault(g => (string?)g.Attribute("Grid.Row") == "1");
        Assert.NotNull(row1);

        var barCode = SourceText.Read("ViewWindow.TaskBar.cs");
        Assert.Contains("_views.ActiveTaskChanged += RefreshTaskBar;", barCode);
        Assert.Contains("_views.ActiveTaskChanged -= RefreshTaskBar;", barCode);
        Assert.Contains("IsVisibleChanged += TaskBarVisibleChanged;", barCode);
        Assert.Contains("IsVisibleChanged -= TaskBarVisibleChanged;", barCode);
        Assert.Contains("_taskTimer.Stop();", barCode);
        Assert.Contains("CloseTaskSnoozeMenu();", barCode);
        var style = SourceText.Body(barCode, "void StyleTaskTimerBadge(");
        Assert.Contains("ended ? \"Accent\" : \"SubtleDeep\"", style);
        Assert.Contains("ended ? \"AccentFg\" : \"Accent\"", style);
        Assert.Contains("ended ? \"AccentFg\" : \"Fg\"", style);
        Assert.Contains("AutomationProperties.SetName(TaskTimerBadge", style);
        Assert.Contains("StyleTaskTimerBadge(", SourceText.Body(barCode, "void RefreshTaskBar("));
        Assert.Contains("Closed += (_, _) => DisposeTaskBar();", barCode);

        var viewCode = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("InitTaskBar();", viewCode);
        Assert.Contains("RefreshTaskBar();", SourceText.Body(viewCode, "public void SwitchTo("));
        Assert.Contains("RefreshTaskBar();", SourceText.Body(viewCode, "public void Unbind("));

        var tasksCode = SourceText.Read("ViewManager.Tasks.cs");
        Assert.Contains("ActiveTaskChanged?.Invoke();", SourceText.Body(tasksCode, "public void ForgetLinkedTasks("));
    }

    [Fact]
    public void ViewOverlay_handles_Part_Task_and_uses_NoActivate_popover()
    {
        var overlayCode = SourceText.Read("ViewOverlay.xaml.cs");
        Assert.Contains("enum Part { None, Views, Apps, Search, Overview, Task }", overlayCode);
        Assert.Contains("Part.Task", SourceText.Body(overlayCode, "Part PartAt("));
        Assert.Contains("Part.Task", SourceText.Body(overlayCode, "void Down("));
        Assert.Contains("Part.Task", SourceText.Body(overlayCode, "void Up("));
        Assert.Contains("_views.ActiveTaskChanged += RefreshTaskChip;", overlayCode);
        Assert.Contains("_views.ActiveTaskChanged -= RefreshTaskChip;", overlayCode);
        Assert.Contains("_taskTimer.Stop();", overlayCode);
        Assert.Contains("CloseTaskPopover();", SourceText.Body(overlayCode, "void ToggleList("));
        Assert.Contains("_taskTimer.Stop();", SourceText.Body(overlayCode, "void CheckFullScreen("));

        var popoverCode = SourceText.Read(Path.Combine("Tasks", "TaskPillPopover.cs"));
        Assert.Contains("ViewOverlay.NoActivate(this, _hwnd);", popoverCode);
        Assert.Contains("ShowActivated = false;", popoverCode);
        Assert.Contains("if (_hwnd != IntPtr.Zero && !_closing) Position();", SourceText.Body(popoverCode, "public void Update("));
        Assert.Contains("_views.CompleteActiveTaskAsync()", popoverCode);
        Assert.Contains("MakeButton(\"Note\", \"Btn\", _views.PromptActiveTaskNote)", popoverCode);
        Assert.Contains("_views.SnoozeActiveTaskAsync(", popoverCode);
        Assert.Contains("_views.KeepGoingActiveTaskAsync()", popoverCode);
        Assert.Contains("_views.Open(linked, \"task\")", popoverCode);

        // Confirm ViewOverlay.NoActivate sets WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE and returns MA_NOACTIVATE.
        var noActivate = SourceText.Body(overlayCode, "internal static void NoActivate(");
        Assert.Contains("Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE", noActivate);
        Assert.Contains("WM_MOUSEACTIVATE", noActivate);
        Assert.Contains("MA_NOACTIVATE", noActivate);
    }
}
