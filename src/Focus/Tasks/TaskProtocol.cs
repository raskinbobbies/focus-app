using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FocusApp.Tasks;

/// Why a task-bridge request failed. Wire names are lowercase ("busy", "version", "quitting").
public enum TaskError { None, Version, Busy, Quitting }

/// A parsed "open-task" request from Task. TaskId is normalized to 32 lowercase ASCII hex digits;
/// Title is cleaned and bounded to MaxTitle text elements; Mail is an optional ASCII hex EntryId.
public sealed record TaskRequest(string TaskId, string Title, string? Mail = null);

/// The messages between Task and Focus (Focus + Task step 1). Read and written by hand, property by property:
/// nothing is deserialised into objects, and anything outside the spec is refused without reply.
public static class TaskProtocol
{
    public const int Version = 1;
    /// In bytes. Every valid request fits well below this; anything longer is refused unread.
    public const int MaxRequest = 4 * 1024;
    /// Maximum view title length in Unicode text elements (grapheme clusters).
    public const int MaxTitle = 100;
    public const string FallbackTitle = "Task";

    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string PipeName(int sessionId) => $"FocusApp.Tasks.v1.{sessionId}";

    /// The request; or no request and Version (another protocol version: answered with error "version");
    /// or no request and None for anything malformed (never answered: the server closes the connection).
    public static (TaskRequest? Request, TaskError Error) Read(ReadOnlySpan<byte> message)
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
            string? op = null, task = null, title = null, mail = null;
            foreach (var p in root.EnumerateObject())
                switch (p.Name)
                {
                    case "v": break;
                    case "op" when p.Value.ValueKind == JsonValueKind.String: op = p.Value.GetString(); break;
                    case "task" when p.Value.ValueKind == JsonValueKind.String: task = p.Value.GetString(); break;
                    case "title" when p.Value.ValueKind == JsonValueKind.String: title = p.Value.GetString(); break;
                    case "mail" when p.Value.ValueKind == JsonValueKind.Null: break;
                    case "mail" when p.Value.ValueKind == JsonValueKind.String:
                        mail = p.Value.GetString();
                        if (string.IsNullOrEmpty(mail) || !mail.All(char.IsAsciiHexDigit)) return default;
                        break;
                    default: return default;
                }
            if (op != "open-task" || title == null || TaskLinks.NormalizeId(task) is not { } taskId) return default;
            return (new TaskRequest(taskId, CleanTitle(title), mail), TaskError.None);
        }
        // InvalidOperationException: an escape that isn't text (a lone surrogate), found as the string is read.
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException) { return default; }
    }

    static int? Whole(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) ? n : null;

    /// Strips line breaks, control characters, and Unicode bidi/direction controls, trims whitespace,
    /// truncates to MaxTitle text elements without splitting grapheme clusters, and falls back to "Task" if empty.
    public static string CleanTitle(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return FallbackTitle;
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
            if (!IsBlockedTitleChar(c)) sb.Append(c);
        var cleaned = sb.ToString().Trim();
        if (cleaned.Length == 0) return FallbackTitle;
        var info = new StringInfo(cleaned);
        if (info.LengthInTextElements > MaxTitle)
            cleaned = info.SubstringByTextElements(0, MaxTitle).TrimEnd();
        return cleaned.Length == 0 ? FallbackTitle : cleaned;
    }

    static bool IsBlockedTitleChar(char c) =>
        c is '\r' or '\n' or '\u2028' or '\u2029' or '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')
        || char.IsControl(c);

    public static byte[] Opened() => Write(w => w.WriteString("result", "opened"));

    public static byte[] Asking() => Write(w => w.WriteString("result", "asking"));

    public static byte[] Failed(TaskError error) => Write(w => w.WriteString("error", Name(error)), ok: false);

    public static string Name(TaskError error) => error switch
    {
        TaskError.Busy => "busy",
        TaskError.Version => "version",
        TaskError.Quitting => "quitting",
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
}
