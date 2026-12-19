using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskStep2bTests
{
    const string TaskA = "0123456789abcdef0123456789abcdef";
    const string TaskB = "fedcba9876543210fedcba9876543210";

    static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    sealed class FakeView(string name, params string[] links)
    {
        public string Name { get; } = name;
        public List<string> Links { get; } = [.. links];
    }

    [Fact]
    public void ReadIncoming_parses_valid_task_done_and_normalizes_hex()
    {
        var (req, err) = TaskProtocol.ReadIncoming(Bytes($$"""{"v":1,"op":"task-done","task":"{{TaskA.ToUpperInvariant()}}"}"""));
        Assert.Equal(TaskError.None, err);
        var done = Assert.IsType<TaskDoneRequest>(req);
        Assert.Equal(TaskA, done.TaskId);
    }

    [Fact]
    public void ReadIncoming_parses_valid_task_reopened_and_normalizes_hex()
    {
        var (req, err) = TaskProtocol.ReadIncoming(Bytes($$"""{"v":1,"op":"task-reopened","task":"{{TaskB.ToUpperInvariant()}}"}"""));
        Assert.Equal(TaskError.None, err);
        var reopened = Assert.IsType<TaskReopenedRequest>(req);
        Assert.Equal(TaskB, reopened.TaskId);
    }

    [Theory]
    [InlineData("""{"v":1,"op":"task-done"}""")]
    [InlineData("""{"v":1,"op":"task-done","task":"not-hex"}""")]
    [InlineData("""{"v":1,"op":"task-done","task":123}""")]
    [InlineData("""{"v":1,"op":"task-done","task":"0123456789abcdef0123456789abcdef","extra":true}""")]
    [InlineData("""{"v":1,"op":"task-done","task":"0123456789abcdef0123456789abcdef","task":"0123456789abcdef0123456789abcdef"}""")]
    [InlineData("""{"v":1,"op":"task-done","task":"0123456789abcdef0123456789abcdef","nested":{}}""")]
    [InlineData("""{"v":1,"op":"task-reopened"}""")]
    [InlineData("""{"v":1,"op":"task-reopened","task":"short"}""")]
    [InlineData("""{"v":1,"op":"task-reopened","task":"0123456789abcdef0123456789abcdef","extra":"x"}""")]
    [InlineData("""{"v":1,"op":"task-reopened","task":"0123456789abcdef0123456789abcdef","task":"0123456789abcdef0123456789abcdef"}""")]
    public void ReadIncoming_rejects_malformed_task_done_and_task_reopened(string json)
    {
        var (req, err) = TaskProtocol.ReadIncoming(Bytes(json));
        Assert.Null(req);
        Assert.Equal(TaskError.None, err);
    }

    [Fact]
    public void ReadIncoming_returns_version_error_for_wrong_version_on_step2b_ops()
    {
        var (req1, err1) = TaskProtocol.ReadIncoming(Bytes($$"""{"v":2,"op":"task-done","task":"{{TaskA}}"}"""));
        Assert.Null(req1);
        Assert.Equal(TaskError.Version, err1);

        var (req2, err2) = TaskProtocol.ReadIncoming(Bytes($$"""{"v":2,"op":"task-reopened","task":"{{TaskA}}"}"""));
        Assert.Null(req2);
        Assert.Equal(TaskError.Version, err2);
    }

    [Fact]
    public void AddNote_emits_utf8_without_bom_sanitized_and_capped_at_200_graphemes()
    {
        var raw = TaskProtocol.AddNote(TaskA.ToUpperInvariant(), "  Wait on\r\n\u202E\tSamira's Q3 numbers  ");
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        Assert.Equal((byte)'\n', raw[^1]);

        using var doc = JsonDocument.Parse(raw.AsMemory(0, raw.Length - 1));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("add-note", root.GetProperty("op").GetString());
        Assert.Equal(TaskA, root.GetProperty("task").GetString());
        Assert.Equal("Wait onSamira's Q3 numbers", root.GetProperty("text").GetString());

        // 210 emoji grapheme clusters -> capped at 200 without splitting surrogate pairs
        var emojis = string.Concat(Enumerable.Repeat("🚀", 210));
        var cappedRaw = TaskProtocol.AddNote(TaskA, emojis);
        using var cappedDoc = JsonDocument.Parse(cappedRaw.AsMemory(0, cappedRaw.Length - 1));
        var cappedText = cappedDoc.RootElement.GetProperty("text").GetString()!;
        Assert.Equal(TaskProtocol.MaxNote, new StringInfo(cappedText).LengthInTextElements);
    }

    [Theory]
    [InlineData(TaskA, "")]
    [InlineData(TaskA, "   \r\n\t  ")]
    [InlineData(TaskA, "\u202E\u200F")]
    [InlineData("not-a-valid-id", "Valid note")]
    public void AddNote_throws_on_invalid_id_or_blank_note(string taskId, string text)
    {
        Assert.Throws<ArgumentException>(() => TaskProtocol.AddNote(taskId, text));
    }

    [Fact]
    public void Unlink_removes_task_from_matching_view_and_returns_it_or_null()
    {
        var v1 = new FakeView("General", TaskA, TaskB);
        var v2 = new FakeView("Client X");
        FakeView[] views = [v1, v2];

        var removed = TaskLinks.Unlink(views, v => v.Links, TaskA.ToUpperInvariant());
        Assert.Same(v1, removed);
        Assert.Equal([TaskB], v1.Links);
        Assert.Empty(v2.Links);

        Assert.Null(TaskLinks.Unlink(views, v => v.Links, TaskA));
        Assert.Null(TaskLinks.Unlink(views, v => v.Links, "bad-id"));
    }

    [Theory]
    [InlineData(0, 2, false, true)]
    [InlineData(0, 5, false, true)]
    [InlineData(0, 1, false, false)]
    [InlineData(0, 0, false, false)]
    [InlineData(1, 2, false, false)]
    [InlineData(3, 5, false, false)]
    [InlineData(0, 2, true, false)]
    [InlineData(1, 2, true, false)]
    [InlineData(0, 1, true, false)]
    public void ShouldOfferTidyUp_enforces_all_guard_conditions(
        int remainingLinkedTasks, int totalViews, bool quietInFront, bool expected)
    {
        Assert.Equal(expected, TaskLinks.ShouldOfferTidyUp(remainingLinkedTasks, totalViews, quietInFront));
    }

    [Fact]
    public void ViewManager_and_ViewWindow_wire_step2b_done_reopened_and_note()
    {
        var tasksCode = SourceText.Read("ViewManager.Tasks.cs");
        Assert.Contains("TaskDoneRequest done => HandleIncomingTaskDone(done, arrivedAt),", tasksCode);
        Assert.Contains("TaskReopenedRequest reopened => HandleTaskReopened(reopened, arrivedAt),", tasksCode);
        Assert.Contains("CloseTaskNote();", SourceText.Body(tasksCode, "void StopTaskPipe()"));

        var doneBody = SourceText.Body(tasksCode, "void HandleTaskDone(");
        Assert.Contains("_lastDoneTidy", doneBody);
        Assert.Contains("15_000", doneBody);
        Assert.Contains("TaskLinks.Unlink(Views, taskId)", doneBody);
        Assert.Contains("TaskLinks.ShouldOfferTidyUp(", doneBody);
        Assert.Contains("CloseViewNow(ws)", doneBody);
        Assert.Contains("CanPark(ws)", doneBody);
        Assert.Contains("Park(ws)", doneBody);

        var completeBody = SourceText.Body(tasksCode, "public Task CompleteActiveTaskAsync()");
        Assert.Contains("HandleTaskDone(taskId)", completeBody);

        var snoozeBody = SourceText.Body(tasksCode, "public Task SnoozeActiveTaskAsync(");
        Assert.Contains("PromptNextStepNote(taskId, title, afterSnooze: true)", snoozeBody);

        var reopenedBody = SourceText.Body(tasksCode, "byte[]? HandleTaskReopened(");
        Assert.Contains("TaskPipeServer.IsLate(", reopenedBody);
        Assert.Contains("if (Quitting)", reopenedBody);
        Assert.Contains("!Settings.Current.AllowTaskOpenViews", reopenedBody);
        Assert.Contains("HideToast(", reopenedBody);
        Assert.Contains("TaskLinks.Link(Views, ws, req.TaskId);", reopenedBody);

        var barCode = SourceText.Read("ViewWindow.TaskBar.cs");
        Assert.Contains("void TaskNote_Click(", barCode);
        Assert.Contains("_views.PromptActiveTaskNote();", barCode);

        var srcDir = Path.Combine(Path.GetDirectoryName(typeof(SourceText).Assembly.Location)!, "..", "..", "..", "..", "..", "src", "Focus");
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var viewDoc = XDocument.Parse(File.ReadAllText(Path.Combine(srcDir, "ViewWindow.xaml")));
        var taskActions = viewDoc.Descendants(p + "StackPanel").Single(e => (string?)e.Attribute(x + "Name") == "TaskActionsPanel");
        var taskBtn = taskActions.Descendants(p + "Button").Single(e => (string?)e.Attribute(x + "Name") == "TaskActionsButton");
        Assert.Equal("TaskActions_Click", (string?)taskBtn.Attribute("Click"));
        Assert.Contains("Header = \"Note…\"", barCode);
        Assert.Contains("note.Click += TaskNote_Click;", barCode);

        var noteDoc = XDocument.Parse(File.ReadAllText(Path.Combine(srcDir, "Tasks", "TaskNoteWindow.xaml")));
        var win = noteDoc.Root!;
        Assert.Equal("None", (string?)win.Attribute("WindowStyle"));
        Assert.Equal("True", (string?)win.Attribute("ShowInTaskbar"));
        Assert.Equal("False", (string?)win.Attribute("Topmost"));
        var noteBox = noteDoc.Descendants(p + "TextBox").Single(e => (string?)e.Attribute(x + "Name") == "NoteBox");
        Assert.Equal("200", (string?)noteBox.Attribute("MaxLength"));
        var saveBtn = noteDoc.Descendants(p + "Button").Single(e => (string?)e.Attribute(x + "Name") == "SaveBtn");
        Assert.Equal("True", (string?)saveBtn.Attribute("IsDefault"));
        var skipBtn = noteDoc.Descendants(p + "Button").Single(e => (string?)e.Attribute(x + "Name") == "SkipBtn");
        Assert.Equal("True", (string?)skipBtn.Attribute("IsCancel"));

        var noteCode = SourceText.Read(Path.Combine("Tasks", "TaskNoteWindow.xaml.cs"));
        Assert.Contains("Theme.Track(this);", noteCode);
    }
}
