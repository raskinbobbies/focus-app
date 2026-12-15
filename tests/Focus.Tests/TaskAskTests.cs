using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskAskTests
{
    sealed class FakeView(string name, bool namedFromTask = false, string?[]? liveMails = null, string?[]? closedMails = null)
    {
        public Guid Id { get; } = new("3f9a21c0-1111-2222-3333-444444444444");
        public string Name { get; } = name;
        public bool NamedFromTask { get; set; } = namedFromTask;
        public List<string> LinkedTasks { get; } = new();
        public IEnumerable<string?> MailEntryIds() =>
            (liveMails ?? []).Concat(closedMails ?? []);
    }

    static string Id(int n) => n.ToString("x32");

    // ── FindViewWithMail ──

    [Fact]
    public void FindViewWithMail_matches_live_or_closed_email_case_insensitively()
    {
        var work = new FakeView("Work", liveMails: [null, "00000000ABCD1234"]);
        var archive = new FakeView("Archive", closedMails: ["00000000deadbeef"]);
        FakeView[] views = [work, archive];

        Assert.Same(work, TaskLinks.FindViewWithMail(views, v => v.MailEntryIds(), "00000000abcd1234"));
        Assert.Same(archive, TaskLinks.FindViewWithMail(views, v => v.MailEntryIds(), "00000000DEADBEEF"));
        Assert.Null(TaskLinks.FindViewWithMail(views, v => v.MailEntryIds(), null));
        Assert.Null(TaskLinks.FindViewWithMail(views, v => v.MailEntryIds(), ""));
        Assert.Null(TaskLinks.FindViewWithMail(views, v => v.MailEntryIds(), "   "));
        Assert.Null(TaskLinks.FindViewWithMail(views, v => v.MailEntryIds(), "0000000099999999"));
    }

    [Fact]
    public void FindViewWithMail_returns_first_matching_view()
    {
        var first = new FakeView("First", closedMails: ["AABBCCDD"]);
        var second = new FakeView("Second", liveMails: ["aabbccdd"]);
        Assert.Same(first, TaskLinks.FindViewWithMail([first, second], v => v.MailEntryIds(), "aabbccdd"));
    }

    // ── New-view and existing-view link flows ──

    [Fact]
    public void New_view_flow_keeps_neutral_category_and_normalizes_task_id()
    {
        var existing = new FakeView("Client X");
        var created = new FakeView("Secret Q3 plan", namedFromTask: true);
        FakeView[] views = [existing, created];

        Assert.True(TaskLinks.Link(views.Select(v => v.LinkedTasks), created.LinkedTasks, Id(42).ToUpperInvariant()));
        Assert.True(created.NamedFromTask);
        Assert.Equal("Task 3f9a21c0", TaskLinks.CategoryNameOf(created.Id, created.Name, created.NamedFromTask));
        Assert.Equal([Id(42)], created.LinkedTasks);
    }

    [Fact]
    public void Existing_view_flow_keeps_NamedFromTask_false_moves_link_and_forgets_all()
    {
        var other = new FakeView("Other");
        var target = new FakeView("Client X", namedFromTask: false);
        other.LinkedTasks.Add(Id(7));
        FakeView[] views = [other, target];

        Assert.True(TaskLinks.Link(views.Select(v => v.LinkedTasks), target.LinkedTasks, Id(7).ToUpperInvariant()));
        Assert.False(target.NamedFromTask);
        Assert.Equal("Client X", TaskLinks.CategoryNameOf(target.Id, target.Name, target.NamedFromTask));
        Assert.Empty(other.LinkedTasks);
        Assert.Equal([Id(7)], target.LinkedTasks);

        TaskLinks.ForgetAll(target.LinkedTasks);
        Assert.Empty(target.LinkedTasks);
    }

    // ── Source wiring checks ──

    [Fact]
    public void TaskLinks_Views_checks_both_WindowTab_and_ClosedTab_mail_ids()
    {
        var src = SourceText.Read("Tasks/TaskLinks.Views.cs");
        Assert.Contains("FindViewWithMail(IEnumerable<Workspace> views, string? mailEntryId)", src);
        Assert.Contains("WindowTab wt", src);
        Assert.Contains("wt.MailEntryId", src);
        Assert.Contains("ClosedTab ct", src);
        Assert.Contains("ct.EntryId", src);
    }

    [Fact]
    public void ViewManager_Tasks_wires_nonblocking_ask_box_stop_and_forget()
    {
        var src = SourceText.Read("ViewManager.Tasks.cs");

        var handle = SourceText.Body(src, "byte[] HandleUnlinkedTask(TaskRequest req)");
        Assert.Contains("TaskLinks.FindViewWithMail(Views, req.Mail)", handle);
        Assert.Contains("_taskAsk.ShowRequest(req, prepicked);", handle);
        Assert.Contains("return TaskProtocol.Asking();", handle);
        Assert.DoesNotContain("await ", handle);
        Assert.DoesNotContain("ShowDialog", handle);

        var stop = SourceText.Body(src, "void StopTaskPipe()");
        Assert.Contains("CloseTaskAsk();", stop);

        var closeAsk = SourceText.Body(src, "void CloseTaskAsk()");
        Assert.Contains("ask?.Close();", closeAsk);

        var newView = SourceText.Body(src, "void OnTaskAskNewView(TaskRequest req)");
        Assert.Contains("AddWorkspace(req.Title, namedFromTask: true)", newView);
        Assert.Contains("TaskLinks.Link(Views, ws, req.TaskId);", newView);
        Assert.Contains("Open(ws, \"task\");", newView);
        Assert.Contains("OnTaskViewLinked(ws, req);", newView);

        var existing = SourceText.Body(src, "void OnTaskAskExistingView(TaskRequest req, Workspace ws)");
        Assert.Contains("if (Quitting || !Views.Contains(ws)) return;", existing);
        Assert.Contains("TaskLinks.Link(Views, ws, req.TaskId);", existing);
        Assert.Contains("Open(ws, \"task\");", existing);
        Assert.Contains("OnTaskViewLinked(ws, req);", existing);

        var forget = SourceText.Body(src, "public void ForgetLinkedTasks(Workspace ws)");
        Assert.Contains("if (ws.LinkedTasks.Count == 0) return;", forget);
        Assert.Contains("TaskLinks.ForgetAll(ws);", forget);
        Assert.Contains("Save();", forget);
    }

    [Fact]
    public void ViewWindow_AddViewOptions_gates_Forget_linked_tasks_on_linked_count()
    {
        var src = SourceText.Read("ViewWindow.xaml.cs");
        var options = SourceText.Body(src, "void AddViewOptions(ItemsControl menu, Workspace ws, bool withPark)");
        var gateAt = options.IndexOf("if (ws.LinkedTasks.Count > 0)", StringComparison.Ordinal);
        var headerAt = options.IndexOf("Header = \"Forget linked tasks\"", StringComparison.Ordinal);
        var callAt = options.IndexOf("_views.ForgetLinkedTasks(ws)", StringComparison.Ordinal);
        var closeAt = options.IndexOf("Header = \"Close view\"", StringComparison.Ordinal);
        Assert.True(gateAt > 0 && gateAt < headerAt && headerAt < callAt && callAt < closeAt);
    }

    [Fact]
    public void TaskAskWindow_uses_lightweight_non_topmost_window_flags()
    {
        var xaml = SourceText.Read("Tasks/TaskAskWindow.xaml");
        Assert.Contains("ShowInTaskbar=\"True\"", xaml);
        Assert.Contains("Topmost=\"False\"", xaml);
        Assert.Contains("ResizeMode=\"NoResize\"", xaml);
        Assert.Contains("SizeToContent=\"WidthAndHeight\"", xaml);
        Assert.Contains("WindowStartupLocation=\"CenterScreen\"", xaml);
    }
}
