using System.Windows;
using System.Windows.Input;

namespace FocusApp.Tasks;

/// Lightweight 1-line "Next step" prompt (Step 2b). Replaced in place if opened again while visible.
public partial class TaskNoteWindow : Window
{
    readonly Action<string, string> _onSave;
    string? _taskId;

    public TaskNoteWindow(Action<string, string> onSave)
    {
        _onSave = onSave;
        InitializeComponent();
        Theme.Track(this);
    }

    /// Shows or replaces the displayed task prompt in place, activates the window, and focuses the input.
    public void ShowPrompt(string taskId, string title, bool afterSnooze, string? initialNote = null)
    {
        _taskId = taskId;
        Heading.Text = $"Next step for “{title}”";
        if (afterSnooze)
        {
            Subtitle.Text = "Jot where to pick up when you come back, or press Esc to skip.";
            Subtitle.Visibility = Visibility.Visible;
        }
        else
        {
            Subtitle.Visibility = Visibility.Collapsed;
        }
        NoteBox.Text = initialNote ?? "";

        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        NoteBox.Focus();
        NoteBox.SelectAll();
    }

    protected override void OnClosed(EventArgs e)
    {
        _taskId = null;
        base.OnClosed(e);
    }

    void Chrome_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_taskId is not { } taskId) { Close(); return; }
        var text = NoteBox.Text;
        _taskId = null;
        Close();
        _onSave(taskId, text);
    }

    void Skip_Click(object sender, RoutedEventArgs e)
    {
        _taskId = null;
        Close();
    }
}
