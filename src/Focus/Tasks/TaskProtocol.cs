using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FocusApp.Tasks;

/// Why a task-bridge request failed. Wire names are lowercase.
public enum TaskError { None, Version, Busy, Quitting, Unsupported, NotFound, AlreadyDone, BadRequest, ModelUnavailable }

/// A parsed incoming request from Task over Focus's local pipe.
public abstract record TaskIncomingRequest;

/// A parsed "open-task" request from Task. TaskId is normalized to 32 lowercase ASCII hex digits;
/// Title is cleaned and bounded to MaxTitle text elements; Mail is an optional ASCII hex EntryId.
public sealed record TaskRequest(string TaskId, string Title, string? Mail = null) : TaskIncomingRequest;

/// A parsed "task-state" request from Task (Step 2a).
public sealed record TaskStateRequest(
    ActiveTaskMode Mode,
    string TaskId,
    string? Title = null,
    DateTimeOffset? EndsAtUtc = null,
    string? NextStep = null) : TaskIncomingRequest;

/// A parsed "task-done" request from Task (Step 2b).
public sealed record TaskDoneRequest(string TaskId) : TaskIncomingRequest;

/// A parsed "task-reopened" request from Task (Step 2b, Undo after Done).
public sealed record TaskReopenedRequest(string TaskId) : TaskIncomingRequest;

/// A parsed "set-theme" request from Task (Step 2d).
public sealed record SetThemeRequest(Appearance Appearance) : TaskIncomingRequest;

/// A parsed reply from Task's local pipe (Step 2a/3/reply-with-attachments).
public sealed record TaskReply(bool Ok, string? Result = null, string? Error = null, string? TaskId = null, string? Name = null, int? Attached = null);

/// The messages between Task and Focus (Steps 1–2a). Read and written by hand, property by property:
/// nothing is deserialised into objects, and anything outside the spec is refused without reply.
public static class TaskProtocol
{
    public const int Version = 1;
    /// In bytes. Every valid request fits well below this; anything longer is refused unread.
    public const int MaxRequest = 4 * 1024;
    /// Maximum view title length in Unicode text elements (grapheme clusters).
    public const int MaxTitle = 100;
    /// Maximum next-step note length in Unicode text elements (grapheme clusters).
    public const int MaxNote = 200;
    /// Maximum combined tab-titles payload length in Unicode text elements for suggest-view-name.
    public const int MaxTitles = 600;
    /// Maximum AI-suggested view name length in Unicode text elements.
    public const int MaxSuggestedName = 40;
    /// Maximum number of local files sent in one reply-with-attachments request.
    public const int MaxReplyFiles = 10;
    /// Maximum length in characters of a single local file path sent over the Task pipe.
    public const int MaxLocalPathLength = 1024;
    public const string FallbackTitle = "Task";

    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    static readonly JsonWriterOptions RelaxedJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly char[] InvalidPathChars = Path.GetInvalidPathChars();

    /// Thrown when a reply-with-attachments request exceeds MaxRequest bytes even with valid paths.
    public sealed class ReplyPayloadTooLargeException(string message, string? paramName = null)
        : ArgumentException(message, paramName);
    static readonly string[] UtcIsoFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:ss'+00:00'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'+00:00'",
    ];

    public static string PipeName(int sessionId) => $"FocusApp.Tasks.v1.{sessionId}";

    public static string TaskPipeName(int sessionId) => $"TaskApp.Focus.v1.{sessionId}";

    public static bool IsValidSnoozePreset(string? preset) =>
        preset is "15m" or "1h" or "later-today" or "tomorrow";

    public static bool IsValidCreateSource(string? source) =>
        source is "email" or "web" or "app";

    public static bool IsHex(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(char.IsAsciiHexDigit);

    /// Step 1 open-task parser: returns TaskRequest on open-task, Version on version mismatch,
    /// or default for anything else.
    public static (TaskRequest? Request, TaskError Error) Read(ReadOnlySpan<byte> message)
    {
        var (req, err) = ReadIncoming(message);
        if (req is TaskRequest open) return (open, TaskError.None);
        if (err == TaskError.Version) return (null, TaskError.Version);
        return default;
    }

    /// Parses any incoming Step 1/2a request from Task. Returns Version for v != 1, Unsupported for
    /// an unknown string op on v == 1, or default for malformed messages (server closes without reply).
    public static (TaskIncomingRequest? Request, TaskError Error) ReadIncoming(ReadOnlySpan<byte> message)
    {
        try
        {
            if (message.IsEmpty || message.Length > MaxRequest) return default;
            var text = Utf8.GetString(message);
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 1, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            if (!root.TryGetProperty("v", out var v) || Whole(v) is not { } version) return default;
            if (version != Version) return (null, TaskError.Version);
            if (!root.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String) return default;
            var op = opEl.GetString();
            if (string.IsNullOrEmpty(op)) return default;
            return op switch
            {
                "open-task" => ReadOpenTask(root),
                "task-state" => ReadTaskState(root),
                "task-done" => ReadTaskIdOnly(root, static id => new TaskDoneRequest(id)),
                "task-reopened" => ReadTaskIdOnly(root, static id => new TaskReopenedRequest(id)),
                "set-theme" => ReadSetTheme(root),
                _ => (null, TaskError.Unsupported),
            };
        }
        // InvalidOperationException: an escape that isn't text (a lone surrogate), found as the string is read.
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException) { return default; }
    }

    static (TaskIncomingRequest? Request, TaskError Error) ReadOpenTask(JsonElement root)
    {
        string? task = null, title = null, mail = null;
        foreach (var p in root.EnumerateObject())
            switch (p.Name)
            {
                case "v" or "op": break;
                case "task" when p.Value.ValueKind == JsonValueKind.String: task = p.Value.GetString(); break;
                case "title" when p.Value.ValueKind == JsonValueKind.String: title = p.Value.GetString(); break;
                case "mail" when p.Value.ValueKind == JsonValueKind.Null: break;
                case "mail" when p.Value.ValueKind == JsonValueKind.String:
                    mail = p.Value.GetString();
                    if (!IsHex(mail)) return default;
                    break;
                default: return default;
            }
        if (title == null || TaskLinks.NormalizeId(task) is not { } taskId) return default;
        return (new TaskRequest(taskId, CleanTitle(title), mail), TaskError.None);
    }

    static (TaskIncomingRequest? Request, TaskError Error) ReadTaskState(JsonElement root)
    {
        ActiveTaskMode? mode = null;
        string? task = null, title = null, endsAt = null, nextStep = null;
        foreach (var p in root.EnumerateObject())
            switch (p.Name)
            {
                case "v" or "op": break;
                case "state" when p.Value.ValueKind == JsonValueKind.String:
                    mode = p.Value.GetString() switch
                    {
                        "running" => ActiveTaskMode.Running,
                        "ended" => ActiveTaskMode.Ended,
                        "idle" => ActiveTaskMode.Idle,
                        _ => null,
                    };
                    if (mode == null) return default;
                    break;
                case "task" when p.Value.ValueKind == JsonValueKind.String: task = p.Value.GetString(); break;
                case "title" when p.Value.ValueKind == JsonValueKind.Null: break;
                case "title" when p.Value.ValueKind == JsonValueKind.String: title = p.Value.GetString(); break;
                case "endsAt" when p.Value.ValueKind == JsonValueKind.Null: break;
                case "endsAt" when p.Value.ValueKind == JsonValueKind.String: endsAt = p.Value.GetString(); break;
                case "nextStep" when p.Value.ValueKind == JsonValueKind.Null: break;
                case "nextStep" when p.Value.ValueKind == JsonValueKind.String: nextStep = p.Value.GetString(); break;
                default: return default;
            }
        if (mode is not { } m || TaskLinks.NormalizeId(task) is not { } taskId) return default;
        if (m is ActiveTaskMode.Running or ActiveTaskMode.Ended && title == null) return default;
        DateTimeOffset? endsAtUtc = null;
        if (m == ActiveTaskMode.Running)
        {
            if (endsAt == null || !DateTimeOffset.TryParseExact(endsAt, UtcIsoFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                return default;
            endsAtUtc = dto;
        }
        else if (endsAt != null)
        {
            return default;
        }
        return (new TaskStateRequest(m, taskId, title != null ? CleanTitle(title) : null, endsAtUtc, CleanNote(nextStep)), TaskError.None);
    }

    static (TaskIncomingRequest? Request, TaskError Error) ReadTaskIdOnly(JsonElement root, Func<string, TaskIncomingRequest> make)
    {
        string? task = null;
        foreach (var p in root.EnumerateObject())
            switch (p.Name)
            {
                case "v" or "op": break;
                case "task" when p.Value.ValueKind == JsonValueKind.String: task = p.Value.GetString(); break;
                default: return default;
            }
        return TaskLinks.NormalizeId(task) is { } taskId
            ? (make(taskId), TaskError.None)
            : default;
    }

    static (TaskIncomingRequest? Request, TaskError Error) ReadSetTheme(JsonElement root)
    {
        string? theme = null;
        foreach (var p in root.EnumerateObject())
            switch (p.Name)
            {
                case "v" or "op": break;
                case "theme" when p.Value.ValueKind == JsonValueKind.String: theme = p.Value.GetString(); break;
                default: return default;
            }
        return ThemeRule.TryParseWireTheme(theme, out var appearance)
            ? (new SetThemeRequest(appearance), TaskError.None)
            : default;
    }

    /// Parses a single-line JSON reply from Task's local pipe. Returns null on anything malformed.
    public static TaskReply? ReadReply(ReadOnlySpan<byte> line)
    {
        try
        {
            if (line.IsEmpty || line.Length > MaxRequest) return null;
            var text = Utf8.GetString(line);
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 1, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("v", out var v) || Whole(v) is not { } version) return null;
            bool? ok = null;
            string? result = null, error = null, task = null, rawName = null;
            int? attached = null;
            var hasResult = false;
            var hasName = false;
            foreach (var p in root.EnumerateObject())
                switch (p.Name)
                {
                    case "v": break;
                    case "ok" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        ok = p.Value.GetBoolean();
                        break;
                    case "result" when p.Value.ValueKind == JsonValueKind.Null: break;
                    case "result" when p.Value.ValueKind == JsonValueKind.String:
                        hasResult = true;
                        result = p.Value.GetString();
                        break;
                    case "error" when p.Value.ValueKind == JsonValueKind.Null: break;
                    case "error" when p.Value.ValueKind == JsonValueKind.String: error = p.Value.GetString(); break;
                    case "task" when p.Value.ValueKind == JsonValueKind.Null: break;
                    case "task" when p.Value.ValueKind == JsonValueKind.String:
                        task = TaskLinks.NormalizeId(p.Value.GetString());
                        if (task == null) return null;
                        break;
                    case "name" when p.Value.ValueKind == JsonValueKind.Null: break;
                    case "name" when p.Value.ValueKind == JsonValueKind.String:
                        hasName = true;
                        rawName = p.Value.GetString();
                        break;
                    case "attached" when p.Value.ValueKind == JsonValueKind.Null: break;
                    case "attached":
                        if (Whole(p.Value) is not { } count || count < 0) return null;
                        attached = count;
                        break;
                    default: return null;
                }
            if (ok is not { } isOk) return null;
            if (version != Version)
                return !isOk && error == "version" && !hasResult && result == null && task == null && !hasName && attached == null
                    ? new TaskReply(false, null, "version", null, null, null)
                    : null;
            var valid = isOk
                ? error == null && (hasResult ? !string.IsNullOrEmpty(result) : attached != null)
                : !string.IsNullOrEmpty(error) && !hasResult && result == null && task == null && !hasName && attached == null;
            if (!valid) return null;
            var name = isOk && hasName ? TaskViewNamingRules.CleanSuggestedName(rawName) : null;
            return new TaskReply(isOk, result, error, task, name, attached);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException) { return null; }
    }

    static int? Whole(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) ? n : null;

    /// Strips line breaks, control characters, and Unicode bidi/direction controls, trims whitespace,
    /// truncates to MaxTitle text elements without splitting grapheme clusters, and falls back to "Task" if empty.
    public static string CleanTitle(string? raw) => CleanText(raw, MaxTitle) ?? FallbackTitle;

    /// Strips line breaks, control characters, and Unicode bidi/direction controls, trims whitespace,
    /// truncates to MaxNote (200) text elements without splitting grapheme clusters, and returns null if empty.
    public static string? CleanNote(string? raw) => CleanText(raw, MaxNote);

    static string? CleanText(string? raw, int maxElements)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
            if (!IsBlockedTitleChar(c)) sb.Append(c);
        var cleaned = sb.ToString().Trim();
        if (cleaned.Length == 0) return null;
        var info = new StringInfo(cleaned);
        if (info.LengthInTextElements > maxElements)
            cleaned = info.SubstringByTextElements(0, maxElements).TrimEnd();
        return cleaned.Length == 0 ? null : cleaned;
    }

    internal static bool IsBlockedTitleChar(char c) =>
        c is '\r' or '\n' or '\u2028' or '\u2029' or '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')
        || char.IsControl(c);

    public static byte[] Ok() => Write(w => w.WriteString("result", "ok"));

    public static byte[] Opened() => Write(w => w.WriteString("result", "opened"));

    public static byte[] Asking() => Write(w => w.WriteString("result", "asking"));

    public static byte[] Failed(TaskError error) => Write(w => w.WriteString("error", Name(error)), ok: false);

    public static byte[] CompleteTask(string taskId)
    {
        var id = RequireTaskId(taskId);
        return WriteRequest("complete-task", w => w.WriteString("task", id));
    }

    public static byte[] SnoozeTask(string taskId, string preset)
    {
        var id = RequireTaskId(taskId);
        if (!IsValidSnoozePreset(preset))
            throw new ArgumentOutOfRangeException(nameof(preset), preset, "Invalid snooze preset.");
        return WriteRequest("snooze-task", w =>
        {
            w.WriteString("task", id);
            w.WriteString("preset", preset);
        });
    }

    public static byte[] KeepGoing(string taskId)
    {
        var id = RequireTaskId(taskId);
        return WriteRequest("keep-going", w => w.WriteString("task", id));
    }

    public static byte[] AddNote(string taskId, string text)
    {
        var id = RequireTaskId(taskId);
        var cleaned = CleanNote(text) ?? throw new ArgumentException("Note text cannot be blank.", nameof(text));
        return WriteRequest("add-note", w =>
        {
            w.WriteString("task", id);
            w.WriteString("text", cleaned);
        });
    }

    public static byte[] CreateTask(string title, string? mailEntryId, string source)
    {
        if (!IsValidCreateSource(source))
            throw new ArgumentException("Source must be \"email\", \"web\", or \"app\".", nameof(source));
        var cleanedTitle = CleanTitle(title);
        var mail = IsHex(mailEntryId) ? mailEntryId : null;
        return WriteRequest("create-task", w =>
        {
            w.WriteString("title", cleanedTitle);
            if (mail != null) w.WriteString("mail", mail);
            w.WriteString("source", source);
        });
    }

    public static byte[] SetTheme(Appearance appearance) =>
        WriteRequest("set-theme", w => w.WriteString("theme", ThemeRule.ToWireTheme(appearance)));

    public static byte[] WriteReplyWithAttachmentsRequest(string taskId, bool replyAll, IReadOnlyList<string> paths)
    {
        var id = RequireTaskId(taskId);
        if (paths == null || paths.Count < 1 || paths.Count > MaxReplyFiles)
            throw new ArgumentOutOfRangeException(nameof(paths), paths?.Count ?? 0,
                $"Paths must contain between 1 and {MaxReplyFiles} local file paths.");

        var validated = new string[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            if (!IsValidRootedLocalPath(path))
                throw new ArgumentException($"Path at index {i} must be a rooted local file path.", nameof(paths));
            validated[i] = path;
        }

        var payload = WriteRequest("reply-with-attachments", w =>
        {
            w.WriteString("task", id);
            w.WriteBoolean("replyAll", replyAll);
            w.WriteStartArray("paths");
            foreach (var path in validated)
                w.WriteStringValue(path);
            w.WriteEndArray();
        }, RelaxedJson);

        if (payload.Length > MaxRequest)
            throw new ReplyPayloadTooLargeException("Reply-with-attachments request exceeds protocol size limit.", nameof(paths));
        return payload;
    }

    /// Strict drive-letter local path check matching Task's IsLocalFullPath:
    /// requires X:\... or X:/..., length 3..1024, no control chars, no invalid path chars,
    /// and rejects http(s)://, UNC (\\server\share\...), and device/extended-length (\\?\...) paths.
    internal static bool IsValidRootedLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Length < 3 || path.Length > MaxLocalPathLength) return false;
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
            return false;
        foreach (var c in path)
            if (c is '\0' or '\r' or '\n' || char.IsControl(c)) return false;
        if (path.IndexOfAny(InvalidPathChars) >= 0) return false;
        return true;
    }

    public static byte[] SuggestViewName(string titles, bool auto = false)
    {
        if (string.IsNullOrWhiteSpace(titles))
            throw new ArgumentException("Titles cannot be blank.", nameof(titles));
        var trimmed = titles.Trim();
        var info = new StringInfo(trimmed);
        if (info.LengthInTextElements > MaxTitles)
            trimmed = info.SubstringByTextElements(0, MaxTitles).TrimEnd();
        if (trimmed.Length == 0)
            throw new ArgumentException("Titles cannot be blank.", nameof(titles));

        byte[] Serialize(string value) => WriteRequest("suggest-view-name", w =>
        {
            w.WriteString("titles", value);
            if (auto) w.WriteBoolean("auto", true);
        });

        var payload = Serialize(trimmed);
        if (payload.Length <= MaxRequest) return payload;

        // Non-ASCII/emoji titles expand under JSON \uXXXX escaping; shrink cleanly by text element to stay <= MaxRequest.
        info = new StringInfo(trimmed);
        int lo = 1, hi = info.LengthInTextElements - 1;
        byte[]? best = null;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var candidate = info.SubstringByTextElements(0, mid).TrimEnd();
            if (candidate.Length == 0) { lo = mid + 1; continue; }
            var bytes = Serialize(candidate);
            if (bytes.Length <= MaxRequest)
            {
                best = bytes;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best ?? throw new ArgumentException("Titles cannot fit within protocol limit.", nameof(titles));
    }

    static string RequireTaskId(string taskId) =>
        TaskLinks.NormalizeId(taskId) ?? throw new ArgumentException("Task id must be 32 ASCII hex digits.", nameof(taskId));

    public static string Name(TaskError error) => error switch
    {
        TaskError.Busy => "busy",
        TaskError.Version => "version",
        TaskError.Quitting => "quitting",
        TaskError.Unsupported => "unsupported",
        TaskError.NotFound => "not-found",
        TaskError.AlreadyDone => "already-done",
        TaskError.BadRequest => "bad-request",
        TaskError.ModelUnavailable => "model-unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(error), error, "Not a wire error."),
    };

    static byte[] Write(Action<Utf8JsonWriter> body, bool ok = true)
    {
        using var to = new MemoryStream();
        using (var w = new Utf8JsonWriter(to))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteBoolean("ok", ok);
            body(w);
            w.WriteEndObject();
        }
        to.WriteByte((byte)'\n');
        return to.ToArray();
    }

    static byte[] WriteRequest(string op, Action<Utf8JsonWriter> body, JsonWriterOptions options = default)
    {
        using var to = new MemoryStream();
        using (var w = new Utf8JsonWriter(to, options))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteString("op", op);
            body(w);
            w.WriteEndObject();
        }
        to.WriteByte((byte)'\n');
        return to.ToArray();
    }

    /// Reads one '\n'-terminated line (tolerant of '\r\n') up to MaxRequest bytes.
    /// Returns null on EOF before '\n', empty line, or anything longer than MaxRequest.
    internal static async Task<ReadOnlyMemory<byte>?> ReadLineAsync(Stream pipe, CancellationToken ct)
    {
        var buf = new byte[MaxRequest + 2];
        var total = 0;
        while (total < buf.Length)
        {
            var n = await pipe.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
            if (n == 0) return null;
            var nl = Array.IndexOf(buf, (byte)'\n', total, n);
            if (nl >= 0)
            {
                var len = nl;
                if (len > 0 && buf[len - 1] == (byte)'\r') len--;
                if (len == 0 || len > MaxRequest) return null;
                return buf.AsMemory(0, len);
            }
            total += n;
        }
        return null;
    }
}
