using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FocusApp.Tasks;

/// Result of reconciling Focus's local AllowTaskOpenViews setting with the shared bridge.json on startup.
public readonly record struct StartupReconcileResult(bool EffectiveEnabled, bool LocalChanged, bool SeededShared);

/// Shared current-user-only bridge activation state (%LOCALAPPDATA%\TaskFocus\bridge.json)
/// synchronized between Focus and Task so toggling the bridge in either app updates the other.
public static class SharedBridgeState
{
    public const string FolderName = "TaskFocus";
    public const string FileName = "bridge.json";
    public const int RetryCount = 3;
    public const int RetryDelayMs = 50;

    static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    sealed record BridgePayload(bool Enabled, string UpdatedAt, string UpdatedBy);

    /// Default path to %LOCALAPPDATA%\TaskFocus\bridge.json.
    /// Under FOCUS_TESTS this throws so unit tests can never accidentally touch real %LOCALAPPDATA%.
    public static string DefaultPath()
    {
#if FOCUS_TESTS
        throw new InvalidOperationException("Tests must pass an isolated temp path to SharedBridgeState.");
#else
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            FolderName,
            FileName);
#endif
    }

    /// Reads the shared bridge enabled flag. Returns null if the file is missing, unreadable after retries, or corrupt JSON.
    public static bool? Read(string? path = null)
    {
        var target = path ?? DefaultPath();
        for (var attempt = 0; attempt < RetryCount; attempt++)
        {
            if (attempt > 0) Thread.Sleep(RetryDelayMs);
            try
            {
                if (!File.Exists(target)) return null;
                string text;
                using (var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                    text = reader.ReadToEnd();

                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                if (!doc.RootElement.TryGetProperty("enabled", out var prop)) return null;
                return prop.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (JsonException) { return null; }
            catch (IOException) when (attempt + 1 < RetryCount) { continue; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        return null;
    }

    /// Atomically writes the shared bridge enabled flag to bridge.json via a sibling temp file and overwrite move.
    /// Retries File.Move up to 3x with 50 ms delay on IOException. Returns true on success.
    public static bool Write(bool enabled, string updatedBy = "focus", string? path = null, Action<string>? log = null)
    {
        var target = path ?? DefaultPath();
        var dir = Path.GetDirectoryName(target);
        var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var payload = JsonSerializer.Serialize(new BridgePayload(
                enabled,
                DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                string.IsNullOrWhiteSpace(updatedBy) ? "focus" : updatedBy), JsonOptions);

            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8NoBom.GetBytes(payload);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            for (var attempt = 0; attempt < RetryCount; attempt++)
            {
                if (attempt > 0) Thread.Sleep(RetryDelayMs);
                try
                {
                    File.Move(tmp, target, overwrite: true);
                    return true;
                }
                catch (IOException) when (attempt + 1 < RetryCount) { continue; }
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"task bridge: failed to write {target}: {ex.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// Startup reconciliation:
    /// - If bridge.json exists (non-null), adopts its value without rewriting bridge.json.
    /// - If bridge.json is missing/unreadable (null) and local is already true, seeds bridge.json with true.
    public static StartupReconcileResult ReconcileStartup(
        bool currentLocalEnabled,
        string? path = null,
        string updatedBy = "focus",
        Action<string>? log = null)
    {
        var shared = Read(path);
        if (shared is { } enabled)
            return new(enabled, LocalChanged: enabled != currentLocalEnabled, SeededShared: false);

        if (currentLocalEnabled)
        {
            var seeded = Write(true, updatedBy, path, log);
            return new(true, LocalChanged: false, SeededShared: seeded);
        }

        return new(false, LocalChanged: false, SeededShared: false);
    }

    /// Loop guard for external watcher notifications: invokes applyLocal only when externalEnabled differs from currentLocalEnabled.
    public static bool ApplyExternalChange(bool externalEnabled, bool currentLocalEnabled, Action<bool> applyLocal)
    {
        if (externalEnabled == currentLocalEnabled) return false;
        applyLocal(externalEnabled);
        return true;
    }
}

/// Watches bridge.json for external changes from the companion app, debounced to coalesce atomic move events.
public sealed class SharedBridgeWatcher : IDisposable
{
    public const int DefaultDebounceMs = 150;

    readonly string _path;
    readonly string _fileName;
    readonly Action<bool> _onExternalChange;
    readonly Action<string>? _log;
    readonly int _debounceMs;
    readonly object _gate = new();
    readonly FileSystemWatcher _watcher;
    readonly Timer _debounce;
    bool _disposed;

    public SharedBridgeWatcher(
        Action<bool> onExternalChange,
        string? path = null,
        int debounceMs = DefaultDebounceMs,
        Action<string>? log = null)
    {
        _onExternalChange = onExternalChange ?? throw new ArgumentNullException(nameof(onExternalChange));
        _path = path ?? SharedBridgeState.DefaultPath();
        _debounceMs = Math.Max(0, debounceMs);
        _log = log;

        var dir = Path.GetDirectoryName(_path)
            ?? throw new ArgumentException("Bridge path must include a directory.", nameof(path));
        _fileName = Path.GetFileName(_path);
        if (string.IsNullOrEmpty(_fileName))
            throw new ArgumentException("Bridge path must include a file name.", nameof(path));

        Directory.CreateDirectory(dir);

        _debounce = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(dir, _fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
        };
        _watcher.Changed += OnFsChanged;
        _watcher.Created += OnFsChanged;
        _watcher.Renamed += OnFsRenamed;
        _watcher.Error += OnFsError;
        _watcher.EnableRaisingEvents = true;
    }

    void OnFsChanged(object sender, FileSystemEventArgs e) => ScheduleRead();

    void OnFsRenamed(object sender, RenamedEventArgs e)
    {
        if (string.Equals(e.Name, _fileName, StringComparison.OrdinalIgnoreCase))
            ScheduleRead();
    }

    void OnFsError(object sender, ErrorEventArgs e)
    {
        _log?.Invoke($"task bridge watcher: error: {e.GetException().Message}");
    }

    void ScheduleRead()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _debounce.Change(_debounceMs, Timeout.Infinite);
        }
    }

    void OnDebounceElapsed(object? _)
    {
        lock (_gate)
        {
            if (_disposed) return;
        }

        var value = SharedBridgeState.Read(_path);
        if (value is not { } enabled) return;

        lock (_gate)
        {
            if (_disposed) return;
        }

        try
        {
            _onExternalChange(enabled);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"task bridge watcher: callback failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _watcher.EnableRaisingEvents = false;
        _watcher.Changed -= OnFsChanged;
        _watcher.Created -= OnFsChanged;
        _watcher.Renamed -= OnFsRenamed;
        _watcher.Error -= OnFsError;
        _watcher.Dispose();
        _debounce.Dispose();
    }
}
