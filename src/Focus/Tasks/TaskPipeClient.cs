using System.Diagnostics;
using System.IO;
using System.IO.Pipes;

namespace FocusApp.Tasks;

/// Outcome of a single Focus → Task local named-pipe request.
public enum TaskCallStatus { Ok, NotRunning, NoAnswer, VersionMismatch, Failed }

/// Parsed result of a Focus → Task pipe call.
public sealed record TaskCallResult(
    TaskCallStatus Status,
    string? Result = null,
    string? Error = null,
    string? TaskId = null,
    string? Name = null,
    int? Attached = null);

/// Abstraction over Focus → Task local pipe calls for unit testing.
public interface ITaskPipeClient
{
    Task<TaskCallResult> SendAsync(byte[] requestLine, CancellationToken ct = default, int? exchangeTimeoutMs = null);
}

/// Local current-user named pipe client for Focus → Task calls (Step 2a).
/// One connection per request: 500 ms connect timeout, 2 s overall exchange timeout, never throws.
public sealed class TaskPipeClient : ITaskPipeClient
{
    public const int ConnectTimeoutMs = 500;
    public const int ExchangeTimeoutMs = 2_000;
    public const int SuggestNameTimeoutMs = 10_000;
    public const int ReplyWithAttachmentsTimeoutMs = 18_000;

    readonly int _connectTimeoutMs;
    readonly int _exchangeTimeoutMs;

    public string PipeName { get; }

    public TaskPipeClient(
        string? pipeName = null,
        int connectTimeoutMs = ConnectTimeoutMs,
        int exchangeTimeoutMs = ExchangeTimeoutMs)
    {
        PipeName = string.IsNullOrEmpty(pipeName) ? DefaultPipeName() : pipeName;
        _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : ConnectTimeoutMs;
        _exchangeTimeoutMs = exchangeTimeoutMs > 0 ? exchangeTimeoutMs : ExchangeTimeoutMs;
    }

    static string DefaultPipeName()
    {
        using var me = Process.GetCurrentProcess();
        return TaskProtocol.TaskPipeName(me.SessionId);
    }

    public async Task<TaskCallResult> SendAsync(byte[] requestLine, CancellationToken ct = default, int? exchangeTimeoutMs = null)
    {
        if (requestLine is not { Length: > 0 } || requestLine.Length > TaskProtocol.MaxRequest + 2)
            return new TaskCallResult(TaskCallStatus.NoAnswer);

        try
        {
            var timeoutMs = exchangeTimeoutMs is > 0 ? exchangeTimeoutMs.Value : _exchangeTimeoutMs;
            using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            exchangeCts.CancelAfter(timeoutMs);
            var exchangeCt = exchangeCts.Token;

            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            try
            {
                await pipe.ConnectAsync(_connectTimeoutMs, exchangeCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new TaskCallResult(TaskCallStatus.NoAnswer);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                return new TaskCallResult(TaskCallStatus.NotRunning);
            }

            await pipe.WriteAsync(requestLine, exchangeCt).ConfigureAwait(false);
            await pipe.FlushAsync(exchangeCt).ConfigureAwait(false);

            var line = await TaskProtocol.ReadLineAsync(pipe, exchangeCt).ConfigureAwait(false);
            if (line == null) return new TaskCallResult(TaskCallStatus.NoAnswer);

            var reply = TaskProtocol.ReadReply(line.Value.Span);
            if (reply == null) return new TaskCallResult(TaskCallStatus.NoAnswer);

            if (reply.Ok)
                return new TaskCallResult(TaskCallStatus.Ok, reply.Result, null, reply.TaskId, reply.Name, reply.Attached);

            return reply.Error switch
            {
                "quitting" => new TaskCallResult(TaskCallStatus.NotRunning, null, reply.Error),
                "version" => new TaskCallResult(TaskCallStatus.VersionMismatch, null, reply.Error),
                _ => new TaskCallResult(TaskCallStatus.Failed, null, reply.Error),
            };
        }
        catch
        {
            return new TaskCallResult(TaskCallStatus.NoAnswer);
        }
    }
}
