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
    public void FormatBadgeTooltip_includes_status_title_and_optional_next_step()
    {
        var running = new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "Write Q3 report", Now.AddMinutes(10), null);
        Assert.Equal("Time left: Write Q3 report", ActiveTaskDisplay.FormatBadgeTooltip(running));

        var runningWithNext = new ActiveTaskSnapshot(ActiveTaskMode.Running, TaskA, "Write Q3 report", Now.AddMinutes(10), "Send draft to Sam");
        Assert.Equal("Time left: Write Q3 report\nNext: Send draft to Sam", ActiveTaskDisplay.FormatBadgeTooltip(runningWithNext));

        var ended = new ActiveTaskSnapshot(ActiveTaskMode.Ended, TaskA, "Write Q3 report", null, null);
        Assert.Equal("Time's up: Write Q3 report", ActiveTaskDisplay.FormatBadgeTooltip(ended));

        var endedWithNext = new ActiveTaskSnapshot(ActiveTaskMode.Ended, TaskA, "Write Q3 report", null, "Wrap up slide 4");
        Assert.Equal("Time's up: Write Q3 report\nNext: Wrap up slide 4", ActiveTaskDisplay.FormatBadgeTooltip(endedWithNext));
    }

    [Fact]
    public void ViewWindow_inline_task_controls_live_in_TopRow_and_clean_up_on_close()
    {
        var doc = XDocument.Parse(File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(typeof(SourceText).Assembly.Location)!, "..", "..", "..", "..", "..", "src", "Focus", "ViewWindow.xaml")));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        // Separate Row 1 TaskBar and duplicated title/next-step elements are removed.
        var allNames = doc.Descendants().Select(e => (string?)e.Attribute(x + "Name")).ToHashSet();
        Assert.DoesNotContain("TaskBar", allNames);
        Assert.DoesNotContain("TaskTitleText", allNames);
        Assert.DoesNotContain("TaskNextSep", allNames);
        Assert.DoesNotContain("TaskNextStepText", allNames);

        var topRow = doc.Descendants(p + "DockPanel").Single(e => (string?)e.Attribute(x + "Name") == "TopRow");
        Assert.Equal("0", (string?)topRow.Attribute("Grid.Row"));

        var topChildren = topRow.Elements().ToList();
        var pillGridIndex = topChildren.FindIndex(e => e.Descendants().Any(d => (string?)d.Attribute(x + "Name") == "Pill"));
        var badge = topRow.Elements(p + "Border").Single(e => (string?)e.Attribute(x + "Name") == "TaskTimerBadge");
        var badgeIndex = topChildren.IndexOf(badge);
        Assert.True(pillGridIndex >= 0 && badgeIndex == pillGridIndex + 1);

        Assert.Equal("Left", (string?)badge.Attribute("DockPanel.Dock"));
        Assert.Equal("Collapsed", (string?)badge.Attribute("Visibility"));
        Assert.Equal("Center", (string?)badge.Attribute("VerticalAlignment"));
        Assert.Equal("0,0,6,0", (string?)badge.Attribute("Margin"));
        Assert.Equal("26", (string?)badge.Attribute("Height"));
        Assert.Equal("13", (string?)badge.Attribute("CornerRadius"));
        Assert.Equal("9,0", (string?)badge.Attribute("Padding"));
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

        var captionPanelIndex = topChildren.FindIndex(e => e.Descendants().Any(d => (string?)d.Attribute(x + "Name") == "MaxButton"));
        var chromeCluster = topRow.Elements(p + "StackPanel").Single(e => (string?)e.Attribute(x + "Name") == "ChromeCluster");
        var chromeClusterIndex = topChildren.IndexOf(chromeCluster);
        var updatePillIndex = topChildren.FindIndex(e => (string?)e.Attribute(x + "Name") == "UpdatePillButton");
        var actions = topRow.Elements(p + "StackPanel").Single(e => (string?)e.Attribute(x + "Name") == "TaskActionsPanel");
        var actionsIndex = topChildren.IndexOf(actions);
        var emailStrip = topRow.Elements(p + "StackPanel").Single(e => (string?)e.Attribute(x + "Name") == "EmailStrip");
        var emailStripIndex = topChildren.IndexOf(emailStrip);
        var launchpadButtonIndex = topChildren.FindIndex(e => (string?)e.Attribute(x + "Name") == "LaunchpadButton");
        var addButtonIndex = topChildren.FindIndex(e => (string?)e.Attribute(x + "Name") == "AddButton");
        var topSlotIndex = topChildren.FindIndex(e => (string?)e.Attribute(x + "Name") == "TopSlot");
        // In WPF DockPanel, right-docked elements appear in reverse XAML order (far right → beside TopSlot):
        // Caption → ChromeCluster (PopButton + OverviewButton) → UpdatePillButton → TaskActionsPanel → EmailStrip → LaunchpadButton → AddButton → TopSlot.
        Assert.True(captionPanelIndex == badgeIndex + 1
            && chromeClusterIndex == captionPanelIndex + 1
            && updatePillIndex == chromeClusterIndex + 1
            && actionsIndex == updatePillIndex + 1
            && emailStripIndex == actionsIndex + 1
            && launchpadButtonIndex == emailStripIndex + 1
            && addButtonIndex == launchpadButtonIndex + 1
            && topSlotIndex == addButtonIndex + 1);
        Assert.Equal("Right", (string?)chromeCluster.Attribute("DockPanel.Dock"));
        var chromeButtons = chromeCluster.Elements(p + "Button").Select(b => (string?)b.Attribute(x + "Name") ?? "").ToArray();
        Assert.Equal(["PopButton", "OverviewButton"], chromeButtons);
        Assert.Equal("Right", (string?)emailStrip.Attribute("DockPanel.Dock"));
        Assert.Equal("Collapsed", (string?)emailStrip.Attribute("Visibility"));
        var emailDivider = emailStrip.Elements(p + "Border").Single();
        Assert.Equal("1", (string?)emailDivider.Attribute("Width"));
        Assert.Equal("16", (string?)emailDivider.Attribute("Height"));
        Assert.Equal("{DynamicResource Stroke}", (string?)emailDivider.Attribute("Background"));
        Assert.Equal("Right", (string?)topChildren[addButtonIndex].Attribute("DockPanel.Dock"));
        Assert.Equal("Right", (string?)actions.Attribute("DockPanel.Dock"));
        Assert.Equal("Horizontal", (string?)actions.Attribute("Orientation"));
        Assert.Equal("Center", (string?)actions.Attribute("VerticalAlignment"));
        Assert.Equal("Collapsed", (string?)actions.Attribute("Visibility"));

        var taskBtn = actions.Elements(p + "Button").Single(e => (string?)e.Attribute(x + "Name") == "TaskActionsButton");
        Assert.Equal("24", (string?)taskBtn.Attribute("Height"));
        Assert.Equal("8,0", (string?)taskBtn.Attribute("Padding"));
        Assert.Equal("12", (string?)taskBtn.Attribute("FontSize"));
        Assert.False(string.IsNullOrWhiteSpace((string?)taskBtn.Attribute("ToolTip")));

        var divider = actions.Elements(p + "Border").Single();
        Assert.Equal("1", (string?)divider.Attribute("Width"));
        Assert.Equal("16", (string?)divider.Attribute("Height"));
        Assert.Equal("{DynamicResource Stroke}", (string?)divider.Attribute("Background"));
        Assert.Equal("6,0,2,0", (string?)divider.Attribute("Margin"));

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
        var refresh = SourceText.Body(barCode, "void RefreshTaskBar(");
        Assert.Contains("StyleTaskTimerBadge(", refresh);
        Assert.Contains("ActiveTaskDisplay.FormatBadgeTooltip(active)", refresh);
        Assert.Contains("TaskTimerBadge.Visibility = Visibility.Collapsed;", refresh);
        Assert.Contains("TaskActionsPanel.Visibility = Visibility.Collapsed;", refresh);
        Assert.Contains("TaskTimerBadge.Visibility = Visibility.Visible;", refresh);
        Assert.Contains("TaskActionsPanel.Visibility = Visibility.Visible;", refresh);
        Assert.Contains("Closed += (_, _) => DisposeTaskBar();", barCode);

        var captionCode = SourceText.Read("ViewWindow.Caption.cs");
        Assert.Contains("ReferenceEquals(d, TaskTimerBadge)", SourceText.Body(captionCode, "bool IsCaption("));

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
        RestoreListedTests.InOrder(popoverCode,
            "MakeButton(\"Keep going\"",
            "MakeButton(\"Done\"",
            "MakeButton(\"Note\"",
            "MakeButton(\"Open view\"",
            "Text = \"Snooze\"");

        var overlayXaml = SourceText.Read("ViewOverlay.xaml");
        Assert.Contains("x:Name=\"ViewsHalf\"", overlayXaml);
        Assert.Contains("ToolTip=\"Click for views · scroll to switch · drag to move\"", overlayXaml);
        Assert.Contains("x:Name=\"AppsHalf\"", overlayXaml);
        Assert.Contains("ToolTip=\"Click for tabs · scroll to switch · drag to move\"", overlayXaml);

        // Confirm ViewOverlay.NoActivate sets WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE and returns MA_NOACTIVATE.
        var noActivate = SourceText.Body(overlayCode, "internal static void NoActivate(");
        Assert.Contains("Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE", noActivate);
        Assert.Contains("WM_MOUSEACTIVATE", noActivate);
        Assert.Contains("MA_NOACTIVATE", noActivate);
    }
}
