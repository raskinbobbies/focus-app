using System.Diagnostics;
using System.IO;
using System.IO.Pipes;

namespace FocusApp.Tasks;

/// Local current-user named pipe server for Focus + Task (Steps 1–2a).
/// Serves one connection at a time with a 4 KiB request cap and 2 s per-connection timeout.
public sealed class TaskPipeServer : IDisposable
{
    public const int ConnectionTimeoutMs = 2_000;
    public const int BindRetryMs = 10_000;
    public const int LateDropMs = 2_000;

    readonly Func<TaskIncomingRequest, long, CancellationToken, Task<byte[]?>> _handler;
    readonly Action<string>? _log;
    readonly int _retryMs;
    readonly int _connectionTimeoutMs;
    readonly CancellationTokenSource _stop = new();
    readonly object _pipeLock = new();
    NamedPipeServerStream? _currentPipe;
    Task? _loop;
    bool _disposed;
    bool _bindFailed;

    public string PipeName { get; }

    /// True while creating the pipe fails because another process already holds PipeName (S7).
    public bool BindFailed => Volatile.Read(ref _bindFailed);

    /// Raised when BindFailed changes (on a background thread).
    public event Action? BindStateChanged;

    /// True when the UI thread received the request more than LateDropMs after it was parsed (S3).
    public static bool IsLate(long arrivedAt, long now) => now - arrivedAt > LateDropMs;

    public TaskPipeServer(
        Func<TaskRequest, long, CancellationToken, Task<byte[]?>> handler,
        string? pipeName = null,
        Action<string>? log = null,
        int retryMs = BindRetryMs,
        int connectionTimeoutMs = ConnectionTimeoutMs)
        : this(WrapOpenOnly(handler ?? throw new ArgumentNullException(nameof(handler))), pipeName, log, retryMs, connectionTimeoutMs)
    {
    }

    /// Creates a server handling all Step 1/2a incoming requests (open-task, task-state, ...).
    public static TaskPipeServer Create(
        Func<TaskIncomingRequest, long, CancellationToken, Task<byte[]?>> handler,
        string? pipeName = null,
        Action<string>? log = null,
        int retryMs = BindRetryMs,
        int connectionTimeoutMs = ConnectionTimeoutMs) =>
        new(handler ?? throw new ArgumentNullException(nameof(handler)), pipeName, log, retryMs, connectionTimeoutMs);

    TaskPipeServer(
        Func<TaskIncomingRequest, long, CancellationToken, Task<byte[]?>> handler,
        string? pipeName,
        Action<string>? log,
        int retryMs,
        int connectionTimeoutMs)
    {
        _handler = handler;
        PipeName = string.IsNullOrEmpty(pipeName) ? DefaultPipeName() : pipeName;
        _log = log;
        _retryMs = retryMs > 0 ? retryMs : BindRetryMs;
        _connectionTimeoutMs = connectionTimeoutMs > 0 ? connectionTimeoutMs : ConnectionTimeoutMs;
    }

    static Func<TaskIncomingRequest, long, CancellationToken, Task<byte[]?>> WrapOpenOnly(
        Func<TaskRequest, long, CancellationToken, Task<byte[]?>> openHandler) =>
        (req, arrivedAt, ct) => req is TaskRequest open
            ? openHandler(open, arrivedAt, ct)
            : Task.FromResult<byte[]?>(TaskProtocol.Failed(TaskError.Unsupported));

    static string DefaultPipeName()
    {
        using var me = Process.GetCurrentProcess();
        return TaskProtocol.PipeName(me.SessionId);
    }

    public void Start()
    {
        lock (_pipeLock)
        {
            if (_loop != null || _disposed) return;
            _loop = Task.Run(RunAsync);
        }
    }

    async Task RunAsync()
    {
        var stop = _stop.Token;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                NamedPipeServerStream pipe;
                try
                {
                    pipe = CreatePipe();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    SetBindFailed(true, ex);
                    try { await Task.Delay(_retryMs, stop).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                if (!TrackPipe(pipe)) break;
                SetBindFailed(false);
                try
                {
                    await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                    await HandleConnectionAsync(pipe, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    if (stop.IsCancellationRequested) break;
                }
                finally
                {
                    ReleasePipe(pipe);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"task pipe: loop ended unexpectedly: {ex.GetType().Name}: {ex.Message}");
        }
    }

    NamedPipeServerStream CreatePipe() =>
        new(PipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: TaskProtocol.MaxRequest + 2, outBufferSize: 512);

    bool TrackPipe(NamedPipeServerStream pipe)
    {
        lock (_pipeLock)
        {
            if (_disposed) { pipe.Dispose(); return false; }
            _currentPipe = pipe;
            return true;
        }
    }

    void ReleasePipe(NamedPipeServerStream pipe)
    {
        lock (_pipeLock)
        {
            try { pipe.Dispose(); } catch { }
            if (_currentPipe == pipe) _currentPipe = null;
        }
    }

    void SetBindFailed(bool failed, Exception? ex = null)
    {
        lock (_pipeLock)
        {
            if (_bindFailed == failed || _disposed) return;
            Volatile.Write(ref _bindFailed, failed);
        }
        if (failed && ex != null)
        {
            var retry = _retryMs >= 1000 ? $"{_retryMs / 1000} s" : $"{_retryMs} ms";
            _log?.Invoke($"task pipe: couldn't bind {PipeName} ({ex.GetType().Name}: {ex.Message}); retrying every {retry}");
        }
        else if (!failed)
        {
            _log?.Invoke($"task pipe: bound {PipeName}");
        }
        try { BindStateChanged?.Invoke(); } catch { }
    }

    async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        connCts.CancelAfter(_connectionTimeoutMs);
        var ct = connCts.Token;
        try
        {
            var line = await TaskProtocol.ReadLineAsync(pipe, ct).ConfigureAwait(false);
            if (line == null) return;
            var (request, error) = TaskProtocol.ReadIncoming(line.Value.Span);
            byte[]? reply;
            if (error is TaskError.Version or TaskError.Unsupported)
            {
                reply = TaskProtocol.Failed(error);
            }
            else if (request == null)
            {
                return;
            }
            else
            {
                var arrivedAt = Environment.TickCount64;
                reply = await _handler(request, arrivedAt, ct).ConfigureAwait(false);
            }
            if (reply is { Length: > 0 })
            {
                await pipe.WriteAsync(reply, ct).ConfigureAwait(false);
                await pipe.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log?.Invoke($"task pipe: request failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        NamedPipeServerStream? pipe;
        Task? loop;
        lock (_pipeLock)
        {
            if (_disposed) return;
            _disposed = true;
            loop = _loop;
            pipe = _currentPipe;
            _currentPipe = null;
        }
        _stop.Cancel();
        try { pipe?.Dispose(); } catch { }
        if (loop == null) _stop.Dispose();
        else _ = loop.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
