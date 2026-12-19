using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FocusApp.Tasks;

namespace FocusApp;

/// Inline active-task timer badge and action buttons inside Row 0 (TopRow) of ViewWindow (Step 2a-2).
public partial class ViewWindow
{
    readonly DispatcherTimer _taskTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    ContextMenu? _taskSnoozeMenu;
    TaskReplyFilesPopover? _taskReplyPopover;
    Workspace? _taskReplyPopoverWs;
    string? _taskReplyPopoverTaskId;
    long _taskReplyPopoverClosedAt;

    void InitTaskBar()
    {
        _taskTimer.Tick += (_, _) => UpdateTaskBarTimer();
        _views.ActiveTaskChanged += RefreshTaskBar;
        IsVisibleChanged += TaskBarVisibleChanged;
        Closed += (_, _) => DisposeTaskBar();
        RefreshTaskBar();
    }

    void TaskBarVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => RefreshTaskBar();

    void DisposeTaskBar()
    {
        _views.ActiveTaskChanged -= RefreshTaskBar;
        IsVisibleChanged -= TaskBarVisibleChanged;
        _taskTimer.Stop();
        CloseTaskSnoozeMenu();
        CloseTaskReplyFilesPopover();
    }

    void CloseTaskSnoozeMenu()
    {
        if (_taskSnoozeMenu is not { } menu) return;
        _taskSnoozeMenu = null;
        menu.IsOpen = false;
    }

    void CloseTaskReplyFilesPopover()
    {
        if (_taskReplyPopover is not { } pop) return;
        _taskReplyPopover = null;
        _taskReplyPopoverWs = null;
        _taskReplyPopoverTaskId = null;
        _taskReplyPopoverClosedAt = Environment.TickCount64;
        pop.Dismiss();
    }

    void RefreshTaskBar()
    {
        CloseTaskSnoozeMenu();
        var active = _views.ActiveTask;
        var showBar = ActiveTaskDisplay.ShowBarInView(active, _ws);
        if (!TaskReplyFilesRules.ShouldKeepPopoverOpen(
                IsVisible, showBar, _taskReplyPopoverWs?.Id, _ws?.Id, _taskReplyPopoverTaskId, active?.TaskId))
        {
            CloseTaskReplyFilesPopover();
        }
        else
        {
            _taskReplyPopover?.UpdateTaskTitle(active?.Title);
        }
        if (!showBar)
        {
            _taskTimer.Stop();
            TaskTimerBadge.Visibility = Visibility.Collapsed;
            TaskActionsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        StyleTaskTimerBadge(active!.Mode == ActiveTaskMode.Ended);
        TaskTimerBadge.ToolTip = ActiveTaskDisplay.FormatBadgeTooltip(active);
        TaskTimerBadge.Visibility = Visibility.Visible;
        TaskActionsPanel.Visibility = Visibility.Visible;
        UpdateTaskBarTimer();

        if (IsVisible && active.Mode == ActiveTaskMode.Running)
        {
            if (!_taskTimer.IsEnabled) _taskTimer.Start();
        }
        else
        {
            _taskTimer.Stop();
        }
    }

    /// Running: subtle badge with an accent outline and Fg digits. Ended (Time's up): solid accent badge, AccentFg.
    void StyleTaskTimerBadge(bool ended)
    {
        TaskTimerBadge.SetResourceReference(Border.BackgroundProperty, ended ? "Accent" : "SubtleDeep");
        TaskTimerBadge.SetResourceReference(Border.BorderBrushProperty, "Accent");
        TaskTimerDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, ended ? "AccentFg" : "Accent");
        TaskTimerText.SetResourceReference(TextBlock.ForegroundProperty, ended ? "AccentFg" : "Fg");
        var label = ended ? "Time's up" : "Time left";
        AutomationProperties.SetName(TaskTimerBadge, label);
    }

    void UpdateTaskBarTimer()
    {
        var active = _views.ActiveTask;
        if (!IsVisible || TaskTimerBadge.Visibility != Visibility.Visible || !ActiveTaskDisplay.ShowBarInView(active, _ws))
        {
            _taskTimer.Stop();
            return;
        }
        TaskTimerText.Text = ActiveTaskDisplay.FormatRemaining(active, DateTimeOffset.UtcNow);
        if (active!.Mode != ActiveTaskMode.Running) _taskTimer.Stop();
    }

    void TaskActions_Click(object sender, RoutedEventArgs e)
    {
        CloseTaskSnoozeMenu();
        CloseTaskReplyFilesPopover();
        var active = _views.ActiveTask;
        if (!ActiveTaskDisplay.ShowBarInView(active, _ws)) return;

        var menu = new ContextMenu { PlacementTarget = TaskActionsButton, Placement = PlacementMode.Bottom };
        if (active!.Mode == ActiveTaskMode.Ended)
        {
            var keepGoing = new MenuItem { Header = "Keep going", ToolTip = "Keep working on this task in Task" };
            keepGoing.Click += TaskKeepGoing_Click;
            menu.Items.Add(keepGoing);
            menu.Items.Add(new Separator());
        }

        var done = new MenuItem { Header = "Done", ToolTip = "Mark the active task done" };
        done.Click += TaskDone_Click;
        menu.Items.Add(done);

        var snooze = new MenuItem { Header = "Snooze", ToolTip = "Snooze the active task" };
        foreach (var (preset, label) in ActiveTaskDisplay.SnoozePresets)
        {
            var wire = preset;
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => _ = _views.SnoozeActiveTaskAsync(wire);
            snooze.Items.Add(item);
        }
        menu.Items.Add(snooze);

        var note = new MenuItem { Header = "Note…", ToolTip = "Add or edit a next-step note" };
        note.Click += TaskNote_Click;
        menu.Items.Add(note);

        menu.Items.Add(new Separator());
        var reply = new MenuItem { Header = "Reply with files…", ToolTip = "Reply to this task's email with open files…" };
        reply.Click += TaskReplyFiles_Click;
        menu.Items.Add(reply);

        menu.Closed += (_, _) => { if (ReferenceEquals(_taskSnoozeMenu, menu)) _taskSnoozeMenu = null; };
        _taskSnoozeMenu = menu;
        menu.IsOpen = true;
    }

    void TaskDone_Click(object sender, RoutedEventArgs e) => _ = _views.CompleteActiveTaskAsync();

    void TaskKeepGoing_Click(object sender, RoutedEventArgs e) => _ = _views.KeepGoingActiveTaskAsync();

    void TaskNote_Click(object sender, RoutedEventArgs e) => _views.PromptActiveTaskNote();

    void TaskReplyFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_taskReplyPopover != null)
        {
            CloseTaskReplyFilesPopover();
            return;
        }
        // Clicking the anchor button while the popover was open deactivates and closes it right before Click fires.
        if (Environment.TickCount64 - _taskReplyPopoverClosedAt < 200)
            return;
        if (_ws is not { } ws) return;

        CloseTaskSnoozeMenu();
        var active = _views.ActiveTask;
        var pop = new TaskReplyFilesPopover(
            owner: this,
            anchor: TaskActionsButton,
            taskTitle: active?.Title,
            scan: ct => _views.ScanReplyFilesAsync(ws, ct),
            send: (replyAll, paths, ct) => _views.ReplyWithFilesAsync(ws, replyAll, paths, ct),
            onSuccess: (replyAll, attached) => ShowToast(TaskReplyFilesRules.SuccessToast(replyAll, attached)));
        pop.Closed += (_, _) =>
        {
            if (ReferenceEquals(_taskReplyPopover, pop))
            {
                _taskReplyPopover = null;
                _taskReplyPopoverWs = null;
                _taskReplyPopoverTaskId = null;
                _taskReplyPopoverClosedAt = Environment.TickCount64;
            }
        };
        _taskReplyPopover = pop;
        _taskReplyPopoverWs = ws;
        _taskReplyPopoverTaskId = active?.TaskId;
        pop.Open();
    }
}
