using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FocusApp;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskPipeServerTests
{
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    const string SampleTaskId = "0123456789abcdef0123456789abcdef";

    static string UniquePipe() => $"FocusApp.Tasks.Test.{Guid.NewGuid():N}";

    static async Task<string> ExchangeAsync(string pipeName, byte[] payload, int timeoutMs = 3_000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(timeoutMs, cts.Token);
        if (payload.Length > 0)
        {
            try { await client.WriteAsync(payload, cts.Token); await client.FlushAsync(cts.Token); }
            catch (IOException) { return ""; } // server closed early (e.g. oversized request)
        }
        using var ms = new MemoryStream();
        var buf = new byte[1024];
        while (true)
        {
            int n;
            try { n = await client.ReadAsync(buf, cts.Token); }
            catch (IOException) { break; }
            if (n == 0) break;
            ms.Write(buf, 0, n);
        }
        return Utf8.GetString(ms.ToArray());
    }

    static Task<string> SendLineAsync(string pipeName, string line, int timeoutMs = 3_000) =>
        ExchangeAsync(pipeName, Utf8.GetBytes(line), timeoutMs);

    static string RequestJson(string id = SampleTaskId, string title = "Send Sarah the Q3 numbers", string? mail = null) =>
        mail == null
            ? $$"""{"v":1,"op":"open-task","task":"{{id}}","title":"{{title}}"}"""
            : $$"""{"v":1,"op":"open-task","task":"{{id}}","title":"{{title}}","mail":"{{mail}}"}""";

    [Fact]
    public async Task Valid_open_task_returns_opened_and_accepts_crlf()
    {
        var pipe = UniquePipe();
        TaskRequest? seen = null;
        using var server = new TaskPipeServer((req, _, _) => { seen = req; return Task.FromResult<byte[]?>(TaskProtocol.Opened()); }, pipe);
        server.Start();

        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"opened\"}\n", await SendLineAsync(pipe, RequestJson(mail: "AABB01") + "\n"));
        Assert.Equal(new TaskRequest(SampleTaskId, "Send Sarah the Q3 numbers", "AABB01"), seen);
        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"opened\"}\n", await SendLineAsync(pipe, RequestJson() + "\r\n"));
    }

    [Fact]
    public async Task Version_mismatch_replies_version_error_without_calling_handler()
    {
        var pipe = UniquePipe();
        var called = false;
        using var server = new TaskPipeServer((_, _, _) => { called = true; return Task.FromResult<byte[]?>(TaskProtocol.Opened()); }, pipe);
        server.Start();

        var reply = await SendLineAsync(pipe, """{"v":2,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"Hi"}""" + "\n");
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"version\"}\n", reply);
        Assert.False(called);
    }

    [Theory]
    [InlineData(TaskError.Busy, "{\"v\":1,\"ok\":false,\"error\":\"busy\"}\n")]
    [InlineData(TaskError.Quitting, "{\"v\":1,\"ok\":false,\"error\":\"quitting\"}\n")]
    public async Task Busy_and_quitting_errors_are_returned(TaskError error, string expected)
    {
        var pipe = UniquePipe();
        using var server = new TaskPipeServer((_, _, _) => Task.FromResult<byte[]?>(TaskProtocol.Failed(error)), pipe);
        server.Start();

        Assert.Equal(expected, await SendLineAsync(pipe, RequestJson() + "\n"));
    }

    [Fact]
    public async Task Malformed_and_oversized_requests_close_without_reply_and_server_continues()
    {
        var pipe = UniquePipe();
        var count = 0;
        using var server = new TaskPipeServer((_, _, _) => { Interlocked.Increment(ref count); return Task.FromResult<byte[]?>(TaskProtocol.Opened()); }, pipe);
        server.Start();

        Assert.Equal("", await SendLineAsync(pipe, "{not valid json\n"));
        await using (var eofClient = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await eofClient.ConnectAsync(3_000);
            await eofClient.WriteAsync(Utf8.GetBytes(RequestJson())); // EOF before '\n'
        }
        Assert.Equal("", await SendLineAsync(pipe, new string('a', TaskProtocol.MaxRequest + 10) + "\n"));
        Assert.Equal("", await ExchangeAsync(pipe, new byte[TaskProtocol.MaxRequest + 64]));
        Assert.Equal(0, count);

        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"opened\"}\n", await SendLineAsync(pipe, RequestJson() + "\n"));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Late_request_and_timeout_drop_cleanly_and_server_continues()
    {
        Assert.False(TaskPipeServer.IsLate(1000, 3000));
        Assert.True(TaskPipeServer.IsLate(1000, 3001));

        var pipe = UniquePipe();
        var calls = 0;
        using var server = new TaskPipeServer(async (_, arrivedAt, ct) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1 && TaskPipeServer.IsLate(arrivedAt, arrivedAt + TaskPipeServer.LateDropMs + 1)) return null;
            if (n == 2) { await Task.Delay(5_000, ct); return TaskProtocol.Opened(); }
            return TaskProtocol.Opened();
        }, pipe, connectionTimeoutMs: 150);
        server.Start();

        Assert.Equal("", await SendLineAsync(pipe, RequestJson() + "\n")); // late drop (> 2 s)
        Assert.Equal("", await SendLineAsync(pipe, RequestJson() + "\n")); // connection timeout
        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"opened\"}\n", await SendLineAsync(pipe, RequestJson() + "\n"));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Two_sequential_valid_requests_both_succeed()
    {
        var pipe = UniquePipe();
        var seen = new List<string>();
        using var server = new TaskPipeServer((req, _, _) =>
        {
            seen.Add(req.Title);
            return Task.FromResult<byte[]?>(seen.Count == 1 ? TaskProtocol.Opened() : TaskProtocol.Asking());
        }, pipe);
        server.Start();

        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"opened\"}\n", await SendLineAsync(pipe, RequestJson(title: "First task") + "\n"));
        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"asking\"}\n", await SendLineAsync(pipe, RequestJson(title: "Second task") + "\n"));
        Assert.Equal(["First task", "Second task"], seen);
    }

    [Fact]
    public async Task Bind_conflict_sets_BindFailed_and_recovers_on_retry()
    {
        var pipe = UniquePipe();
        using var squatter = new NamedPipeServerStream(pipe, PipeDirection.InOut, maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var failedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var boundTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new List<string>();

        using var server = new TaskPipeServer((_, _, _) => Task.FromResult<byte[]?>(TaskProtocol.Opened()),
            pipe, log: msg => { lock (logs) logs.Add(msg); }, retryMs: 50);
        server.BindStateChanged += () => { if (server.BindFailed) failedTcs.TrySetResult(); else boundTcs.TrySetResult(); };
        server.Start();

        await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(server.BindFailed);
        await Task.Delay(120);
        lock (logs) Assert.Single(logs, l => l.Contains("couldn't bind"));

        squatter.Dispose();
        await boundTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(server.BindFailed);
        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"opened\"}\n", await SendLineAsync(pipe, RequestJson() + "\n"));
    }

    [Fact]
    public void AllowTaskOpenViews_defaults_to_false_and_persists_true()
    {
        var s = new Settings();
        Assert.False(s.AllowTaskOpenViews);

        s.AllowTaskOpenViews = true;
        Assert.True(Settings.Parse(JsonSerializer.Serialize(s)).AllowTaskOpenViews);

        var bad = Settings.Parse("""{ "AllowTaskOpenViews": "yes", "SplitPanes": false }""");
        Assert.False(bad.AllowTaskOpenViews);
        Assert.False(bad.SplitPanes);
    }

    [Fact]
    public void Hotkeys_and_ViewManager_wiring_is_in_place()
    {
        Assert.Contains("public bool IsQuietInFront() => InspectForeground(Native.GetForegroundWindow()).Quiet;", SourceText.Read("Hotkeys.cs"));
        var tasks = SourceText.Read("ViewManager.Tasks.cs");
        Assert.Contains("TaskPipeServer.IsLate(arrivedAt, now)", tasks);
        Assert.Contains("if (Quitting) return TaskProtocol.Failed(TaskError.Quitting);", tasks);
        Assert.Contains("if (_hotkeys?.IsQuietInFront() == true)", tasks);
        Assert.Contains("Open(ws, \"task\")", tasks);
        Assert.Contains("HandleUnlinkedTask(req)", tasks);
    }
}
