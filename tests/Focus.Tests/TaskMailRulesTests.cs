using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskMailRulesTests
{
    [Fact]
    public void Failed_open_marks_entry_retryable_and_relaunch_retries_when_no_tab_exists()
    {
        var tracker = new TaskMailRetryTracker();
        const string entryId = "00000000ABCD1234";

        Assert.False(tracker.IsPendingRetry(entryId));
        Assert.False(tracker.ShouldRetry(entryId, ExistingMailKind.None));

        tracker.RecordFailure(entryId);

        Assert.True(tracker.IsPendingRetry(entryId));
        Assert.True(tracker.ShouldRetry(entryId, ExistingMailKind.None));
        // Case-insensitive and whitespace-tolerant matching.
        Assert.True(tracker.ShouldRetry("  00000000abcd1234  ", ExistingMailKind.None));
    }

    [Fact]
    public void Subsequent_success_clears_retryable_state()
    {
        var tracker = new TaskMailRetryTracker();
        const string entryId = "00000000DEADBEEF";

        tracker.RecordFailure(entryId);
        Assert.True(tracker.ShouldRetry(entryId, ExistingMailKind.None));

        tracker.Clear("00000000deadbeef");

        Assert.False(tracker.IsPendingRetry(entryId));
        Assert.False(tracker.ShouldRetry(entryId, ExistingMailKind.None));
    }

    [Fact]
    public void Clean_open_followed_by_user_closing_email_does_not_retry_on_relaunch()
    {
        var tracker = new TaskMailRetryTracker();
        const string entryId = "00000000CAFEBABE";

        // Initial open succeeded (Clear called, RecordFailure never called).
        tracker.Clear(entryId);

        // User later intentionally closes the email (either greyed ClosedTab or completely gone).
        Assert.False(tracker.ShouldRetry(entryId, ExistingMailKind.ClosedInTarget));
        Assert.False(tracker.ShouldRetry(entryId, ExistingMailKind.None));
    }

    [Theory]
    [InlineData(ExistingMailKind.InTarget)]
    [InlineData(ExistingMailKind.InOtherView)]
    [InlineData(ExistingMailKind.ClosedInTarget)]
    [InlineData(ExistingMailKind.ClosedInOtherView)]
    public void Failed_open_does_not_retry_when_existing_live_or_closed_tab_is_present(ExistingMailKind kind)
    {
        var tracker = new TaskMailRetryTracker();
        const string entryId = "0000000011223344";

        tracker.RecordFailure(entryId);

        Assert.False(tracker.ShouldRetry(entryId, kind));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_or_null_entry_ids_are_ignored(string? entryId)
    {
        var tracker = new TaskMailRetryTracker();

        tracker.RecordFailure(entryId);
        Assert.False(tracker.IsPendingRetry(entryId));
        Assert.False(tracker.ShouldRetry(entryId, ExistingMailKind.None));

        tracker.Clear(entryId);
        Assert.False(tracker.IsPendingRetry(entryId));
    }

    [Fact]
    public void OpenTaskMailAsync_records_failure_on_disconnected_or_invalid_hwnd_and_clears_on_success()
    {
        var src = SourceText.Read("ViewManager.Outlook.cs");
        Assert.Contains("readonly TaskMailRetryTracker _failedTaskMails = new();", src);

        var body = SourceText.Body(src, "async Task OpenTaskMailAsync(Workspace ws, string entryId)");

        var noOutlookAt = body.IndexOf("if (_outlook is not { IsConnected: true } svc)", StringComparison.Ordinal);
        var recordNoOutlookAt = body.IndexOf("_failedTaskMails.RecordFailure(entryId);", noOutlookAt, StringComparison.Ordinal);
        var noOutlookToastAt = body.IndexOf("ShowToast(TaskMailNoOutlook)", noOutlookAt, StringComparison.Ordinal);
        Assert.True(noOutlookAt > 0 && recordNoOutlookAt > noOutlookAt && recordNoOutlookAt < noOutlookToastAt,
            "Disconnected Outlook path must record failure before returning");

        var badHwndAt = body.IndexOf("if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd))", StringComparison.Ordinal);
        var recordBadHwndAt = body.IndexOf("_failedTaskMails.RecordFailure(entryId);", badHwndAt, StringComparison.Ordinal);
        var badHwndToastAt = body.IndexOf("ShowToast(TaskMailOpenFailed)", badHwndAt, StringComparison.Ordinal);
        Assert.True(badHwndAt > 0 && recordBadHwndAt > badHwndAt && recordBadHwndAt < badHwndToastAt,
            "Invalid hwnd / open failure path must record failure before returning");

        var clearSuccessAt = body.IndexOf("_failedTaskMails.Clear(entryId);", badHwndToastAt, StringComparison.Ordinal);
        var addWinAt = body.IndexOf("AddWindow(hwnd, ws, tagEmail: false", StringComparison.Ordinal);
        Assert.True(clearSuccessAt > badHwndToastAt && clearSuccessAt < addWinAt,
            "Successful open must clear recorded failure");
    }

    [Fact]
    public void HandleTaskRequest_retries_only_when_failed_and_no_existing_tab()
    {
        var src = SourceText.Read("ViewManager.Tasks.cs");
        var handle = SourceText.Body(src, "byte[]? HandleTaskRequest(TaskRequest req, long arrivedAt)");

        var pendingAt = handle.IndexOf("_failedTaskMails.IsPendingRetry(req.Mail)", StringComparison.Ordinal);
        var findAt = handle.IndexOf("TaskMailRules.FindExistingMailTab(Views, ws, req.Mail)", StringComparison.Ordinal);
        var shouldRetryAt = handle.IndexOf("_failedTaskMails.ShouldRetry(req.Mail, existing.Kind)", StringComparison.Ordinal);
        var openMailAt = handle.IndexOf("OpenTaskMail(ws, req.Mail);", StringComparison.Ordinal);
        var clearAt = handle.IndexOf("_failedTaskMails.Clear(req.Mail);", StringComparison.Ordinal);

        Assert.True(pendingAt > 0 && findAt > pendingAt && shouldRetryAt > findAt && openMailAt > shouldRetryAt && clearAt > openMailAt,
            "HandleTaskRequest must guard retry with IsPendingRetry -> FindExistingMailTab -> ShouldRetry -> OpenTaskMail, and Clear when an existing tab is found");
    }
}
