using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

/// Focus Step 3: Local AI view naming over TaskApp.Focus.v1.<SessionId>.
public class TaskStep3Tests
{
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static string UniquePipe() => $"TaskApp.Focus.Test.{Guid.NewGuid():N}";

    static Task StartOneShotServerAsync(string pipeName, Func<NamedPipeServerStream, Task> serve)
    {
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: TaskProtocol.MaxRequest + 2, outBufferSize: 512);
        return Task.Run(async () => { await using (server) { await server.WaitForConnectionAsync(); await serve(server); } });
    }

    // ---- Protocol: SuggestViewName & ReadReply("name") ----

    [Fact]
    public void SuggestViewName_serializes_manual_and_auto_utf8_no_bom_newline_terminated()
    {
        var titles = "Q3 Forecast.xlsx\nVendor Quotes.docx\nRe: Q3 vendor quotes approved";

        var manual = TaskProtocol.SuggestViewName(titles);
        Assert.False(manual.Length >= 3 && manual[0] == 0xEF && manual[1] == 0xBB && manual[2] == 0xBF);
        Assert.Equal((byte)'\n', manual[^1]);
        using (var doc = JsonDocument.Parse(manual.AsMemory(0, manual.Length - 1)))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());
            Assert.Equal("suggest-view-name", doc.RootElement.GetProperty("op").GetString());
            Assert.Equal(titles, doc.RootElement.GetProperty("titles").GetString());
            Assert.False(doc.RootElement.TryGetProperty("auto", out _));
        }

        var auto = TaskProtocol.SuggestViewName(titles, auto: true);
        Assert.Equal((byte)'\n', auto[^1]);
        using (var doc = JsonDocument.Parse(auto.AsMemory(0, auto.Length - 1)))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());
            Assert.Equal("suggest-view-name", doc.RootElement.GetProperty("op").GetString());
            Assert.Equal(titles, doc.RootElement.GetProperty("titles").GetString());
            Assert.True(doc.RootElement.GetProperty("auto").GetBoolean());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\t")]
    public void SuggestViewName_throws_on_blank_titles(string blank)
    {
        Assert.Throws<ArgumentException>(() => TaskProtocol.SuggestViewName(blank));
    }

    [Fact]
    public void SuggestViewName_caps_titles_at_600_text_elements_and_MaxRequest_bytes()
    {
        var longTitles = new string('a', 599) + "🚀" + "extra";
        var raw = TaskProtocol.SuggestViewName(longTitles);
        Assert.True(raw.Length <= TaskProtocol.MaxRequest);
        using (var doc = JsonDocument.Parse(raw.AsMemory(0, raw.Length - 1)))
        {
            var wireTitles = doc.RootElement.GetProperty("titles").GetString()!;
            Assert.Equal(TaskProtocol.MaxTitles, new StringInfo(wireTitles).LengthInTextElements);
            Assert.Equal(new string('a', 599) + "🚀", wireTitles);
        }

        // 600 ZWJ emojis expand heavily under JSON \uXXXX escaping; payload must stay <= MaxRequest without splitting graphemes.
        var emojis = string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 600));
        var rawEmoji = TaskProtocol.SuggestViewName(emojis, auto: true);
        Assert.Equal((byte)'\n', rawEmoji[^1]);
        Assert.True(rawEmoji.Length <= TaskProtocol.MaxRequest);
        using (var doc = JsonDocument.Parse(rawEmoji.AsMemory(0, rawEmoji.Length - 1)))
        {
            var wireTitles = doc.RootElement.GetProperty("titles").GetString()!;
            Assert.True(wireTitles.Length > 0);
            var en = StringInfo.GetTextElementEnumerator(wireTitles);
            while (en.MoveNext())
                Assert.Equal("👨‍👩‍👧‍👦", en.GetTextElement());
        }
    }

    [Fact]
    public void ReadReply_accepts_and_sanitizes_name_on_ok_and_rejects_name_on_error()
    {
        var ok = TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","name":"Q3 Budget"}"""u8);
        Assert.Equal(new TaskReply(true, "ok", null, null, "Q3 Budget"), ok);

        var cleaned = TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","name":"  \"Q3 Budget\"\r\n\u202E  "}"""u8);
        Assert.Equal(new TaskReply(true, "ok", null, null, "Q3 Budget"), cleaned);

        var longName = string.Concat(Enumerable.Repeat("b", 55));
        var capped = TaskProtocol.ReadReply(Utf8.GetBytes($$"""{"v":1,"ok":true,"result":"ok","name":"{{longName}}"}"""));
        Assert.NotNull(capped);
        Assert.Equal(TaskProtocol.MaxSuggestedName, new StringInfo(capped!.Name!).LengthInTextElements);

        var nullName = TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","name":null}"""u8);
        Assert.Equal(new TaskReply(true, "ok", null, null, null), nullName);

        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":false,"error":"busy","name":"Q3 Budget"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":false,"error":"model-unavailable","name":"   "}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":2,"ok":false,"error":"version","name":"Q3 Budget"}"""u8));
        Assert.Equal(new TaskReply(false, null, "model-unavailable"),
            TaskProtocol.ReadReply("""{"v":1,"ok":false,"error":"model-unavailable"}"""u8));
        Assert.Equal("model-unavailable", TaskProtocol.Name(TaskError.ModelUnavailable));
    }

    // ---- TaskViewNamingRules ----

    [Theory]
    [InlineData("View 1", true)]
    [InlineData("View 2", true)]
    [InlineData("View 12", true)]
    [InlineData("New view", true)]
    [InlineData("new view", true)]
    [InlineData("Q3 Budget", false)]
    [InlineData("View", false)]
    [InlineData("View ", false)]
    [InlineData("View 0", false)]
    [InlineData("View 01", false)]
    [InlineData("View -1", false)]
    [InlineData("View 2 Budget", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsGenericViewName_matches_default_names_only(string? name, bool expected)
    {
        Assert.Equal(expected, TaskViewNamingRules.IsGenericViewName(name));
    }

    [Fact]
    public void CollectTitles_scrubs_urls_drops_fillers_dedups_and_caps_count_and_length()
    {
        Assert.Null(TaskViewNamingRules.CollectTitles(null));
        Assert.Null(TaskViewNamingRules.CollectTitles(Array.Empty<string?>()));
        Assert.Null(TaskViewNamingRules.CollectTitles([
            null, "", "   ", "New tab", "new tab", "Web page", "Task",
            "https://internal.corp/secret?token=abc", "http://localhost:8080/private"
        ]));

        var collected = TaskViewNamingRules.CollectTitles([
            "Q3 Forecast.xlsx",
            "q3 forecast.xlsx",
            "New tab",
            "https://example.com/secret",
            "Vendor Quotes.docx",
            "Web page",
            "Task",
            "Re: Q3 vendor quotes approved",
        ]);
        Assert.Equal("Q3 Forecast.xlsx\nVendor Quotes.docx\nRe: Q3 vendor quotes approved", collected);

        var many = Enumerable.Range(1, 12).Select(i => $"Document {i}");
        var cappedCount = TaskViewNamingRules.CollectTitles(many)!;
        Assert.Equal(8, cappedCount.Split('\n').Length);
        Assert.DoesNotContain("Document 9", cappedCount);

        var longLines = Enumerable.Range(1, 8).Select(i => $"{i}-" + new string('x', 95));
        var cappedLength = TaskViewNamingRules.CollectTitles(longLines)!;
        Assert.Equal(TaskProtocol.MaxTitles, new StringInfo(cappedLength).LengthInTextElements);
    }

    [Fact]
    public void CleanSuggestedName_strips_quotes_controls_bidi_and_caps_at_40_graphemes()
    {
        Assert.Null(TaskViewNamingRules.CleanSuggestedName(null));
        Assert.Null(TaskViewNamingRules.CleanSuggestedName(""));
        Assert.Null(TaskViewNamingRules.CleanSuggestedName("  \"\"  \r\n\u202E  "));
        Assert.Equal("Q3 Budget", TaskViewNamingRules.CleanSuggestedName("  \"Q3 Budget\"  "));
        Assert.Equal("Q3 Budget", TaskViewNamingRules.CleanSuggestedName("“Q3 Budget”"));
        Assert.Equal("Sarah's Budget", TaskViewNamingRules.CleanSuggestedName("'Sarah's Budget'"));
        Assert.Equal("Q3 Budget", TaskViewNamingRules.CleanSuggestedName("Q3\r\n \u202EBudget\u2069"));

        var cut = TaskViewNamingRules.CleanSuggestedName(new string('a', 39) + "😀" + "extra")!;
        Assert.Equal(new string('a', 39) + "😀", cut);
        Assert.Equal(TaskProtocol.MaxSuggestedName, new StringInfo(cut).LengthInTextElements);
    }

    [Theory]
    [InlineData(TaskCallStatus.NotRunning, null, "Task isn't running.")]
    [InlineData(TaskCallStatus.NoAnswer, null, "Task didn't answer.")]
    [InlineData(TaskCallStatus.VersionMismatch, "version", "Update Task or Focus.")]
    [InlineData(TaskCallStatus.Failed, "model-unavailable", "Download the local AI model in Task Settings first.")]
    [InlineData(TaskCallStatus.Failed, "busy", "Task's local AI is busy right now.")]
    [InlineData(TaskCallStatus.Failed, "bad-request", "Couldn't suggest a view name.")]
    [InlineData(TaskCallStatus.Failed, "unsupported", "Couldn't suggest a view name.")]
    [InlineData(TaskCallStatus.Ok, null, null)]
    public void ToastForError_maps_every_outcome(TaskCallStatus status, string? error, string? expected)
    {
        Assert.Equal(expected, TaskViewNamingRules.ToastForError(new TaskCallResult(status, null, error)));
    }

    // ---- In-process TaskPipeClient round-trip & custom timeout ----

    [Fact]
    public async Task TaskPipeClient_round_trips_suggest_view_name_and_honors_custom_exchangeTimeoutMs()
    {
        var pipe = UniquePipe();
        string? received = null;
        var srv = StartOneShotServerAsync(pipe, async s =>
        {
            var line = await TaskProtocol.ReadLineAsync(s, CancellationToken.None);
            received = line is { } mem ? Utf8.GetString(mem.Span) : null;
            await Task.Delay(250);
            var reply = Utf8.GetBytes("""{"v":1,"ok":true,"result":"ok","name":"\"Q3 Budget\""}""" + "\n");
            await s.WriteAsync(reply);
            await s.FlushAsync();
        });

        // Default exchange timeout (100 ms) is shorter than the server's 250 ms delay,
        // but passing a 2000 ms per-call override lets the slow AI reply succeed.
        var client = new TaskPipeClient(pipe, connectTimeoutMs: 500, exchangeTimeoutMs: 100);
        var res = await client.SendAsync(TaskProtocol.SuggestViewName("Q3 Forecast.xlsx\nVendor Quotes.docx"),
            exchangeTimeoutMs: 2_000);
        await srv.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("""{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx\nVendor Quotes.docx"}""", received);
        Assert.Equal(new TaskCallResult(TaskCallStatus.Ok, "ok", null, null, "Q3 Budget"), res);

        // And a model-unavailable reply maps to TaskCallStatus.Failed with Error == "model-unavailable".
        var pipeErr = UniquePipe();
        var srvErr = StartOneShotServerAsync(pipeErr, async s =>
        {
            await TaskProtocol.ReadLineAsync(s, CancellationToken.None);
            await s.WriteAsync(TaskProtocol.Failed(TaskError.ModelUnavailable));
            await s.FlushAsync();
        });
        var errRes = await new TaskPipeClient(pipeErr, connectTimeoutMs: 500, exchangeTimeoutMs: 2_000)
            .SendAsync(TaskProtocol.SuggestViewName("Q3 Forecast.xlsx"), exchangeTimeoutMs: TaskPipeClient.SuggestNameTimeoutMs);
        await srvErr.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new TaskCallResult(TaskCallStatus.Failed, null, "model-unavailable"), errRes);
    }

    // ---- Source / privacy / wiring checks ----

    [Fact]
    public void TaskViewNamingRules_Views_never_reads_urls_or_file_paths()
    {
        var viewsCode = SourceText.Read(Path.Combine("Tasks", "TaskViewNamingRules.Views.cs"));
        Assert.Contains("WebTab web => TaskCreateRules.FromWeb(web.Title)", viewsCode);
        Assert.Contains("WindowTab w => TaskProtocol.CleanTitle(w.Title)", viewsCode);
        Assert.Contains("ClosedTab c => TaskProtocol.CleanTitle(c.Title)", viewsCode);
        Assert.DoesNotContain(".Url", viewsCode);
        Assert.DoesNotContain(".Path", viewsCode);
        Assert.DoesNotContain("FilePath", viewsCode);
        Assert.DoesNotContain("ExePath", viewsCode);
    }

    [Fact]
    public void ViewWindow_and_ViewManager_wire_step3_suggest_view_name()
    {
        var optionsBody = SourceText.Body(SourceText.Read("ViewWindow.xaml.cs"), "void AddViewOptions(");
        Assert.Contains("Settings.Current.AllowTaskOpenViews && ws.Tabs.Count > 0", optionsBody);
        Assert.Contains("Header = \"Suggest name\"", optionsBody);
        Assert.Contains("ToolTip = \"Suggest a short name from this view's tabs using Task's local AI\"", optionsBody);
        Assert.Contains("ToolTip = \"Unlink tasks from this view (does not delete them in Task)\"", optionsBody);
        Assert.Contains("_views.SuggestViewNameAsync(ws, auto: false)", optionsBody);
        var renameIdx = optionsBody.IndexOf("Header = \"Rename\"", StringComparison.Ordinal);
        var suggestIdx = optionsBody.IndexOf("Header = \"Suggest name\"", StringComparison.Ordinal);
        var colourIdx = optionsBody.IndexOf("Header = \"Colour\"", StringComparison.Ordinal);
        Assert.True(renameIdx >= 0 && suggestIdx > renameIdx && colourIdx > suggestIdx,
            "Suggest name should appear right below Rename and before Colour.");

        var suggestBody = SourceText.Body(SourceText.Read("ViewManager.Tasks.cs"), "public async Task SuggestViewNameAsync(");
        Assert.Contains("if (Quitting || !Settings.Current.AllowTaskOpenViews || !Views.Contains(ws)) return;", suggestBody);
        Assert.Contains("TaskViewNamingRules.IsGenericViewName(ws.Name)", suggestBody);
        Assert.Contains("_hotkeys?.IsQuietInFront() == true", suggestBody);
        Assert.Contains("_autoNamedViews", suggestBody);
        Assert.Contains("var originalName = ws.Name;", suggestBody);
        Assert.Contains("exchangeTimeoutMs: TaskPipeClient.SuggestNameTimeoutMs", suggestBody);
        Assert.Contains("if (ws.Name != originalName) return;", suggestBody);
        Assert.Contains("if (suggested == originalName) return;", suggestBody);
        Assert.Contains("if (Quitting || !Views.Contains(ws) || ws.Name != suggested) return;", suggestBody);
        Assert.Contains("_hotkeys?.IsQuietInFront() != true && HostWindowOf(ws)", suggestBody);
        Assert.Contains("Renamed view to “{suggested}”.", suggestBody);
        Assert.Contains("Renamed to “{suggested}”.", suggestBody);
        Assert.Contains("TaskViewNamingRules.ToastForError(res)", suggestBody);
    }
}
