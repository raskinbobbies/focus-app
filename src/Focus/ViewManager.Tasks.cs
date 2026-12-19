using System.Windows;
using System.Windows.Threading;
using FocusApp.Tasks;

namespace FocusApp;

/// Focus + Task (Steps 1–2a): listens on the local current-user named pipe while "Connect with Task" is on,
/// opens linked views on open-task, tracks active task state passively on task-state, and sends Done / Snooze /
/// Keep going actions back to Task over Task's local pipe.
public sealed partial class ViewManager
{
    TaskPipeServer? _taskPipe;
    SharedBridgeWatcher? _bridgeWatcher;
    TaskAskWindow? _taskAsk;
    TaskNoteWindow? _taskNote;
    readonly ITaskPipeClient _taskClient = new TaskPipeClient();
    readonly HashSet<Guid> _autoNamedViews = new();
    bool _taskActionInFlight;
    long _activeTaskSeq;
    (string TaskId, Guid ViewId, long AtMs, Action? ToastAction)? _lastDoneTidy;

    /// True while the Task pipe couldn't bind because another program holds the pipe name (S7).
    public bool TaskPipeBindFailed => _taskPipe?.BindFailed == true;

    /// Raised when TaskPipeBindFailed changes (may fire on a background thread).
    public event Action? TaskPipeStateChanged;

    /// Raised on the UI thread when AllowTaskOpenViews changes (local toggle or external bridge.json sync).
    public event Action? AllowTaskOpenViewsChanged;

    /// Currently active task pushed by Task (running or ended), or null when idle / disconnected.
    public ActiveTaskSnapshot? ActiveTask { get; private set; }

    /// Raised on the UI thread whenever ActiveTask changes.
    public event Action? ActiveTaskChanged;

    void StartTaskPipe()
    {
        var startup = SharedBridgeState.ReconcileStartup(Settings.Current.AllowTaskOpenViews, log: Store.Log);
        if (startup.LocalChanged)
        {
            Settings.Current.AllowTaskOpenViews = startup.EffectiveEnabled;
            Settings.Current.Save();
            Store.Log($"task bridge: adopted shared state ({startup.EffectiveEnabled})");
        }
        else if (startup.SeededShared)
        {
            Store.Log("task bridge: seeded shared state (true)");
        }

        try
        {
            _bridgeWatcher = new SharedBridgeWatcher(OnSharedBridgeChanged, log: Store.Log);
        }
        catch (Exception ex)
        {
            Store.Log($"task bridge: failed to start watcher: {ex.Message}");
        }

        Settings.ReadLateMerged += () => Application.Current?.Dispatcher.BeginInvoke(ApplyTaskPipe);
        Application.Current.Exit += (_, _) => { StopBridgeWatcher(); StopTaskPipe(); };
        ApplyTaskPipe();
    }

    void StopBridgeWatcher()
    {
        var watcher = _bridgeWatcher;
        if (watcher == null) return;
        _bridgeWatcher = null;
        watcher.Dispose();
    }

    void OnSharedBridgeChanged(bool enabled)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(() =>
        {
            if (Quitting) return;
            SharedBridgeState.ApplyExternalChange(enabled, Settings.Current.AllowTaskOpenViews, on =>
            {
                Store.Log($"task bridge: external change -> {on}");
                SetAllowTaskOpenViews(on, fromExternal: true);
            });
        });
    }

    /// Settings → Connect with Task (or external shared bridge change): starts or stops the pipe immediately
    /// and saves settings.json. Writes bridge.json only on local toggles (never on external changes).
    /// False if saving failed (the change still applies until Focus quits).
    public bool SetAllowTaskOpenViews(bool on, bool fromExternal = false)
    {
        Settings.Current.AllowTaskOpenViews = on;
        ApplyTaskPipe();
        var saved = Settings.Current.Save();
        if (!fromExternal)
            SharedBridgeState.Write(on, "focus", log: Store.Log);
        AllowTaskOpenViewsChanged?.Invoke();
        return saved;
    }

    void ApplyTaskPipe()
    {
        if (!Settings.Current.AllowTaskOpenViews || Quitting) { StopTaskPipe(); return; }
        if (_taskPipe != null) return;
        var server = _taskPipe = TaskPipeServer.Create(OnTaskRequestAsync, log: Store.Log);
        server.BindStateChanged += OnTaskPipeStateChanged;
        server.Start();
        Store.Log($"task pipe: listening on {server.PipeName}");
    }

    void StopTaskPipe()
    {
        CloseTaskAsk();
        CloseTaskNote();
        _lastDoneTidy = null;
        _activeTaskSeq++;
        SetActiveTask(null);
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

    void CloseTaskNote()
    {
        var note = _taskNote;
        _taskNote = null;
        note?.Close();
    }

    void OnTaskPipeStateChanged() => TaskPipeStateChanged?.Invoke();

    void SetActiveTask(ActiveTaskSnapshot? next)
    {
        if (Equals(ActiveTask, next)) return;
        _activeTaskSeq++;
        ActiveTask = next;
        ActiveTaskChanged?.Invoke();
    }

    /// Dispatches a parsed incoming Task request to the WPF UI thread.
    Task<byte[]?> OnTaskRequestAsync(TaskIncomingRequest req, long arrivedAt, CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
            return Task.FromResult<byte[]?>(TaskProtocol.Failed(TaskError.Quitting));
        return dispatcher.InvokeAsync(() => HandleIncomingTaskRequest(req, arrivedAt), DispatcherPriority.Normal, ct).Task;
    }

    byte[]? HandleIncomingTaskRequest(TaskIncomingRequest req, long arrivedAt) => req switch
    {
        TaskRequest open => HandleTaskRequest(open, arrivedAt),
        TaskStateRequest state => HandleTaskState(state, arrivedAt),
        TaskDoneRequest done => HandleIncomingTaskDone(done, arrivedAt),
        TaskReopenedRequest reopened => HandleTaskReopened(reopened, arrivedAt),
        SetThemeRequest theme => HandleSetTheme(theme, arrivedAt),
        _ => TaskProtocol.Failed(TaskError.Unsupported),
    };

    /// Passive state update from Task: never steals focus, never pops Focus forward, does not check IsQuietInFront.
    byte[]? HandleTaskState(TaskStateRequest req, long arrivedAt)
    {
        var now = Environment.TickCount64;
        if (TaskPipeServer.IsLate(arrivedAt, now))
        {
            Store.Log($"task pipe: dropped late task-state ({now - arrivedAt} ms)");
            return null;
        }
        if (Quitting) return TaskProtocol.Failed(TaskError.Quitting);
        if (!Settings.Current.AllowTaskOpenViews) return null;
        SetActiveTask(ActiveTaskState.Apply(ActiveTask, req));
        Store.Log($"task pipe: task-state {req.Mode.ToString().ToLowerInvariant()} for {req.TaskId[..8]}");
        return TaskProtocol.Ok();
    }

    /// Marks the active task Done in Task. Never blocks the UI thread.
    public Task CompleteActiveTaskAsync()
    {
        if (ActiveTask is not { } task) return Task.CompletedTask;
        var taskId = task.TaskId;
        return SendActiveTaskActionAsync("complete-task", TaskProtocol.CompleteTask(taskId), taskId,
            clearOnOk: true, onOk: () => HandleTaskDone(taskId));
    }

    /// Snoozes the active task in Task using one of the 4 allowed presets. Never blocks the UI thread.
    public Task SnoozeActiveTaskAsync(string preset)
    {
        if (ActiveTask is not { } task || !TaskProtocol.IsValidSnoozePreset(preset)) return Task.CompletedTask;
        var (taskId, title) = (task.TaskId, task.Title);
        return SendActiveTaskActionAsync("snooze-task", TaskProtocol.SnoozeTask(taskId, preset), taskId,
            clearOnOk: true, onOk: () =>
            {
                if ((ActiveTask == null || ActiveTask.TaskId == taskId) && _hotkeys?.IsQuietInFront() != true)
                    PromptNextStepNote(taskId, title, afterSnooze: true);
            });
    }

    /// Extends the ended active task timer in Task. Never blocks the UI thread.
    public Task KeepGoingActiveTaskAsync()
    {
        if (ActiveTask is not { } task) return Task.CompletedTask;
        return SendActiveTaskActionAsync("keep-going", TaskProtocol.KeepGoing(task.TaskId), task.TaskId, clearOnOk: false);
    }

    /// Opens the single "Next step" prompt for the currently active task.
    public void PromptActiveTaskNote()
    {
        if (ActiveTask is not { } task) return;
        PromptNextStepNote(task.TaskId, task.Title, afterSnooze: false, initialNote: task.NextStep);
    }

    /// Opens or replaces the single TaskNoteWindow instance (never stacks).
    public void PromptNextStepNote(string taskId, string title, bool afterSnooze = false, string? initialNote = null)
    {
        if (Quitting || !Settings.Current.AllowTaskOpenViews) return;
        if (_taskNote == null)
        {
            var note = new TaskNoteWindow((id, text) => _ = AddTaskNoteAsync(id, text));
            note.Closed += (_, _) => { if (ReferenceEquals(_taskNote, note)) _taskNote = null; };
            _taskNote = note;
        }
        _taskNote.ShowPrompt(taskId, title, afterSnooze, initialNote);
    }

    /// Sends a 1-line next-step note to Task. Blank notes are ignored cleanly.
    public async Task AddTaskNoteAsync(string taskId, string text)
    {
        if (Quitting || !Settings.Current.AllowTaskOpenViews) return;
        if (TaskProtocol.CleanNote(text) is not { } cleaned) return;
        if (TaskLinks.NormalizeId(taskId) is not { } id) return;
        var result = await _taskClient.SendAsync(TaskProtocol.AddNote(id, cleaned));
        if (Quitting || !Settings.Current.AllowTaskOpenViews) return;
        if (result.Status == TaskCallStatus.Ok)
        {
            if (ActiveTask is { } cur && cur.TaskId == id)
                SetActiveTask(cur with { NextStep = cleaned });
            Tell("Saved next step.");
            return;
        }
        Store.Log($"task pipe: add-note for {id[..8]} -> {result.Status}" + (result.Error != null ? $" ({result.Error})" : ""));
        var toast = result.Status switch
        {
            TaskCallStatus.NotRunning => "Task isn't running.",
            TaskCallStatus.NoAnswer => "Task didn't answer.",
            TaskCallStatus.VersionMismatch => "Update Task or Focus.",
            TaskCallStatus.Failed => "Couldn't save next step.",
            _ => null,
        };
        if (toast != null) Tell(toast);
    }

    /// Creates a task in Task directly into Active (Step 2c) and links the returned task ID to ws.
    /// Never steals focus; shows a quiet toast on the view's host window (or Tell fallback).
    public async Task CreateTaskFromViewAsync(Workspace ws, TaskCreateDraft draft)
    {
        if (Quitting || !Settings.Current.AllowTaskOpenViews) return;
        var payload = TaskProtocol.CreateTask(draft.Title, draft.MailEntryId, draft.Source);
        var res = await _taskClient.SendAsync(payload);
        if (Quitting || !Settings.Current.AllowTaskOpenViews) return;
        var hasView = Views.Contains(ws);
        var linked = false;
        if (res.Status == TaskCallStatus.Ok)
        {
            if (res.TaskId is { } taskId && hasView && TaskLinks.Link(Views, ws, taskId))
            {
                linked = true;
                Save();
                ActiveTaskChanged?.Invoke();
            }
            Store.Log($"task pipe: create-task ({draft.Source}) -> {res.Result}" +
                (res.TaskId is { Length: >= 8 } id ? $" ({id[..8]})" : ""));
        }
        else
        {
            Store.Log($"task pipe: create-task ({draft.Source}) -> {res.Status}" +
                (res.Error != null ? $" ({res.Error})" : ""));
        }
        var toast = TaskCreateRules.ToastFor(res, linked);
        if (toast == null) return;
        if (hasView && HostWindowOf(ws) is { IsVisible: true } host)
            host.ShowToast(toast);
        else
            Tell(toast);
    }

    /// Scans open Excel, Word, and PowerPoint windows belonging ONLY to ws (never other views), respecting
    /// Hands-Off and elevated-helper boundaries, and classifies each for "Reply with files…".
    public async Task<IReadOnlyList<ReplyFileItem>> ScanReplyFilesAsync(Workspace ws, CancellationToken ct = default)
    {
        if (Quitting || !Views.Contains(ws)) return [];

        var candidates = ws.Tabs.OfType<WindowTab>()
            .Where(tab => !tab.Released
                && !tab.GivenBack
                && !tab.Saved.ViaHelper
                && OfficeDocs.SupportsReplyFiles(tab.Process)
                && !HandsOff.Pid(tab.Saved.Pid))
            .Select(tab => (tab.Hwnd, tab.Process, tab.Title, tab.FilePath))
            .ToList();

        if (candidates.Count == 0) return [];

        var mounts = await Task.Run(OneDrivePathMapper.ReadLocalMounts, ct).ConfigureAwait(false);
        var items = new List<ReplyFileItem>(candidates.Count);
        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var (saved, comPath) = await OfficeDocs.SavedForReplyAsync(c.Hwnd, c.Process).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // comPath == "" means COM explicitly reported a never-saved document; null means COM couldn't answer,
            // in which case TaskReplyFilesRules falls back to cached c.FilePath (or classifies Unreadable if absent).
            var effectivePath = TaskReplyFilesRules.EffectivePath(comPath, c.FilePath);
            var localPath = await Task.Run(
                () => OneDrivePathMapper.Resolve(effectivePath, mounts, OneDrivePathMapper.IsLocalHydratedFile), ct).ConfigureAwait(false);
            items.Add(TaskReplyFilesRules.Classify(comPath, saved, localPath, c.Title, c.FilePath));
        }

        return TaskReplyFilesRules.PrepareList(items);
    }

    /// Sends a Focus → Task "reply-with-attachments" request for ws's linked task over Task's local pipe.
    /// Uses the 18 s exchange timeout (> Task's 15 s op timeout) and returns the result so the popover can
    /// display inline errors or close.
    public async Task<TaskCallResult> ReplyWithFilesAsync(
        Workspace ws,
        bool replyAll,
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        if (Quitting)
            return new TaskCallResult(TaskCallStatus.NotRunning);
        if (!Settings.Current.AllowTaskOpenViews)
            return new TaskCallResult(TaskCallStatus.Failed, null, "disabled");
        var taskId = ResolveReplyTaskId(ws);
        if (taskId == null)
            return new TaskCallResult(TaskCallStatus.Failed, null, "not-found");

        byte[] payload;
        try
        {
            payload = TaskProtocol.WriteReplyWithAttachmentsRequest(taskId, replyAll, paths);
        }
        catch (TaskProtocol.ReplyPayloadTooLargeException ex)
        {
            Store.Log($"task pipe: reply-with-attachments rejected locally (too-large): {ex.Message}");
            return new TaskCallResult(TaskCallStatus.Failed, null, "too-large");
        }
        catch (ArgumentOutOfRangeException ex)
        {
            var code = paths is { Count: > TaskProtocol.MaxReplyFiles } ? "too-large" : "no-files";
            Store.Log($"task pipe: reply-with-attachments rejected locally ({code}): {ex.Message}");
            return new TaskCallResult(TaskCallStatus.Failed, null, code);
        }
        catch (ArgumentException ex)
        {
            Store.Log($"task pipe: reply-with-attachments rejected locally (bad-request): {ex.Message}");
            return new TaskCallResult(TaskCallStatus.Failed, null, "bad-request");
        }

        Native.AllowSetForegroundWindow(Native.ASFW_ANY);
        var res = await _taskClient.SendAsync(payload, ct, TaskPipeClient.ReplyWithAttachmentsTimeoutMs);
        Store.Log($"task pipe: reply-with-attachments ({(replyAll ? "reply-all" : "reply")}, {paths.Count} file(s)) for {taskId[..8]} -> {res.Status}"
            + (res.Attached is { } n ? $" (attached {n})" : "")
            + (res.Error != null ? $" ({res.Error})" : ""));
        return res;
    }

    string? ResolveReplyTaskId(Workspace ws)
    {
        if (!Views.Contains(ws) || ws.LinkedTasks.Count == 0) return null;
        if (ActiveTask is { } active && ws.LinkedTasks.Contains(active.TaskId, StringComparer.OrdinalIgnoreCase))
            return TaskLinks.NormalizeId(active.TaskId);
        for (var i = ws.LinkedTasks.Count - 1; i >= 0; i--)
            if (TaskLinks.NormalizeId(ws.LinkedTasks[i]) is { } id)
                return id;
        return null;
    }

    async Task SendActiveTaskActionAsync(string op, byte[] payload, string taskId, bool clearOnOk, Action? onOk = null)
    {
        if (Quitting || !Settings.Current.AllowTaskOpenViews || _taskActionInFlight) return;
        var startedSeq = _activeTaskSeq;
        _taskActionInFlight = true;
        TaskCallResult result;
        try
        {
            result = await _taskClient.SendAsync(payload);
        }
        finally
        {
            _taskActionInFlight = false;
        }
        if (Quitting || !Settings.Current.AllowTaskOpenViews) return;
        if (_activeTaskSeq != startedSeq) return;
        if (result.Status == TaskCallStatus.Ok)
        {
            if (clearOnOk && ActiveTask?.TaskId == taskId)
                SetActiveTask(null);
            onOk?.Invoke();
            return;
        }
        Store.Log($"task pipe: {op} for {taskId[..8]} -> {result.Status}" + (result.Error != null ? $" ({result.Error})" : ""));
        var outcome = ActiveTaskState.Outcome(result, clearOnOk);
        if (outcome.ClearActive && ActiveTask?.TaskId == taskId)
            SetActiveTask(null);
        if (outcome.Toast != null)
            Tell(outcome.Toast);
    }

    byte[]? HandleIncomingTaskDone(TaskDoneRequest req, long arrivedAt)
    {
        var now = Environment.TickCount64;
        if (TaskPipeServer.IsLate(arrivedAt, now))
        {
            Store.Log($"task pipe: dropped late task-done ({now - arrivedAt} ms)");
            return null;
        }
        if (Quitting) return TaskProtocol.Failed(TaskError.Quitting);
        if (!Settings.Current.AllowTaskOpenViews) return null;
        HandleTaskDone(req.TaskId);
        return TaskProtocol.Ok();
    }

    void HandleTaskDone(string taskId)
    {
        if (ActiveTask?.TaskId == taskId)
            SetActiveTask(null);
        var now = Environment.TickCount64;
        if (_lastDoneTidy is { } prev && prev.TaskId == taskId && now - prev.AtMs < 15_000)
            return;
        var ws = TaskLinks.Unlink(Views, taskId);
        if (ws == null) return;
        Save();
        ActiveTaskChanged?.Invoke();
        Action? toastAction = null;
        if (TaskLinks.ShouldOfferTidyUp(ws.LinkedTasks.Count, Views.Count, _hotkeys?.IsQuietInFront() == true))
        {
            var host = HostWindowOf(ws) is { IsVisible: true } visible
                ? visible
                : _recent.Select(HostWindowOf).FirstOrDefault(h => h is { IsVisible: true });
            if (host != null)
            {
                toastAction = () => CloseViewNow(ws);
                host.ShowToast(
                    $"Task done — tidy up “{ws.Name}”?",
                    "Close view", toastAction,
                    second: CanPark(ws) ? ("Park view", () => Park(ws)) : null);
            }
        }
        _lastDoneTidy = (taskId, ws.Id, now, toastAction);
        Store.Log($"task pipe: task-done unlinked {taskId[..8]} from \"{ws.Name}\"");
    }

    byte[]? HandleTaskReopened(TaskReopenedRequest req, long arrivedAt)
    {
        var now = Environment.TickCount64;
        if (TaskPipeServer.IsLate(arrivedAt, now))
        {
            Store.Log($"task pipe: dropped late task-reopened ({now - arrivedAt} ms)");
            return null;
        }
        if (Quitting) return TaskProtocol.Failed(TaskError.Quitting);
        if (!Settings.Current.AllowTaskOpenViews) return null;
        if (_lastDoneTidy is { } prev && prev.TaskId == req.TaskId)
        {
            _lastDoneTidy = null;
            if (prev.ToastAction != null)
                foreach (var w in AllWindows)
                    w.HideToast(prev.ToastAction);
            if (Views.FirstOrDefault(v => v.Id == prev.ViewId) is { } ws)
            {
                TaskLinks.Link(Views, ws, req.TaskId);
                Save();
                ActiveTaskChanged?.Invoke();
                Store.Log($"task pipe: task-reopened restored {req.TaskId[..8]} to \"{ws.Name}\"");
            }
        }
        return TaskProtocol.Ok();
    }

    /// Best-effort theme sync from Task (Step 2d): applies and saves without echoing back to Task.
    byte[]? HandleSetTheme(SetThemeRequest req, long arrivedAt)
    {
        var now = Environment.TickCount64;
        if (TaskPipeServer.IsLate(arrivedAt, now))
        {
            Store.Log($"task pipe: dropped late set-theme ({now - arrivedAt} ms)");
            return null;
        }
        if (Quitting) return TaskProtocol.Failed(TaskError.Quitting);
        if (!Settings.Current.AllowTaskOpenViews) return null;
        if (Settings.Current.Appearance != req.Appearance)
        {
            Settings.Current.Appearance = req.Appearance;
            Theme.Apply();
            Settings.Current.Save();
            Store.Log($"task pipe: set-theme -> {req.Appearance}");
        }
        return TaskProtocol.Ok();
    }

    /// Asks Task's local AI model to suggest a short view name from ws's tab titles (Step 3).
    /// Uses a 10 s exchange timeout; manual rename during inference always wins; auto mode stays silent on errors.
    public async Task SuggestViewNameAsync(Workspace ws, bool auto = false)
    {
        if (Quitting || !Settings.Current.AllowTaskOpenViews || !Views.Contains(ws)) return;
        if (auto && (!TaskViewNamingRules.IsGenericViewName(ws.Name) || _hotkeys?.IsQuietInFront() == true || _autoNamedViews.Contains(ws.Id)))
            return;

        var titles = TaskViewNamingRules.FromView(ws);
        if (titles == null)
        {
            if (!auto)
            {
                const string emptyToast = "Add a tab first to suggest a name.";
                if (HostWindowOf(ws) is { IsVisible: true } emptyHost) emptyHost.ShowToast(emptyToast);
                else Tell(emptyToast);
            }
            return;
        }

        if (auto) _autoNamedViews.Add(ws.Id);
        var originalName = ws.Name;
        var payload = TaskProtocol.SuggestViewName(titles, auto);
        var res = await _taskClient.SendAsync(payload, exchangeTimeoutMs: TaskPipeClient.SuggestNameTimeoutMs);

        if (Quitting || !Settings.Current.AllowTaskOpenViews || !Views.Contains(ws)) return;
        if (ws.Name != originalName) return;

        if (res.Status == TaskCallStatus.Ok && TaskViewNamingRules.CleanSuggestedName(res.Name) is { } suggested)
        {
            if (auto && !TaskViewNamingRules.IsGenericViewName(ws.Name)) return;
            if (suggested == originalName) return;
            ws.Name = suggested;
            Save();
            Store.Log($"task pipe: suggest-view-name ({(auto ? "auto" : "manual")}) -> \"{suggested}\"");
            Action undo = () =>
            {
                if (Quitting || !Views.Contains(ws) || ws.Name != suggested) return;
                ws.Name = originalName;
                Save();
            };
            if (auto)
            {
                if (_hotkeys?.IsQuietInFront() != true && HostWindowOf(ws) is { IsVisible: true } host)
                    host.ShowToast($"Renamed view to “{suggested}”.", "Undo", undo);
            }
            else
            {
                var toast = $"Renamed to “{suggested}”.";
                if (HostWindowOf(ws) is { IsVisible: true } host)
                    host.ShowToast(toast, "Undo", undo);
                else
                    TellWith(toast, "Undo", undo);
            }
            return;
        }

        Store.Log($"task pipe: suggest-view-name ({(auto ? "auto" : "manual")}) -> {res.Status}" +
            (res.Error != null ? $" ({res.Error})" : ""));
        if (auto) return;

        var errorToast = TaskViewNamingRules.ToastForError(res) ?? "Couldn't suggest a view name.";
        if (HostWindowOf(ws) is { IsVisible: true } errHost)
            errHost.ShowToast(errorToast);
        else
            Tell(errorToast);
    }

    /// Best-effort theme sync to Task (Step 2d). Called ONLY when the user explicitly changes Appearance
    /// in SettingsWindow.Look_Checked (never from Theme.Changed, UserPreferenceChanged, HighContrast, startup, or ReadLateMerged).
    public void NotifyThemeChanged(Appearance appearance)
    {
        if (!Settings.Current.AllowTaskOpenViews || Quitting) return;
        _ = _taskClient.SendAsync(TaskProtocol.SetTheme(appearance));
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
            if (!string.IsNullOrWhiteSpace(req.Mail) && _failedTaskMails.IsPendingRetry(req.Mail))
            {
                var existing = TaskMailRules.FindExistingMailTab(Views, ws, req.Mail);
                if (_failedTaskMails.ShouldRetry(req.Mail, existing.Kind))
                {
                    Store.Log($"task pipe: retrying previously failed task email for \"{ws.Name}\"");
                    OpenTaskMail(ws, req.Mail);
                }
                else
                {
                    _failedTaskMails.Clear(req.Mail);
                }
            }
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
        ActiveTaskChanged?.Invoke();
        Open(ws, "task");
        OnTaskViewLinked(ws, req);
    }

    void OnTaskAskExistingView(TaskRequest req, Workspace ws)
    {
        if (Quitting || !Views.Contains(ws)) return;
        TaskLinks.Link(Views, ws, req.TaskId);
        Save();
        ActiveTaskChanged?.Invoke();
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
        ActiveTaskChanged?.Invoke();
        Store.Log($"task pipe: forgot linked tasks for \"{ws.Name}\"");
    }
}
