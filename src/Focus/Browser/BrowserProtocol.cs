using System.IO;
using System.Text;
using System.Text.Json;

namespace FocusApp.Browser;

public enum BrowserOp { Views, Begin, Complete, Cancel }

/// Why a request failed. The extension gets the name in kebab case ("view-gone"); docs/BRAVE_EXTENSION.md has
/// the list and what each means.
public enum MoveError
{
    None, Version, Quitting, Busy, ViewGone, ViewClosed, ShowingAll, BrowserRefused, UnknownMove, Cancelled,
    NotFound, Ambiguous, WindowRefused, JoinFailed, Unknown,
}

/// View: the view to move to, null for a new one (Begin only). Move: the one-time id (Complete and Cancel only).
public sealed record BrowserRequest(int Id, BrowserOp Op, Guid? View = null, string? Move = null);

/// The messages between the Brave extension and Focus (docs/BRAVE_EXTENSION.md). Read and written by hand,
/// property by property: nothing is deserialised into objects, and anything not listed there is refused.
public static class BrowserProtocol
{
    public const int Version = 1;
    /// In bytes. Every request fits in a few hundred; a longer one is refused unread.
    public const int MaxRequest = 4 * 1024;
    /// What every reply fits in; far below the browser's own limit of 1 MiB.
    public const int MaxReply = 64 * 1024;
    public const int MaxViews = 50, MaxName = 100;

    /// The request; or no request and Version (another protocol version: answered, with Id); or no request and
    /// None for anything malformed (never answered: the caller closes the connection).
    public static (BrowserRequest? Request, int Id, MoveError Error) Read(byte[] message)
    {
        try
        {
            if (message.Length > MaxRequest) return default;
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(message);
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 1, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            if (!root.TryGetProperty("id", out var idEl) || Whole(idEl) is not (> 0 and var id)) return default;
            if (!root.TryGetProperty("v", out var v) || Whole(v) is not { } version) return default;
            if (version != Version) return (null, id, MoveError.Version);
            string? op = null, view = null, move = null;
            foreach (var p in root.EnumerateObject())
                switch (p.Name)
                {
                    case "v" or "id": break;
                    case "op" when p.Value.ValueKind == JsonValueKind.String: op = p.Value.GetString(); break;
                    case "view" when p.Value.ValueKind == JsonValueKind.String: view = p.Value.GetString(); break;
                    case "move" when p.Value.ValueKind == JsonValueKind.String: move = p.Value.GetString(); break;
                    default: return default;
                }
            BrowserRequest? r = (op, view, move) switch
            {
                ("views", null, null) => new(id, BrowserOp.Views),
                ("begin", "new", null) => new(id, BrowserOp.Begin),
                ("begin", { } g, null) when IsViewId(g) && Guid.TryParseExact(g, "N", out var guid) => new(id, BrowserOp.Begin, guid),
                ("complete", null, { } m) when IsMoveId(m) => new(id, BrowserOp.Complete, Move: m),
                ("cancel", null, { } m) when IsMoveId(m) => new(id, BrowserOp.Cancel, Move: m),
                _ => null,
            };
            return r == null ? default : (r, id, MoveError.None);
        }
        // InvalidOperationException: an escape that isn't text (a lone surrogate), found as the string is read.
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException) { return default; }
    }

    static int? Whole(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) ? n : null;

    /// TryParseExact alone also takes spaces around the digits.
    static bool IsViewId(string s) => s.Length == 32 && s.All(char.IsAsciiHexDigit);

    static bool IsMoveId(string s) => s.Length == 32 && s.All(char.IsAsciiHexDigitLower);

    /// The first MaxViews views, their names cut to MaxName.
    public static byte[] Views(int id, IEnumerable<(Guid Id, string Name, string? Colour)> views) => Write(id, w =>
    {
        w.WriteStartArray("views");
        foreach (var v in views.Take(MaxViews))
        {
            w.WriteStartObject();
            w.WriteString("id", v.Id.ToString("N"));
            w.WriteString("name", Cut(v.Name));
            if (v.Colour is { Length: <= 32 } colour) w.WriteString("colour", colour);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    });

    public static byte[] Begun(int id, string move) => Write(id, w => w.WriteString("move", move));

    public static byte[] Done(int id) => Write(id, _ => { });

    public static byte[] Failed(int id, MoveError error) => Write(id, w => w.WriteString("error", Name(error)), ok: false);

    public static string Name(MoveError error) => JsonNamingPolicy.KebabCaseLower.ConvertName(error.ToString());

    /// Never splits a surrogate pair (an emoji).
    static string Cut(string s) =>
        s.Length <= MaxName ? s : s[..(char.IsHighSurrogate(s[MaxName - 1]) ? MaxName - 1 : MaxName)];

    static byte[] Write(int id, Action<Utf8JsonWriter> body, bool ok = true)
    {
        using var to = new MemoryStream();
        using (var w = new Utf8JsonWriter(to))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", ok);
            body(w);
            w.WriteEndObject();
        }
        return to.ToArray();
    }
}
