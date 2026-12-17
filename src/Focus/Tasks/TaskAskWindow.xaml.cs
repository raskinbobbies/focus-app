using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace FocusApp.Tasks;

/// Lightweight prompt shown when Task asks to open an unlinked task.
/// Replaced in place if another unlinked task arrives while it is open (never stacks).
public partial class TaskAskWindow : Window
{
    readonly Func<IReadOnlyList<Workspace>> _getViews;
    readonly Action<TaskRequest> _onNewView;
    readonly Action<TaskRequest, Workspace> _onExistingView;
    TaskRequest? _request;
    Workspace? _prepicked;
    ContextMenu? _viewsMenu;

    public TaskAskWindow(
        Func<IReadOnlyList<Workspace>> getViews,
        Action<TaskRequest> onNewView,
        Action<TaskRequest, Workspace> onExistingView)
    {
        _getViews = getViews;
        _onNewView = onNewView;
        _onExistingView = onExistingView;
        InitializeComponent();
        Theme.Track(this);
    }

    /// Shows or replaces the displayed task request in place and activates the window.
    public void ShowRequest(TaskRequest request, Workspace? prepicked)
    {
        _request = request;
        _prepicked = prepicked;
        if (_viewsMenu != null) _viewsMenu.IsOpen = false;

        Heading.Text = $"Open a view for “{request.Title}”";
        if (prepicked != null)
        {
            Note.Text = $"This task's email is already in “{prepicked.Name}”.";
            Note.Visibility = Visibility.Visible;
            PrepickedText.Text = $"Open “{prepicked.Name}”";
            AutomationProperties.SetName(PrepickedBtn, PrepickedText.Text);
            PrepickedBtn.Visibility = Visibility.Visible;
            PrepickedBtn.IsDefault = true;
            NewViewBtn.Style = (Style)FindResource("Btn");
            NewViewBtn.IsDefault = false;
            ExistingText.Text = "Use another view";
            AutomationProperties.SetName(ExistingBtn, "Use another view");
        }
        else
        {
            Note.Visibility = Visibility.Collapsed;
            PrepickedBtn.Visibility = Visibility.Collapsed;
            PrepickedBtn.IsDefault = false;
            NewViewBtn.Style = (Style)Resources["PrimaryBtn"];
            NewViewBtn.IsDefault = true;
            ExistingText.Text = "Use an existing view";
            AutomationProperties.SetName(ExistingBtn, "Use an existing view");
        }

        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        (prepicked != null ? PrepickedBtn : NewViewBtn).Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewsMenu != null) _viewsMenu.IsOpen = false;
        _viewsMenu = null;
        _request = null;
        _prepicked = null;
        base.OnClosed(e);
    }

    void Prepicked_Click(object sender, RoutedEventArgs e)
    {
        if (_prepicked is { } ws) ChooseExisting(ws);
    }

    void NewView_Click(object sender, RoutedEventArgs e)
    {
        if (_request is not { } req) return;
        _request = null;
        _prepicked = null;
        Close();
        _onNewView(req);
    }

    void Existing_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = ExistingBtn,
            Placement = PlacementMode.Bottom,
        };
        var views = _getViews();
        if (views.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No views", IsEnabled = false });
        }
        else
        {
            foreach (var ws in views)
            {
                var label = ws.Parked ? $"{ws.Name} (Parked)" : ws.Name;
                var item = new MenuItem { Header = ViewWindow.Dot(ws.Colour, label) };
                AutomationProperties.SetName(item, label);
                item.Click += (_, _) => ChooseExisting(ws);
                menu.Items.Add(item);
            }
        }
        _viewsMenu = menu;
        menu.IsOpen = true;
    }

    void ChooseExisting(Workspace ws)
    {
        if (_request is not { } req) return;
        _request = null;
        _prepicked = null;
        Close();
        _onExistingView(req, ws);
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
