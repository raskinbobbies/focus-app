using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FocusApp.Tasks;

namespace FocusApp;

/// Slim 32 px active-task bar inside Row 1 of ViewWindow (Step 2a-2).
public partial class ViewWindow
{
    readonly DispatcherTimer _taskTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    ContextMenu? _taskSnoozeMenu;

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
    }

    void CloseTaskSnoozeMenu()
    {
        if (_taskSnoozeMenu is not { } menu) return;
        _taskSnoozeMenu = null;
        menu.IsOpen = false;
    }

    void RefreshTaskBar()
    {
        CloseTaskSnoozeMenu();
        var active = _views.ActiveTask;
        if (!ActiveTaskDisplay.ShowBarInView(active, _ws))
        {
            _taskTimer.Stop();
            TaskBar.Visibility = Visibility.Collapsed;
            return;
        }

        TaskTitleText.Text = active!.Title;
        TaskTitleText.ToolTip = active.Title;
        var hasNext = !string.IsNullOrWhiteSpace(active.NextStep);
        TaskNextSep.Visibility = hasNext ? Visibility.Visible : Visibility.Collapsed;
        TaskNextStepText.Visibility = hasNext ? Visibility.Visible : Visibility.Collapsed;
        TaskNextStepText.Text = hasNext ? active.NextStep : "";
        TaskNextStepText.ToolTip = hasNext ? active.NextStep : null;
        TaskKeepGoingButton.Visibility = active.Mode == ActiveTaskMode.Ended ? Visibility.Visible : Visibility.Collapsed;
        TaskBar.Visibility = Visibility.Visible;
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

    void UpdateTaskBarTimer()
    {
        var active = _views.ActiveTask;
        if (!IsVisible || TaskBar.Visibility != Visibility.Visible || !ActiveTaskDisplay.ShowBarInView(active, _ws))
        {
            _taskTimer.Stop();
            return;
        }
        TaskTimerText.Text = ActiveTaskDisplay.FormatRemaining(active, DateTimeOffset.UtcNow);
        if (active!.Mode != ActiveTaskMode.Running) _taskTimer.Stop();
    }

    void TaskDone_Click(object sender, RoutedEventArgs e) => _ = _views.CompleteActiveTaskAsync();

    void TaskKeepGoing_Click(object sender, RoutedEventArgs e) => _ = _views.KeepGoingActiveTaskAsync();

    void TaskNote_Click(object sender, RoutedEventArgs e) => _views.PromptActiveTaskNote();

    void TaskSnooze_Click(object sender, RoutedEventArgs e)
    {
        CloseTaskSnoozeMenu();
        var menu = new ContextMenu { PlacementTarget = TaskSnoozeButton, Placement = PlacementMode.Bottom };
        foreach (var (preset, label) in ActiveTaskDisplay.SnoozePresets)
        {
            var wire = preset;
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => _ = _views.SnoozeActiveTaskAsync(wire);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => { if (ReferenceEquals(_taskSnoozeMenu, menu)) _taskSnoozeMenu = null; };
        _taskSnoozeMenu = menu;
        menu.IsOpen = true;
    }
}
