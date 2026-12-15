using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusApp;

/// Saving and loading a view's split layout (fractal PR 2). Pure: no WPF, no Win32, no files.
/// A view with one pane saves nothing new, so its part of workspaces.json stays byte for byte what it was, and older
/// builds read every file (they skip the new fields, and keep all tabs, but lose the splits on their next save).
public static class SplitSave
{
    /// Whether the view's layout, its tabs' panes and its focused pane are written: only with two or more panes.
    public static bool Writes(SplitNode root) => SplitTree.Panes(root).Skip(1).Any();

    /// What a save writes for a view: the tree and focused pane, or nulls for one pane.
    public static (SplitNode? Layout, Guid? FocusedPane) ForSave(SplitNode root, Guid focused) =>
        Writes(root) ? (root, PaneIn(root, focused)) : (null, null);

    /// What a save writes as a tab's pane: its own when the tree has it, else the first pane; null for one pane.
    public static Guid? TabPaneForSave(SplitNode root, Guid paneId) => Writes(root) ? PaneIn(root, paneId) : null;

    public static Guid PaneIn(SplitNode root, Guid id) => SplitTree.Contains(root, id) ? id : SplitTree.FirstPane(root);

    /// Builds a view's layout from what was read. Missing or malformed: one pane holding every tab. The tree goes
    /// through Repair; a tab whose pane was folded goes where Repair says, and one naming no pane (or an unknown
    /// one) goes to the first pane. The focused pane follows the same rule.
    public static (SplitNode Root, Guid FocusedPane, Guid[] TabPanes) Load(SplitNode? saved, IReadOnlyList<Guid?> tabPanes,
        Guid? focused)
    {
        var r = SplitTree.Repair(saved);
        return (r.Root, r.PaneFor(focused ?? Guid.Empty), [.. tabPanes.Select(p => r.PaneFor(p ?? Guid.Empty))]);
    }

    /// Reads and writes a tree as {"d":"h","r":0.5,"a":{…},"b":{…}} or {"p":"<guid>"}. Never throws on a bad
    /// shape: a node it can't read is null (Repair fixes a split missing a child; a missing root is one pane).
    public sealed class LayoutJson : JsonConverter<SplitNode?>
    {
        public override bool HandleNull => true;

        public override SplitNode? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader); // consumes the whole value either way
            return Node(doc.RootElement);
        }

        static SplitNode? Node(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            if (e.TryGetProperty("p", out var p))
                return p.ValueKind == JsonValueKind.String && Guid.TryParse(p.GetString(), out var id) ? new Pane(id) : new Pane(Guid.Empty);
            if (!e.TryGetProperty("d", out var d) || d.ValueKind != JsonValueKind.String) return null;
            SplitDir? dir = d.GetString() switch { "h" => SplitDir.Horizontal, "v" => SplitDir.Vertical, _ => null };
            if (dir == null) return null;
            var ratio = e.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetDouble(out var v) ? v : double.NaN;
            SplitNode? Child(string name) => e.TryGetProperty(name, out var c) ? Node(c) : null;
            var a = Child("a");
            var b = Child("b");
            if (a == null && b == null) return null;
            return new Split(dir.Value, ratio, a!, b!); // Repair replaces a split missing a child by the other
        }

        public override void Write(Utf8JsonWriter writer, SplitNode? value, JsonSerializerOptions options)
        {
            switch (value)
            {
                case Pane p:
                    writer.WriteStartObject();
                    writer.WriteString("p", p.Id);
                    writer.WriteEndObject();
                    break;
                case Split s:
                    writer.WriteStartObject();
                    writer.WriteString("d", s.Dir == SplitDir.Vertical ? "v" : "h");
                    writer.WriteNumber("r", double.IsFinite(s.Ratio) ? s.Ratio : 0.5); // JSON has no NaN
                    writer.WritePropertyName("a");
                    Write(writer, s.A, options);
                    writer.WritePropertyName("b");
                    Write(writer, s.B, options);
                    writer.WriteEndObject();
                    break;
                default:
                    writer.WriteNullValue();
                    break;
            }
        }
    }

    /// Reads a pane id, or null when the value isn't one.
    public sealed class IdJson : JsonConverter<Guid?>
    {
        public override bool HandleNull => true;

        public override Guid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return doc.RootElement.ValueKind == JsonValueKind.String && Guid.TryParse(doc.RootElement.GetString(), out var id) ? id : null;
        }

        public override void Write(Utf8JsonWriter writer, Guid? value, JsonSerializerOptions options)
        {
            if (value is { } id) writer.WriteStringValue(id);
            else writer.WriteNullValue();
        }
    }
}
