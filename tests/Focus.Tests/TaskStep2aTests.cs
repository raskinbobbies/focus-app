using System.Globalization;
using System.IO.Pipes;
using System.Text;
using FocusApp;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskStep2aTests
{
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    const string IdLower = "0123456789abcdef0123456789abcdef";
    const string IdUpper = "0123456789ABCDEF0123456789ABCDEF";
    const string OtherId = "fedcba9876543210fedcba9876543210";

    static string UniquePipe() => $"TaskApp.Focus.Test.{Guid.NewGuid():N}";
    static (TaskIncomingRequest? Request, TaskError Error) ReadIncoming(string json) => TaskProtocol.ReadIncoming(Utf8.GetBytes(json));

    static string DecodeLine(byte[] bytes)
    {
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal((byte)'\n', bytes[^1]);
        return Utf8.GetString(bytes);
    }

    static Task StartOneShotServerAsync(string pipeName, Func<NamedPipeServerStream, Task> serve)
    {
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: TaskProtocol.MaxRequest + 2, outBufferSize: 512);
        return Task.Run(async () => { await using (server) { await server.WaitForConnectionAsync(); await serve(server); } });
    }

    static async Task<(string? Received, TaskCallResult Result)> ExchangeOnceAsync(byte[] request, byte[] reply)
    {
        var pipe = UniquePipe();
        string? received = null;
        var srv = StartOneShotServerAsync(pipe, async s =>
        {
            var line = await TaskProtocol.ReadLineAsync(s, CancellationToken.None);
            received = line is { } mem ? Utf8.GetString(mem.Span) : null;
            await s.WriteAsync(reply);
            await s.FlushAsync();
        });
        var res = await new TaskPipeClient(pipe).SendAsync(request);
        await srv.WaitAsync(TimeSpan.FromSeconds(3));
        return (received, res);
    }

    [Fact]
    public void TaskPipeName_and_step2_replies_match_wire_format()
    {
        Assert.Equal("TaskApp.Focus.v1.42", TaskProtocol.TaskPipeName(42));
        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"ok\"}\n", DecodeLine(TaskProtocol.Ok()));
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"unsupported\"}\n", DecodeLine(TaskProtocol.Failed(TaskError.Unsupported)));
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"not-found\"}\n", DecodeLine(TaskProtocol.Failed(TaskError.NotFound)));
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"already-done\"}\n", DecodeLine(TaskProtocol.Failed(TaskError.AlreadyDone)));
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"bad-request\"}\n", DecodeLine(TaskProtocol.Failed(TaskError.BadRequest)));
    }

    [Fact]
    public void Reads_valid_task_state_running_ended_and_idle()
    {
        var ends = new DateTimeOffset(2026, 12, 15, 12, 30, 0, TimeSpan.Zero);
        Assert.Equal((new TaskStateRequest(ActiveTaskMode.Running, IdLower, "Send Sarah the Q3 numbers", ends, "Confirm marketing spend"), TaskError.None),
            ReadIncoming($$"""{"v":1,"op":"task-state","state":"running","task":"{{IdUpper}}","title":"Send Sarah the Q3 numbers","endsAt":"2026-12-15T12:30:00Z","nextStep":"Confirm marketing spend"}"""));
        var endsFrac = new DateTimeOffset(2026, 12, 15, 12, 30, 0, 500, TimeSpan.Zero);
        Assert.Equal((new TaskStateRequest(ActiveTaskMode.Running, IdLower, "Frac Z", endsFrac, null), TaskError.None),
            ReadIncoming($$"""{"v":1,"op":"task-state","state":"running","task":"{{IdLower}}","title":"Frac Z","endsAt":"2026-12-15T12:30:00.5Z"}"""));
        Assert.Equal((new TaskStateRequest(ActiveTaskMode.Running, IdLower, "Zero offset", ends, null), TaskError.None),
            ReadIncoming($$"""{"v":1,"op":"task-state","state":"running","task":"{{IdLower}}","title":"Zero offset","endsAt":"2026-12-15T12:30:00+00:00"}"""));
        Assert.Equal((new TaskStateRequest(ActiveTaskMode.Running, IdLower, "Frac offset", endsFrac, null), TaskError.None),
            ReadIncoming($$"""{"v":1,"op":"task-state","state":"running","task":"{{IdLower}}","title":"Frac offset","endsAt":"2026-12-15T12:30:00.500+00:00"}"""));
        Assert.Equal((new TaskStateRequest(ActiveTaskMode.Ended, IdLower, "Send Sarah", null, null), TaskError.None),
            ReadIncoming($$"""{"v":1,"op":"task-state","state":"ended","task":"{{IdLower}}","title":"Send Sarah","nextStep":null}"""));
        Assert.Equal((new TaskStateRequest(ActiveTaskMode.Idle, IdLower, null, null, null), TaskError.None),
            ReadIncoming($$"""{"v":1,"op":"task-state","state":"idle","task":"{{IdLower}}"}"""));
    }

    [Fact]
    public void CleanNote_strips_controls_bidi_newlines_and_caps_at_200_graphemes()
    {
        Assert.Null(TaskProtocol.CleanNote(null));
        Assert.Null(TaskProtocol.CleanNote(""));
        Assert.Null(TaskProtocol.CleanNote(" \r\n\t\u202E\u2066 "));
        Assert.Equal("Line 1 Line 2", TaskProtocol.CleanNote("  Line 1\r\n\t\0\u001F \u202ELine 2\u2069  "));
        var cut = TaskProtocol.CleanNote(new string('a', 199) + "😀" + "e\u0301")!;
        Assert.Equal(new string('a', 199) + "😀", cut);
        Assert.Equal(TaskProtocol.MaxNote, new StringInfo(cut).LengthInTextElements);
        var families = TaskProtocol.CleanNote(string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 205)))!;
        Assert.Equal(TaskProtocol.MaxNote, new StringInfo(families).LengthInTextElements);
    }

    [Theory]
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi"}""")] // missing endsAt
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":null}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"not-a-date"}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"2026-12-15T12:30:00"}""")] // offset-less
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"2026-12-15T12:30:00+02:00"}""")] // non-UTC
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"12/15/2026 12:30:00"}""")] // non-ISO
    [InlineData("""{"v":1,"op":"task-state","state":"ended","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"2026-12-15T12:30:00Z"}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"idle","task":"0123456789abcdef0123456789abcdef","endsAt":"2026-12-15T12:30:00Z"}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","endsAt":"2026-12-15T12:30:00Z"}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"ended","task":"0123456789abcdef0123456789abcdef","title":null}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"paused","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"2026-12-15T12:30:00Z"}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"bad","title":"Hi","endsAt":"2026-12-15T12:30:00Z"}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"2026-12-15T12:30:00Z","extra":1}""")]
    [InlineData("""{"v":1,"op":"task-state","state":"running","state":"running","task":"0123456789abcdef0123456789abcdef","title":"Hi","endsAt":"2026-12-15T12:30:00Z"}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"Hi","nextStep":"nope"}""")]
    public void Rejects_malformed_task_state_and_extra_fields_on_open_task(string json) =>
        Assert.Equal(default, ReadIncoming(json));

    [Theory]
    [InlineData("""{"v":1,"op":"future-op","value":"x"}""")]
    [InlineData("""{"v":1,"op":"unknown-op"}""")]
    public void Unknown_v1_op_returns_Unsupported(string json) =>
        Assert.Equal((null, TaskError.Unsupported), ReadIncoming(json));

    [Fact]
    public void Serializes_outbound_requests_and_validates_inputs()
    {
        Assert.Equal($$"""{"v":1,"op":"complete-task","task":"{{IdLower}}"}""" + "\n", DecodeLine(TaskProtocol.CompleteTask(IdUpper)));
        Assert.Equal($$"""{"v":1,"op":"keep-going","task":"{{IdLower}}"}""" + "\n", DecodeLine(TaskProtocol.KeepGoing(IdUpper)));
        foreach (var preset in new[] { "15m", "1h", "later-today", "tomorrow" })
            Assert.Equal($$"""{"v":1,"op":"snooze-task","task":"{{IdLower}}","preset":"{{preset}}"}""" + "\n",
                DecodeLine(TaskProtocol.SnoozeTask(IdUpper, preset)));
        Assert.Throws<ArgumentException>(() => TaskProtocol.CompleteTask("short"));
        Assert.Throws<ArgumentException>(() => TaskProtocol.KeepGoing("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskProtocol.SnoozeTask(IdLower, "2h"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskProtocol.SnoozeTask(IdLower, "15M"));
    }

    [Fact]
    public void Parses_valid_replies_and_rejects_malformed_replies()
    {
        Assert.Equal(new TaskReply(true, "ok"), TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok"}"""u8));
        Assert.Equal(new TaskReply(true, "created", null, IdLower),
            TaskProtocol.ReadReply(Utf8.GetBytes($$"""{"v":1,"ok":true,"result":"created","task":"{{IdUpper}}"}""")));
        Assert.Equal(new TaskReply(false, null, "already-done"), TaskProtocol.ReadReply("""{"v":1,"ok":false,"error":"already-done"}"""u8));
        Assert.Equal(new TaskReply(false, null, "version"), TaskProtocol.ReadReply("""{"v":2,"ok":false,"error":"version"}"""u8));

        Assert.Null(TaskProtocol.ReadReply("""{"v":2,"ok":true,"result":"ok"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":2,"ok":false,"error":"busy"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"result":"ok"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":""}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","error":"busy"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":false}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":false,"error":""}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":false,"error":"busy","result":"ok"}"""u8));
        Assert.Null(TaskProtocol.ReadReply(Utf8.GetBytes($$"""{"v":1,"ok":false,"error":"busy","task":"{{IdLower}}"}""")));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","extra":1}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","task":"not-hex"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"ok":true,"result":"ok"}"""u8));
        Assert.Null(TaskProtocol.ReadReply("""{"v":1,"ok":true,"result":"ok","nested":{"a":1}}"""u8));
        Assert.Null(TaskProtocol.ReadReply([0xEF, 0xBB, 0xBF, .. """{"v":1,"ok":true,"result":"ok"}"""u8]));
        Assert.Null(TaskProtocol.ReadReply(new byte[TaskProtocol.MaxRequest + 1]));
    }

    [Fact]
    public async Task Server_dispatches_task_state_and_replies_unsupported_for_unknown_op()
    {
        var pipe = UniquePipe();
        TaskIncomingRequest? seen = null;
        using var server = TaskPipeServer.Create((req, _, _) => { seen = req; return Task.FromResult<byte[]?>(TaskProtocol.Ok()); }, pipe);
        server.Start();

        var client = new TaskPipeClient(pipe, connectTimeoutMs: 1_000, exchangeTimeoutMs: 2_000);
        var res = await client.SendAsync(Utf8.GetBytes($$"""{"v":1,"op":"task-state","state":"running","task":"{{IdLower}}","title":"Write tests","endsAt":"2026-12-15T12:30:00Z"}""" + "\n"));
        Assert.Equal(new TaskCallResult(TaskCallStatus.Ok, "ok"), res);
        Assert.IsType<TaskStateRequest>(seen);

        seen = null;
        var unknown = await client.SendAsync(Utf8.GetBytes("""{"v":1,"op":"future-op","x":1}""" + "\n"));
        Assert.Equal(new TaskCallResult(TaskCallStatus.Failed, null, "unsupported"), unknown);
        Assert.Null(seen);
    }

    [Fact]
    public async Task Client_round_trips_Ok_NotRunning_NoAnswer_VersionMismatch_and_Failed()
    {
        var (received, ok) = await ExchangeOnceAsync(TaskProtocol.CompleteTask(IdLower),
            Utf8.GetBytes($$"""{"v":1,"ok":true,"result":"ok","task":"{{IdUpper}}"}""" + "\r\n"));
        Assert.Equal($$"""{"v":1,"op":"complete-task","task":"{{IdLower}}"}""", received);
        Assert.Equal(new TaskCallResult(TaskCallStatus.Ok, "ok", null, IdLower), ok);

        Assert.Equal(TaskCallStatus.NotRunning,
            (await new TaskPipeClient(UniquePipe(), connectTimeoutMs: 120, exchangeTimeoutMs: 1_000).SendAsync(TaskProtocol.KeepGoing(IdLower))).Status);
        Assert.Equal(new TaskCallResult(TaskCallStatus.NotRunning, null, "quitting"),
            (await ExchangeOnceAsync(TaskProtocol.KeepGoing(IdLower), TaskProtocol.Failed(TaskError.Quitting))).Result);
        Assert.Equal(TaskCallStatus.NoAnswer,
            (await ExchangeOnceAsync(TaskProtocol.CompleteTask(IdLower), "{not json\n"u8.ToArray())).Result.Status);
        Assert.Equal(new TaskCallResult(TaskCallStatus.VersionMismatch, null, "version"),
            (await ExchangeOnceAsync(TaskProtocol.CompleteTask(IdLower), TaskProtocol.Failed(TaskError.Version))).Result);
        Assert.Equal(new TaskCallResult(TaskCallStatus.VersionMismatch, null, "version"),
            (await ExchangeOnceAsync(TaskProtocol.CompleteTask(IdLower), """{"v":2,"ok":false,"error":"version"}"""u8.ToArray().Append((byte)'\n').ToArray())).Result);

        Assert.Equal(TaskCallStatus.NoAnswer, (await new TaskPipeClient(UniquePipe()).SendAsync(TaskProtocol.CompleteTask(IdLower), new CancellationToken(canceled: true))).Status);
        using var disposedCts = new CancellationTokenSource();
        var disposedToken = disposedCts.Token;
        disposedCts.Dispose();
        var disposedStatus = (await new TaskPipeClient(UniquePipe(), connectTimeoutMs: 50).SendAsync(TaskProtocol.CompleteTask(IdLower), disposedToken)).Status;
        Assert.Contains(disposedStatus, new[] { TaskCallStatus.NoAnswer, TaskCallStatus.NotRunning });

        foreach (var err in new[] { TaskError.AlreadyDone, TaskError.NotFound, TaskError.Unsupported })
            Assert.Equal(new TaskCallResult(TaskCallStatus.Failed, null, TaskProtocol.Name(err)),
                (await ExchangeOnceAsync(TaskProtocol.SnoozeTask(IdLower, "15m"), TaskProtocol.Failed(err))).Result);

        var pipeSlow = UniquePipe();
        using var release = new CancellationTokenSource();
        var srvSlow = StartOneShotServerAsync(pipeSlow, async s =>
        {
            await TaskProtocol.ReadLineAsync(s, CancellationToken.None);
            try { await Task.Delay(5_000, release.Token); } catch (OperationCanceledException) { }
        });
        Assert.Equal(TaskCallStatus.NoAnswer,
            (await new TaskPipeClient(pipeSlow, connectTimeoutMs: 500, exchangeTimeoutMs: 150).SendAsync(TaskProtocol.CompleteTask(IdLower))).Status);
        release.Cancel();
        await srvSlow.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void ActiveTaskState_and_Settings_label_behave_as_specified()
    {
        var ends = new DateTimeOffset(2026, 12, 15, 12, 30, 0, TimeSpan.Zero);
        var running = ActiveTaskState.Apply(null, new TaskStateRequest(ActiveTaskMode.Running, IdLower, "Draft memo", ends, "Check totals"));
        Assert.Equal(new ActiveTaskSnapshot(ActiveTaskMode.Running, IdLower, "Draft memo", ends, "Check totals"), running);
        Assert.Equal(running, ActiveTaskState.Apply(running, new TaskStateRequest(ActiveTaskMode.Idle, OtherId)));
        Assert.Null(ActiveTaskState.Apply(running, new TaskStateRequest(ActiveTaskMode.Idle, IdLower)));

        Assert.Equal(new ActiveTaskState.ActionOutcome(true, null), ActiveTaskState.Outcome(new(TaskCallStatus.Ok, "ok"), clearOnOk: true));
        Assert.Equal(new ActiveTaskState.ActionOutcome(false, null), ActiveTaskState.Outcome(new(TaskCallStatus.Ok, "ok"), clearOnOk: false));
        Assert.Equal(new ActiveTaskState.ActionOutcome(true, "Task isn't running."), ActiveTaskState.Outcome(new(TaskCallStatus.NotRunning), clearOnOk: false));
        Assert.Equal(new ActiveTaskState.ActionOutcome(false, "Task didn't answer."), ActiveTaskState.Outcome(new(TaskCallStatus.NoAnswer), clearOnOk: true));
        Assert.Equal(new ActiveTaskState.ActionOutcome(false, "Update Task or Focus."), ActiveTaskState.Outcome(new(TaskCallStatus.VersionMismatch, null, "version"), clearOnOk: true));
        Assert.Equal(new ActiveTaskState.ActionOutcome(true, null), ActiveTaskState.Outcome(new(TaskCallStatus.Failed, null, "already-done"), clearOnOk: true));
        Assert.Equal(new ActiveTaskState.ActionOutcome(false, null), ActiveTaskState.Outcome(new(TaskCallStatus.Failed, null, "unsupported"), clearOnOk: true));

        Assert.Equal("Connect with Task", SettingsIndex.All.Single(e => e.Id == "TaskOpenViews").Title);
        Assert.Equal("TaskOpenViews", Assert.Single(SettingsIndex.Search("Connect with Task")).Entry.Id);

        var tasks = SourceText.Read("ViewManager.Tasks.cs");
        var sendAction = SourceText.Body(tasks, "async Task SendActiveTaskActionAsync(");
        var startedSeqAt = sendAction.IndexOf("var startedSeq = _activeTaskSeq;", StringComparison.Ordinal);
        var seqGuardAt = sendAction.IndexOf("if (_activeTaskSeq != startedSeq) return;", StringComparison.Ordinal);
        var okCheckAt = sendAction.IndexOf("if (result.Status == TaskCallStatus.Ok)", StringComparison.Ordinal);
        Assert.True(startedSeqAt > 0 && seqGuardAt > startedSeqAt && seqGuardAt < okCheckAt,
            "SendActiveTaskActionAsync must check _activeTaskSeq != startedSeq before handling TaskCallStatus.Ok");
    }
}
