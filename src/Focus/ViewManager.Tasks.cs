using System.Windows;
using System.Windows.Threading;
using FocusApp.Tasks;

namespace FocusApp;

/// Focus + Task step 1: listens on the local current-user named pipe while "Let Task open views" is on,
/// refuses when a Hands off / full-screen app is in front, and opens a task's linked view.
public sealed partial class ViewManager
{
    TaskPipeServer? _taskPipe;
    TaskAskWindow? _taskAsk;

    /// True while the Task pipe couldn't bind because another program holds the pipe name (S7).
    public bool TaskPipeBindFailed => _taskPipe?.BindFailed == true;

    /// Raised when TaskPipeBindFailed changes (may fire on a background thread).
    public event Action? TaskPipeStateChanged;

    void StartTaskPipe()
    {
        Settings.ReadLateMerged += () => Application.Current?.Dispatcher.BeginInvoke(ApplyTaskPipe);
        Application.Current.Exit += (_, _) => StopTaskPipe();
        ApplyTaskPipe();
    }

    /// Settings → Let Task open views: starts or stops the pipe immediately and saves settings.json.
    /// False if saving failed (the change still applies until Focus quits).
    public bool SetAllowTaskOpenViews(bool on)
    {
        Settings.Current.AllowTaskOpenViews = on;
        ApplyTaskPipe();
        return Settings.Current.Save();
    }

    void ApplyTaskPipe()
    {
        if (!Settings.Current.AllowTaskOpenViews || Quitting) { StopTaskPipe(); return; }
        if (_taskPipe != null) return;
        var server = _taskPipe = new TaskPipeServer(OnTaskRequestAsync, log: Store.Log);
        server.BindStateChanged += OnTaskPipeStateChanged;
        server.Start();
        Store.Log($"task pipe: listening on {server.PipeName}");
    }

    void StopTaskPipe()
    {
        CloseTaskAsk();
        var server = _taskPipe;
        if (server == null) return;
        var wasFailed = server.BindFailed;
        _taskPipe = null;
        server.BindStateChanged -= OnTaskPipeStateChanged;
        server.Dispose();
        Store.Log("task pipe: stopped");
        if (wasFailed) OnTaskPipeStateChanged();
    }

    void CloseTaskAsk()
    {
        var ask = _taskAsk;
        _taskAsk = null;
        ask?.Close();
    }

    void OnTaskPipeStateChanged() => TaskPipeStateChanged?.Invoke();

    /// Dispatches a parsed open-task request to the WPF UI thread.
    Task<byte[]?> OnTaskRequestAsync(TaskRequest req, long arrivedAt, CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
            return Task.FromResult<byte[]?>(TaskProtocol.Failed(TaskError.Quitting));
        return dispatcher.InvokeAsync(() => HandleTaskRequest(req, arrivedAt), DispatcherPriority.Normal, ct).Task;
    }

    byte[]? HandleTaskRequest(TaskRequest req, long arrivedAt)
    {
        var now = Environment.TickCount64;
        if (TaskPipeServer.IsLate(arrivedAt, now))
        {
            Store.Log($"task pipe: dropped late open-task ({now - arrivedAt} ms)");
            return null;
        }
        if (Quitting) return TaskProtocol.Failed(TaskError.Quitting);
        if (!Settings.Current.AllowTaskOpenViews) return null;
        if (_hotkeys?.IsQuietInFront() == true)
        {
            Store.Log("task pipe: refused open-task (busy: Hands off or full-screen app in front)");
            return TaskProtocol.Failed(TaskError.Busy);
        }
        var ws = Views.FirstOrDefault(v => v.LinkedTasks.Contains(req.TaskId));
        if (ws != null)
        {
            Store.Log($"task pipe: opening linked view \"{ws.Name}\" for task {req.TaskId[..8]}");
            if (Open(ws, "task") == null) return TaskProtocol.Failed(TaskError.Quitting);
            return TaskProtocol.Opened();
        }
        return HandleUnlinkedTask(req);
    }

    /// Shows or replaces the ask box without blocking the pipe reply.
    byte[] HandleUnlinkedTask(TaskRequest req)
    {
        var prepicked = TaskLinks.FindViewWithMail(Views, req.Mail);
        Store.Log($"task pipe: asking for unlinked task {req.TaskId[..8]}" +
            (prepicked != null ? $" (email already in \"{prepicked.Name}\")" : ""));
        if (_taskAsk == null)
        {
            var ask = new TaskAskWindow(() => Views, OnTaskAskNewView, OnTaskAskExistingView);
            ask.Closed += (_, _) => { if (ReferenceEquals(_taskAsk, ask)) _taskAsk = null; };
            _taskAsk = ask;
        }
        _taskAsk.ShowRequest(req, prepicked);
        return TaskProtocol.Asking();
    }

    void OnTaskAskNewView(TaskRequest req)
    {
        if (Quitting) return;
        var ws = AddWorkspace(req.Title, namedFromTask: true);
        TaskLinks.Link(Views, ws, req.TaskId);
        Save();
        Open(ws, "task");
        OnTaskViewLinked(ws, req);
    }

    void OnTaskAskExistingView(TaskRequest req, Workspace ws)
    {
        if (Quitting || !Views.Contains(ws)) return;
        TaskLinks.Link(Views, ws, req.TaskId);
        Save();
        Open(ws, "task");
        OnTaskViewLinked(ws, req);
    }

    /// Opens the task's email in ws once when the link is first made (never on subsequent Starts).
    void OnTaskViewLinked(Workspace ws, TaskRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.Mail)) OpenTaskMail(ws, req.Mail);
    }

    /// View menu → Forget linked tasks: clears all task links on ws and saves.
    public void ForgetLinkedTasks(Workspace ws)
    {
        if (ws.LinkedTasks.Count == 0) return;
        TaskLinks.ForgetAll(ws);
        Save();
        Store.Log($"task pipe: forgot linked tasks for \"{ws.Name}\"");
    }
}
