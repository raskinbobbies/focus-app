using System.Globalization;
using System.Text;
using System.Text.Json;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskStep2cTests
{
    const string HexMail = "000000001A2B3C4D5E6F";

    [Fact]
    public void CreateTask_with_valid_mail_emits_exact_utf8_no_bom_newline_terminated_json()
    {
        var raw = TaskProtocol.CreateTask("Re: Q3 vendor quotes approved", HexMail, "email");
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        Assert.Equal((byte)'\n', raw[^1]);
        Assert.Equal(
            $$"""{"v":1,"op":"create-task","title":"Re: Q3 vendor quotes approved","mail":"{{HexMail}}","source":"email"}""" + "\n",
            Encoding.UTF8.GetString(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-hex")]
    [InlineData("0123 4567")]
    [InlineData("01234567G")]
    public void CreateTask_without_or_with_invalid_mail_omits_mail_property(string? mail)
    {
        var raw = TaskProtocol.CreateTask("Review Q3 numbers", mail, "web");
        Assert.Equal((byte)'\n', raw[^1]);
        Assert.Equal(
            """{"v":1,"op":"create-task","title":"Review Q3 numbers","source":"web"}""" + "\n",
            Encoding.UTF8.GetString(raw));

        using var doc = JsonDocument.Parse(raw.AsMemory(0, raw.Length - 1));
        Assert.False(doc.RootElement.TryGetProperty("mail", out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("file")]
    [InlineData("EMAIL")]
    [InlineData("Web")]
    [InlineData("unknown")]
    public void CreateTask_throws_on_invalid_source(string source)
    {
        Assert.Throws<ArgumentException>(() => TaskProtocol.CreateTask("Title", null, source));
    }

    [Fact]
    public void CreateTask_sanitizes_title_truncates_graphemes_and_falls_back_to_Task()
    {
        var raw = TaskProtocol.CreateTask("  Line 1\r\n\u202E\tLine 2  ", null, "app");
        using (var doc = JsonDocument.Parse(raw.AsMemory(0, raw.Length - 1)))
        {
            Assert.Equal("Line 1Line 2", doc.RootElement.GetProperty("title").GetString());
            Assert.Equal("app", doc.RootElement.GetProperty("source").GetString());
        }

        var blank = TaskProtocol.CreateTask("  \r\n\t\u200F  ", null, "app");
        using (var doc = JsonDocument.Parse(blank.AsMemory(0, blank.Length - 1)))
            Assert.Equal(TaskProtocol.FallbackTitle, doc.RootElement.GetProperty("title").GetString());

        var emojis = string.Concat(Enumerable.Repeat("🚀", 120));
        var capped = TaskProtocol.CreateTask(emojis, null, "web");
        using (var doc = JsonDocument.Parse(capped.AsMemory(0, capped.Length - 1)))
        {
            var title = doc.RootElement.GetProperty("title").GetString()!;
            Assert.Equal(TaskProtocol.MaxTitle, new StringInfo(title).LengthInTextElements);
        }
    }

    [Fact]
    public void TaskCreateRules_builds_privacy_safe_drafts_for_email_web_and_app()
    {
        var email = TaskCreateRules.FromEmail("  Q3 budget\r\n ", HexMail);
        Assert.Equal("Q3 budget", email.Title);
        Assert.Equal(HexMail, email.MailEntryId);
        Assert.Equal("email", email.Source);

        var emailBadMail = TaskCreateRules.FromEmail("Q3 budget", "not-hex");
        Assert.Null(emailBadMail.MailEntryId);
        Assert.Equal("email", emailBadMail.Source);

        var web = TaskCreateRules.FromWeb("Docs — Focus");
        Assert.Equal("Docs — Focus", web.Title);
        Assert.Null(web.MailEntryId);
        Assert.Equal("web", web.Source);

        var rawHttps = TaskCreateRules.FromWeb("https://example.com/secret?token=123");
        Assert.Equal("Web page", rawHttps.Title);
        Assert.Null(rawHttps.MailEntryId);
        Assert.Equal("web", rawHttps.Source);

        var rawHttp = TaskCreateRules.FromWeb("http://internal.corp/private");
        Assert.Equal("Web page", rawHttp.Title);
        Assert.Null(rawHttp.MailEntryId);
        Assert.Equal("web", rawHttp.Source);

        var app = TaskCreateRules.FromApp("Q3.xlsx - Excel");
        Assert.Equal("Q3.xlsx - Excel", app.Title);
        Assert.Null(app.MailEntryId);
        Assert.Equal("app", app.Source);

        Assert.Equal(new TaskCreateDraft("Page", null, "web"), TaskCreateRules.ForTab(isWeb: true, isEmail: false, "Page", HexMail));
        Assert.Equal(new TaskCreateDraft("Mail", HexMail, "email"), TaskCreateRules.ForTab(isWeb: false, isEmail: true, "Mail", HexMail));
        Assert.Equal(new TaskCreateDraft("App", null, "app"), TaskCreateRules.ForTab(isWeb: false, isEmail: false, "App", HexMail));
    }

    [Theory]
    [InlineData(TaskCallStatus.Ok, "created", true, "Added to Task.")]
    [InlineData(TaskCallStatus.Ok, "created", false, "Added to Task.")]
    [InlineData(TaskCallStatus.Ok, "existing", true, "Already in Task — linked to this view.")]
    [InlineData(TaskCallStatus.Ok, "reopened", true, "Already in Task — linked to this view.")]
    [InlineData(TaskCallStatus.Ok, "existing", false, "Already in Task.")]
    [InlineData(TaskCallStatus.Ok, "reopened", false, "Already in Task.")]
    [InlineData(TaskCallStatus.NotRunning, null, false, "Task isn't running.")]
    [InlineData(TaskCallStatus.NoAnswer, null, false, "Task didn't answer.")]
    [InlineData(TaskCallStatus.VersionMismatch, null, false, "Update Task or Focus.")]
    [InlineData(TaskCallStatus.Failed, null, false, "Couldn't add task.")]
    public void TaskCreateRules_ToastFor_maps_every_outcome(
        TaskCallStatus status, string? result, bool linkedToView, string expected)
    {
        var call = new TaskCallResult(status, result);
        Assert.Equal(expected, TaskCreateRules.ToastFor(call, linkedToView));
    }

    [Fact]
    public void TaskCreateRules_Views_never_reads_urls_or_file_paths()
    {
        var viewsCode = SourceText.Read(Path.Combine("Tasks", "TaskCreateRules.Views.cs"));
        Assert.Contains("WindowTab w =>", viewsCode);
        Assert.Contains("WebTab web =>", viewsCode);
        Assert.Contains("ClosedTab c =>", viewsCode);
        Assert.Contains("FromMail(OutlookMail mail)", viewsCode);
        Assert.DoesNotContain(".Url", viewsCode);
        Assert.DoesNotContain(".Path", viewsCode);
        Assert.DoesNotContain("FilePath", viewsCode);
        Assert.DoesNotContain("ExePath", viewsCode);
    }

    [Fact]
    public void ViewWindow_EmailPanel_and_ViewManager_wire_step2c_make_this_a_task()
    {
        var tabMenuBody = SourceText.Body(SourceText.Read("ViewWindow.xaml.cs"), "void TabMenu(");
        Assert.Contains("tabs.Count == 1 && Settings.Current.AllowTaskOpenViews", tabMenuBody);
        Assert.Contains("Header = \"Make this a task\"", tabMenuBody);
        Assert.Contains("_views.CreateTaskFromViewAsync(ws, TaskCreateRules.FromTab(tab))", tabMenuBody);

        var viewWindowCode = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("Emails.MailMakeTaskRequested +=", viewWindowCode);
        Assert.Contains("CreateTaskFromViewAsync(_ws, TaskCreateRules.FromMail(", viewWindowCode);

        var emailPanelCode = SourceText.Read("EmailPanel.xaml.cs");
        Assert.Contains("public event Action<OutlookMail>? MailMakeTaskRequested;", emailPanelCode);
        var mailMenuBody = SourceText.Body(emailPanelCode, "void ShowMailMenu(");
        Assert.Contains("Settings.Current.AllowTaskOpenViews", mailMenuBody);
        Assert.Contains("Header = \"Make this a task\"", mailMenuBody);
        Assert.Contains("if (Workspace == ws) MailMakeTaskRequested?.Invoke(r.Mail)", mailMenuBody);
        var addMakeTask = mailMenuBody.IndexOf("menu.Items.Add(makeTask);", StringComparison.Ordinal);
        var addSep = mailMenuBody.IndexOf("menu.Items.Add(new Separator());", StringComparison.Ordinal);
        var addRemove = mailMenuBody.IndexOf("menu.Items.Add(remove);", StringComparison.Ordinal);
        Assert.True(addMakeTask > 0 && addSep > addMakeTask && addRemove > addSep,
            "Make this a task and a Separator should appear above Remove from view");

        var createBody = SourceText.Body(SourceText.Read("ViewManager.Tasks.cs"), "public async Task CreateTaskFromViewAsync(");
        Assert.Contains("if (Quitting || !Settings.Current.AllowTaskOpenViews) return;", createBody);
        Assert.Contains("TaskProtocol.CreateTask(draft.Title, draft.MailEntryId, draft.Source)", createBody);
        Assert.Contains("_taskClient.SendAsync(payload)", createBody);
        Assert.Contains("TaskLinks.Link(Views, ws, taskId)", createBody);
        Assert.Contains("Save();", createBody);
        Assert.Contains("ActiveTaskChanged?.Invoke();", createBody);
        Assert.Contains("TaskCreateRules.ToastFor(res, linked)", createBody);
        Assert.Contains("HostWindowOf(ws)", createBody);
        Assert.Contains("Tell(toast);", createBody);
    }
}
