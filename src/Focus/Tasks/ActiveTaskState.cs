namespace FocusApp.Tasks;

/// Lifecycle state of the currently running/ended task pushed by Task over task-state.
public enum ActiveTaskMode { Idle, Running, Ended }

/// Immutable snapshot of the active task currently tracked by Focus (Step 2a).
public sealed record ActiveTaskSnapshot(
    ActiveTaskMode Mode,
    string TaskId,
    string Title,
    DateTimeOffset? EndsAtUtc,
    string? NextStep);

/// Pure state transitions and action-result rules for the active task (tested without WPF).
public static class ActiveTaskState
{
    public readonly record struct ActionOutcome(bool ClearActive, string? Toast);

    /// Applies an incoming task-state request to the current snapshot.
    /// Running/Ended replaces the snapshot; Idle clears it only if TaskId matches (so a stale
    /// Idle for an older task never wipes a newly started task).
    public static ActiveTaskSnapshot? Apply(ActiveTaskSnapshot? current, TaskStateRequest req) =>
        req.Mode switch
        {
            ActiveTaskMode.Running or ActiveTaskMode.Ended => new ActiveTaskSnapshot(
                req.Mode,
                req.TaskId,
                req.Title ?? TaskProtocol.FallbackTitle,
                req.Mode == ActiveTaskMode.Running ? req.EndsAtUtc : null,
                req.NextStep),
            ActiveTaskMode.Idle => current != null && current.TaskId == req.TaskId ? null : current,
            _ => current,
        };

    /// Maps a Focus → Task action result to whether ActiveTask should clear and which toast (if any) to show.
    public static ActionOutcome Outcome(TaskCallResult result, bool clearOnOk) => result.Status switch
    {
        TaskCallStatus.Ok => new(clearOnOk, null),
        TaskCallStatus.NotRunning => new(true, "Task isn't running."),
        TaskCallStatus.NoAnswer => new(false, "Task didn't answer."),
        TaskCallStatus.VersionMismatch => new(false, "Update Task or Focus."),
        TaskCallStatus.Failed => new(result.Error is "already-done" or "not-found", null),
        _ => default,
    };
}
