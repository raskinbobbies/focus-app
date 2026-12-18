using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskReplyFilesTests
{
    const string IdLower = "0123456789abcdef0123456789abcdef";
    const string IdUpper = "0123456789ABCDEF0123456789ABCDEF";
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static string UniquePipe() => $"TaskApp.Focus.ReplyTest.{Guid.NewGuid():N}";

    static async Task<(string Received, TaskCallResult Result)> ExchangeOnceAsync(byte[] request, byte[] replyBytes)
    {
        var pipeName = UniquePipe();
        string? received = null;
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: TaskProtocol.MaxRequest + 2, outBufferSize: 512);
        var serverTask = Task.Run(async () =>
        {
            await using (server)
            {
                await server.WaitForConnectionAsync();
                var line = await TaskProtocol.ReadLineAsync(server, CancellationToken.None);
                received = line is { } mem ? Utf8.GetString(mem.Span) : "";
                await server.WriteAsync(replyBytes);
                await server.FlushAsync();
            }
        });

        var client = new TaskPipeClient(pipeName, connectTimeoutMs: 1_000, exchangeTimeoutMs: 2_000);
        var result = await client.SendAsync(request, exchangeTimeoutMs: TaskPipeClient.ReplyWithAttachmentsTimeoutMs);
        await serverTask;
        return (received!, result);
    }

    // ---- Protocol serialization & parsing ----

    [Fact]
    public void WriteReplyWithAttachmentsRequest_serializes_valid_payload_for_reply_and_reply_all()
    {
        var paths = new[] { @"C:\Docs\Q4_Forecast.xlsx", @"C:\Docs\Deck 2026.pptx" };
        var raw = TaskProtocol.WriteReplyWithAttachmentsRequest(IdUpper, replyAll: true, paths);

        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        Assert.Equal((byte)'\n', raw[^1]);
        Assert.True(raw.Length <= TaskProtocol.MaxRequest);

        using (var doc = JsonDocument.Parse(raw.AsMemory(0, raw.Length - 1)))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("v").GetInt32());
            Assert.Equal("reply-with-attachments", root.GetProperty("op").GetString());
            Assert.Equal(IdLower, root.GetProperty("task").GetString());
            Assert.True(root.GetProperty("replyAll").GetBoolean());
            var wirePaths = root.GetProperty("paths").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(paths, wirePaths);
        }

        var single = TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, replyAll: false, [@"C:\Docs\Memo.docx"]);
        using (var doc = JsonDocument.Parse(single.AsMemory(0, single.Length - 1)))
        {
            Assert.False(doc.RootElement.GetProperty("replyAll").GetBoolean());
            Assert.Equal([@"C:\Docs\Memo.docx"], doc.RootElement.GetProperty("paths").EnumerateArray().Select(e => e.GetString()!).ToArray());
        }

        // Non-ASCII filenames serialize directly as UTF-8 without 6x \uXXXX escaping bloat.
        var unicodePath = @"C:\Docs\会議\予算_2026.xlsx";
        var unicodeRaw = TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, replyAll: true, [unicodePath]);
        var unicodeText = Utf8.GetString(unicodeRaw);
        Assert.DoesNotContain(@"\u", unicodeText);
        Assert.Contains("会議", unicodeText);
        Assert.Contains("予算_2026.xlsx", unicodeText);
        using (var doc = JsonDocument.Parse(unicodeRaw.AsMemory(0, unicodeRaw.Length - 1)))
        {
            Assert.Equal([unicodePath], doc.RootElement.GetProperty("paths").EnumerateArray().Select(e => e.GetString()!).ToArray());
        }

        // Exactly 10 paths (MaxReplyFiles) succeeds.
        var ten = Enumerable.Range(1, TaskProtocol.MaxReplyFiles).Select(i => $@"C:\Docs\File{i}.xlsx").ToArray();
        Assert.Equal(10, TaskProtocol.MaxReplyFiles);
        var tenRaw = TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, true, ten);
        Assert.True(tenRaw.Length <= TaskProtocol.MaxRequest);
    }

    [Fact]
    public void WriteReplyWithAttachmentsRequest_rejects_invalid_task_counts_paths_and_oversized_payload()
    {
        Assert.Throws<ArgumentException>(() => TaskProtocol.WriteReplyWithAttachmentsRequest("not-a-guid", true, [@"C:\a.xlsx"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, true, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, true, null!));

        var eleven = Enumerable.Range(1, 11).Select(i => $@"C:\Docs\F{i}.xlsx").ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, true, eleven));

        var over1024 = @"C:\" + new string('a', TaskProtocol.MaxLocalPathLength - 2);
        Assert.Equal(TaskProtocol.MaxLocalPathLength + 1, over1024.Length);
        var exact1024 = @"C:\" + new string('a', TaskProtocol.MaxLocalPathLength - 3);
        Assert.Equal(TaskProtocol.MaxLocalPathLength, exact1024.Length);
        Assert.True(TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, true, [exact1024]).Length <= TaskProtocol.MaxRequest);

        foreach (var bad in new[]
        {
            "", "   ", "relative\\file.xlsx", "file.xlsx", "C:relative.xlsx",
            "https://contoso.sharepoint.com/a.xlsx", "http://contoso.com/a.xlsx",
            @"\\server\share\a.xlsx", @"//server/share/a.xlsx", @"\\?\C:\a.xlsx", @"\\.\C:\a.xlsx",
            "file://server/share/a.xlsx", "C:\\bad\npath.xlsx", "C:\\bad\0path.xlsx", over1024,
        })
            Assert.Throws<ArgumentException>(() => TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, true, [bad]));

        // 10 very long paths exceeding MaxRequest (4096 bytes) must throw ReplyPayloadTooLargeException.
        var hugePaths = Enumerable.Range(1, 10)
            .Select(i => @"C:\VeryLongFolder\" + new string((char)('a' + i), 450) + ".xlsx")
            .ToArray();
        Assert.Throws<TaskProtocol.ReplyPayloadTooLargeException>(() => TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, true, hugePaths));
    }

    [Fact]
    public void ReadReply_parses_attached_count_and_rejects_malformed_attached_fields()
    {
        Assert.Equal(new TaskReply(true, null, null, null, null, 2),
            TaskProtocol.ReadReply("""{"v":1,"ok":true,"attached":2}"""u8));
        Assert.Equal(new TaskReply(true, null, null, null, null, 0),
            TaskProtocol.ReadReply("""{"v":1,"ok":true,"attached":0}"""u8));
        Assert.Equal(new TaskReply(true, "ok", null, null, null, 3),
            TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","attached":3}"""u8));
        Assert.Equal(new TaskReply(true, "ok", null, null, null, null),
            TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","attached":null}"""u8));

        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"attached":null}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"attached":-1}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"attached":1.5}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"attached":"2"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"","attached":2}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"attached":2,"error":"no-mail"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":false,"error":"no-mail","attached":0}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":2,"ok":false,"error":"version","attached":0}"""u8));
    }

    [Fact]
    public async Task PipeClient_round_trips_reply_with_attachments_and_uses_18s_timeout_constant()
    {
        Assert.Equal(18_000, TaskPipeClient.ReplyWithAttachmentsTimeoutMs);

        var req = TaskProtocol.WriteReplyWithAttachmentsRequest(IdLower, replyAll: true, [@"C:\Docs\Q4.xlsx"]);
        var (received, ok) = await ExchangeOnceAsync(req, """{"v":1,"ok":true,"attached":1}"""u8.ToArray().Append((byte)'\n').ToArray());
        Assert.Contains("\"op\":\"reply-with-attachments\"", received);
        Assert.Equal(new TaskCallResult(TaskCallStatus.Ok, null, null, null, null, 1), ok);

        foreach (var err in new[] { "no-mail", "outlook-not-running", "mail-not-found", "not-found", "no-files", "unavailable" })
        {
            var (_, failed) = await ExchangeOnceAsync(req, Utf8.GetBytes($$"""{"v":1,"ok":false,"error":"{{err}}"}""" + "\n"));
            Assert.Equal(new TaskCallResult(TaskCallStatus.Failed, null, err), failed);
        }

        var (_, quitting) = await ExchangeOnceAsync(req, """{"v":1,"ok":false,"error":"quitting"}"""u8.ToArray().Append((byte)'\n').ToArray());
        Assert.Equal(new TaskCallResult(TaskCallStatus.NotRunning, null, "quitting"), quitting);
    }

    // ---- Error & success messaging ----

    [Fact]
    public void ErrorMessage_maps_every_wire_error_and_transport_status()
    {
        Assert.Null(TaskReplyFilesRules.ErrorMessage(new TaskCallResult(TaskCallStatus.Ok, Attached: 2)));

        var cases = new (TaskCallResult Result, string ExpectedSubstring)[]
        {
            (new(TaskCallStatus.Failed, Error: "no-mail"), "isn't linked to an email"),
            (new(TaskCallStatus.Failed, Error: "outlook-not-running"), "Open Outlook"),
            (new(TaskCallStatus.Failed, Error: "mail-not-found"), "find"),
            (new(TaskCallStatus.Failed, Error: "not-found"), "no longer in Task"),
            (new(TaskCallStatus.Failed, Error: "no-files"), "couldn't be found"),
            (new(TaskCallStatus.Failed, Error: "too-large"), "Too many or too-long file paths — pick fewer"),
            (new(TaskCallStatus.Failed, Error: "bad-request"), "Couldn't attach those files. Try refreshing and picking again."),
            (new(TaskCallStatus.Failed, Error: "unsupported"), "Update Task to use Reply with files."),
            (new(TaskCallStatus.Failed, Error: "disabled"), "Turn on Task integration in Settings to reply with files."),
            (new(TaskCallStatus.Failed, Error: "unavailable"), "Outlook"),
            (new(TaskCallStatus.Failed, Error: "quitting"), "closing"),
            (new(TaskCallStatus.Failed, Error: "something-unexpected"), "reply draft"),
            (new(TaskCallStatus.NotRunning), "Task isn't running"),
            (new(TaskCallStatus.NotRunning, Error: "quitting"), "closing"),
            (new(TaskCallStatus.NoAnswer), "didn't answer"),
            (new(TaskCallStatus.VersionMismatch, Error: "version"), "Update Task or Focus"),
        };

        foreach (var (res, expected) in cases)
        {
            var msg = TaskReplyFilesRules.ErrorMessage(res);
            Assert.False(string.IsNullOrWhiteSpace(msg));
            Assert.Contains(expected, msg!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SuccessToast_formats_reply_and_reply_all_singular_and_plural()
    {
        Assert.Equal("Opened Reply all draft with 2 files.", TaskReplyFilesRules.SuccessToast(true, 2));
        Assert.Equal("Opened Reply all draft with 1 file.", TaskReplyFilesRules.SuccessToast(true, 1));
        Assert.Equal("Opened Reply draft with 1 file.", TaskReplyFilesRules.SuccessToast(false, 1));
        Assert.Equal("Opened Reply draft with 3 files.", TaskReplyFilesRules.SuccessToast(false, 3));
        Assert.Equal("Opened Reply draft.", TaskReplyFilesRules.SuccessToast(false, 0));
    }

    // ---- File state classification ----

    [Fact]
    public void Classify_assigns_state_badge_attachability_and_default_checked_state()
    {
        var ready = TaskReplyFilesRules.Classify(@"C:\Docs\Q4_Forecast.xlsx", saved: true, @"C:\Docs\Q4_Forecast.xlsx");
        Assert.Equal(ReplyFileState.Ready, ready.State);
        Assert.Equal("Q4_Forecast.xlsx", ready.DisplayName);
        Assert.Null(ready.StatusNote);
        Assert.True(ready.CanAttach);
        Assert.True(ready.DefaultChecked);

        // saved == null with valid local path -> Unverified (checkable, NOT pre-checked).
        var unverified = TaskReplyFilesRules.Classify(@"C:\Docs\Q4.xlsx", saved: null, @"C:\Docs\Q4.xlsx");
        Assert.Equal(ReplyFileState.Unverified, unverified.State);
        Assert.Equal("Couldn't verify saved state", unverified.StatusNote);
        Assert.True(unverified.CanAttach);
        Assert.False(unverified.DefaultChecked);

        // comPath == null (COM busy) with cached FilePath -> Unverified (not pre-checked).
        var cachedFallback = TaskReplyFilesRules.Classify(comPath: null, saved: null, resolvedLocalPath: @"C:\Docs\Q4.xlsx", fallbackTitle: "Q4 - Excel", cachedFilePath: @"C:\Docs\Q4.xlsx");
        Assert.Equal(ReplyFileState.Unverified, cachedFallback.State);
        Assert.Equal("Couldn't verify saved state", cachedFallback.StatusNote);
        Assert.True(cachedFallback.CanAttach);
        Assert.False(cachedFallback.DefaultChecked);

        // Unsaved local file: checkable, pre-unchecked by default, clear Ctrl+S hint.
        var unsaved = TaskReplyFilesRules.Classify(@"C:\Docs\Q4_Forecast.xlsx", saved: false, @"C:\Docs\Q4_Forecast.xlsx");
        Assert.Equal(ReplyFileState.Unsaved, unsaved.State);
        Assert.Equal("Unsaved changes — press Ctrl+S first", unsaved.StatusNote);
        Assert.True(unsaved.CanAttach);
        Assert.False(unsaved.DefaultChecked);

        // Cloud-only: unmapped https URL -> checkbox disabled.
        var cloud = TaskReplyFilesRules.Classify("https://contoso.sharepoint.com/sites/Fin/Shared%20Documents/Board%20Deck.pptx", saved: true, resolvedLocalPath: null);
        Assert.Equal(ReplyFileState.CloudOnly, cloud.State);
        Assert.Equal("Board Deck.pptx", cloud.DisplayName);
        Assert.Equal("Cloud-only — download/save locally to attach", cloud.StatusNote);
        Assert.False(cloud.CanAttach);
        Assert.False(cloud.DefaultChecked);

        // Network/UNC/device/file:// paths -> NetworkFile (non-attachable).
        foreach (var netPath in new[] { @"\\server\share\Budget.xlsx", @"\\?\C:\Docs\Budget.xlsx", "file://server/share/Budget.xlsx" })
        {
            var net = TaskReplyFilesRules.Classify(netPath, saved: true, resolvedLocalPath: null);
            Assert.Equal(ReplyFileState.NetworkFile, net.State);
            Assert.Equal("Budget.xlsx", net.DisplayName);
            Assert.Equal("Network file — save locally to attach", net.StatusNote);
            Assert.False(net.CanAttach);
            Assert.False(net.DefaultChecked);
            Assert.Null(net.LocalPath);
        }

        // comPath == "" -> NeverSaved (even if cachedFilePath is non-empty).
        var neverSaved = TaskReplyFilesRules.Classify("", saved: false, resolvedLocalPath: null, fallbackTitle: "Book1 - Excel", cachedFilePath: @"C:\Old.xlsx");
        Assert.Equal(ReplyFileState.NeverSaved, neverSaved.State);
        Assert.Equal("Book1 - Excel", neverSaved.DisplayName);
        Assert.Equal("Not saved yet — save first", neverSaved.StatusNote);
        Assert.False(neverSaved.CanAttach);
        Assert.False(neverSaved.DefaultChecked);

        // comPath == null and no cachedFilePath -> Unreadable (COM busy / cell-edit mode).
        var unreadable = TaskReplyFilesRules.Classify(null, saved: null, resolvedLocalPath: null, fallbackTitle: "Book1 - Excel");
        Assert.Equal(ReplyFileState.Unreadable, unreadable.State);
        Assert.Equal("Book1 - Excel", unreadable.DisplayName);
        Assert.Equal("Couldn't read file — finish editing or retry", unreadable.StatusNote);
        Assert.False(unreadable.CanAttach);
        Assert.False(unreadable.DefaultChecked);

        var untitledUnreadable = TaskReplyFilesRules.Classify(null, saved: null, resolvedLocalPath: null);
        Assert.Equal(ReplyFileState.Unreadable, untitledUnreadable.State);
        Assert.Equal("Untitled document", untitledUnreadable.DisplayName);
    }

    [Fact]
    public void ShouldKeepPopoverOpen_preserves_popover_for_same_view_and_task_only()
    {
        var wsA = Guid.NewGuid();
        var wsB = Guid.NewGuid();

        Assert.True(TaskReplyFilesRules.ShouldKeepPopoverOpen(true, true, wsA, wsA, IdLower, IdUpper));
        Assert.False(TaskReplyFilesRules.ShouldKeepPopoverOpen(false, true, wsA, wsA, IdLower, IdLower));
        Assert.False(TaskReplyFilesRules.ShouldKeepPopoverOpen(true, false, wsA, wsA, IdLower, IdLower));
        Assert.False(TaskReplyFilesRules.ShouldKeepPopoverOpen(true, true, wsA, wsB, IdLower, IdLower));
        Assert.False(TaskReplyFilesRules.ShouldKeepPopoverOpen(true, true, wsA, wsA, IdLower, "ffffffffffffffffffffffffffffffff"));
        Assert.False(TaskReplyFilesRules.ShouldKeepPopoverOpen(true, true, null, wsA, IdLower, IdLower));
        Assert.False(TaskReplyFilesRules.ShouldKeepPopoverOpen(true, true, wsA, wsA, null, IdLower));
    }

    [Fact]
    public void ParseOfficeSavedFlag_handles_bool_and_powerpoint_msotristate()
    {
        Assert.Equal(true, TaskReplyFilesRules.ParseOfficeSavedFlag(true));
        Assert.Equal(false, TaskReplyFilesRules.ParseOfficeSavedFlag(false));
        Assert.Equal(true, TaskReplyFilesRules.ParseOfficeSavedFlag(-1));  // msoTrue
        Assert.Equal(false, TaskReplyFilesRules.ParseOfficeSavedFlag(0));  // msoFalse
        Assert.Equal(true, TaskReplyFilesRules.ParseOfficeSavedFlag((short)-1));
        Assert.Equal(false, TaskReplyFilesRules.ParseOfficeSavedFlag((short)0));
        Assert.Null(TaskReplyFilesRules.ParseOfficeSavedFlag(null));
        Assert.Null(TaskReplyFilesRules.ParseOfficeSavedFlag("true"));
    }

    [Fact]
    public void PrepareList_deduplicates_local_paths_prefers_unsaved_and_caps_default_checked_at_10()
    {
        var ready = TaskReplyFilesRules.Classify(@"C:\Docs\Budget.xlsx", true, @"C:\Docs\Budget.xlsx");
        var unverifiedSame = TaskReplyFilesRules.Classify(@"c:\docs\budget.xlsx", null, @"c:\docs\budget.xlsx");
        var unsavedSame = TaskReplyFilesRules.Classify(@"c:\docs\budget.xlsx", false, @"c:\docs\budget.xlsx");

        var dedupedUnverified = TaskReplyFilesRules.PrepareList([ready, unverifiedSame]);
        Assert.Single(dedupedUnverified);
        Assert.Equal(ReplyFileState.Unverified, dedupedUnverified[0].State);
        Assert.False(dedupedUnverified[0].DefaultChecked);

        var deduped = TaskReplyFilesRules.PrepareList([ready, unverifiedSame, unsavedSame]);
        Assert.Single(deduped);
        Assert.Equal(ReplyFileState.Unsaved, deduped[0].State);
        Assert.False(deduped[0].DefaultChecked);

        var twelve = Enumerable.Range(1, 12)
            .Select(i => TaskReplyFilesRules.Classify($@"C:\Docs\F{i}.xlsx", true, $@"C:\Docs\F{i}.xlsx"))
            .ToList();
        var prepared = TaskReplyFilesRules.PrepareList(twelve);
        Assert.Equal(12, prepared.Count);
        Assert.Equal(10, prepared.Count(x => x.DefaultChecked));
        Assert.All(prepared.Take(10), x => Assert.True(x.DefaultChecked));
        Assert.All(prepared.Skip(10), x => Assert.False(x.DefaultChecked));
    }

    // ---- Structural wiring & safety invariants ----

    [Fact]
    public void ViewWindow_and_ViewManager_wire_reply_with_files_safely()
    {
        var doc = XDocument.Parse(SourceText.Read("ViewWindow.xaml"));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var actions = doc.Descendants(p + "StackPanel").Single(e => (string?)e.Attribute(x + "Name") == "TaskActionsPanel");
        var replyBtn = actions.Elements(p + "Button").Single(e => (string?)e.Attribute(x + "Name") == "TaskReplyFilesButton");
        Assert.Equal("24", (string?)replyBtn.Attribute("Height"));
        Assert.Equal("7,0", (string?)replyBtn.Attribute("Padding"));
        Assert.Equal("12", (string?)replyBtn.Attribute("FontSize"));
        Assert.Equal("0,0,4,0", (string?)replyBtn.Attribute("Margin"));
        Assert.Equal("Reply to this task's email with open files…", (string?)replyBtn.Attribute("ToolTip"));
        Assert.Equal("Reply with files", (string?)replyBtn.Attribute(XName.Get("AutomationProperties.Name")));
        Assert.Contains(replyBtn.Descendants(p + "TextBlock"), t => (string?)t.Attribute("Text") == "\uE723");
        Assert.Contains(replyBtn.Descendants(p + "TextBlock"), t => (string?)t.Attribute("Text") == "Reply");

        var vmTasks = SourceText.Read("ViewManager.Tasks.cs");
        var scan = SourceText.Body(vmTasks, "public async Task<IReadOnlyList<ReplyFileItem>> ScanReplyFilesAsync(");
        Assert.Contains("ws.Tabs.OfType<WindowTab>()", scan);
        Assert.Contains("!tab.Released", scan);
        Assert.Contains("!tab.GivenBack", scan);
        Assert.Contains("!tab.Saved.ViaHelper", scan);
        Assert.Contains("OfficeDocs.SupportsReplyFiles(tab.Process)", scan);
        Assert.Contains("!HandsOff.Pid(tab.Saved.Pid)", scan);
        Assert.Contains("OneDrivePathMapper.IsLocalHydratedFile", scan);
        Assert.Contains("TaskReplyFilesRules.Classify(comPath, saved, localPath, c.Title, c.FilePath)", scan);

        var reply = SourceText.Body(vmTasks, "public async Task<TaskCallResult> ReplyWithFilesAsync(");
        Assert.Contains("TaskProtocol.WriteReplyWithAttachmentsRequest(", reply);
        Assert.Contains("TaskPipeClient.ReplyWithAttachmentsTimeoutMs", reply);
        Assert.Contains("Native.AllowSetForegroundWindow(Native.ASFW_ANY)", reply);
        Assert.Contains("\"disabled\"", reply);
        Assert.Contains("\"too-large\"", reply);
        Assert.Contains("\"bad-request\"", reply);

        var office = SourceText.Read("OfficeDocs.cs");
        Assert.Contains("public static bool IsPowerPoint(string process)", office);
        Assert.Contains("public static bool SupportsReplyFiles(string process)", office);
        Assert.Contains("public static async Task<(bool? Saved, string? Path)> SavedForReplyAsync(", office);
        Assert.Contains("public static bool Handles(string process) => IsExcel(process) || IsWord(process);", office);
        var pptRot = SourceText.Body(office, "static (bool? Saved, string? Path)? ReadPowerPointSavedViaRot(");
        Assert.Contains("GetActiveObject(", pptRot);
        Assert.DoesNotContain("Activator.CreateInstance", pptRot);
        Assert.Contains("ReleaseCom(ref presObj)", pptRot);
        Assert.Contains("ReleaseCom(ref winObj)", pptRot);
        Assert.Contains("ReleaseCom(ref windowsObj)", pptRot);
        Assert.Contains("ReleaseCom(ref appObj)", pptRot);

        var popover = SourceText.Read(Path.Combine("Tasks", "TaskReplyFilesPopover.cs"));
        Assert.Contains("Theme.Track(this);", popover);
        Assert.Contains("No open Excel, Word, or PowerPoint files in this view.", popover);
        Assert.Contains("Checking open files…", popover);
        Assert.Contains("UpdateTaskTitle(", popover);

        var taskBar = SourceText.Read("ViewWindow.TaskBar.cs");
        var refresh = SourceText.Body(taskBar, "void RefreshTaskBar()");
        Assert.Contains("TaskReplyFilesRules.ShouldKeepPopoverOpen(", refresh);
    }
}
