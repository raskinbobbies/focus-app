using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FocusApp;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskLinksTests
{
    static string Id(int n) => n.ToString("x32");

    // ── NormalizeId, Link, ForgetAll, Deduplicate, FilterForRestore ──

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", "0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", "0123456789abcdef0123456789abcdef")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", null)]
    [InlineData(" 0123456789abcdef0123456789abcdef", null)]
    [InlineData("0123456789abcdef0123456789abcdeg", null)]
    [InlineData("0123456789abcdef0123456789abcde", null)]
    public void Normalizes_valid_32_hex_ids_only(string? raw, string? expected) =>
        Assert.Equal(expected, TaskLinks.NormalizeId(raw));

    [Fact]
    public void Link_moves_task_across_views_and_enforces_cap()
    {
        var a = new List<string> { Id(1), Id(2) };
        var b = new List<string> { Id(3) };
        List<List<string>> all = [a, b];

        Assert.True(TaskLinks.Link(all, b, Id(1).ToUpperInvariant()));
        Assert.Equal([Id(2)], a);
        Assert.Equal([Id(3), Id(1)], b);
        // Re-linking to same view does not duplicate.
        Assert.True(TaskLinks.Link(all, b, Id(1)));
        Assert.Equal([Id(3), Id(1)], b);
        // Invalid id is ignored.
        Assert.False(TaskLinks.Link(all, b, "bad"));
        Assert.Equal([Id(3), Id(1)], b);

        // Cap at MaxLinksPerView (50): drops oldest, keeps most recent.
        for (var i = 10; i < 70; i++) Assert.True(TaskLinks.Link(all, b, Id(i)));
        Assert.Equal(TaskLinks.MaxLinksPerView, b.Count);
        Assert.Equal(Id(20), b[0]);
        Assert.Equal(Id(69), b[^1]);
    }

    [Fact]
    public void ForgetAll_clears_links()
    {
        var list = new List<string> { Id(1), Id(2) };
        TaskLinks.ForgetAll(list);
        Assert.Empty(list);
    }

    [Fact]
    public void Deduplicate_cleans_invalid_first_view_wins_and_caps()
    {
        var first = new List<string> { "bad", Id(1).ToUpperInvariant(), Id(1), Id(2) };
        var second = new List<string> { Id(2), Id(3), "nope", Id(3) };
        var overCap = Enumerable.Range(100, 60).Select(Id).ToList();
        TaskLinks.Deduplicate([first, second, overCap]);
        Assert.Equal([Id(1), Id(2)], first);
        Assert.Equal([Id(3)], second);
        Assert.Equal(TaskLinks.MaxLinksPerView, overCap.Count);
        Assert.Equal(Id(110), overCap[0]);
        Assert.Equal(Id(159), overCap[^1]);
    }

    [Fact]
    public void FilterForRestore_drops_ids_taken_by_other_views_invalid_and_over_cap()
    {
        List<IReadOnlyList<string>> current = [[Id(1), Id(2)]];
        var saved = new List<string> { Id(1), "bad", Id(3).ToUpperInvariant(), Id(3), Id(4) };
        Assert.Equal([Id(3), Id(4)], TaskLinks.FilterForRestore(current, saved));
        var many = Enumerable.Range(10, 60).Select(Id).ToList();
        var filtered = TaskLinks.FilterForRestore(current, many);
        Assert.Equal(TaskLinks.MaxLinksPerView, filtered.Count);
        Assert.Equal(Id(20), filtered[0]);
        Assert.Equal(Id(69), filtered[^1]);
    }

    [Fact]
    public void CategoryNameOf_uses_neutral_name_while_named_from_task()
    {
        var viewId = new Guid("3f9a21c0-1111-2222-3333-444444444444");
        Assert.Equal("Task 3f9a21c0", TaskLinks.CategoryNameOf(viewId, "Secret Q3 plan", namedFromTask: true));
        Assert.Equal("Client X", TaskLinks.CategoryNameOf(viewId, "Client X", namedFromTask: false));
    }

    // ── SavedWorkspace JSON round-trip and Lenient survival (mirroring Store.SavedWorkspace) ──

    sealed class Lenient<T> : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            try { return doc.RootElement.Deserialize<T>(); }
            catch (JsonException) { return default; }
        }
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value);
    }

    record OldSaved(string Name, List<string> Urls, Guid? Id = null);
    record NewSaved(string Name, List<string> Urls, Guid? Id = null,
        [property: JsonConverter(typeof(Lenient<List<string>?>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? LinkedTasks = null,
        [property: JsonConverter(typeof(Lenient<bool?>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NamedFromTask = null);

    [Fact]
    public void SavedWorkspace_omits_null_task_fields_and_roundtrips_task_views()
    {
        var id = new Guid("10000000-0000-0000-0000-000000000000");
        var normal = new NewSaved("Work", [], id, TaskLinks.LinksForSave([]), TaskLinks.NamedFromTaskForSave(false));
        Assert.Equal(JsonSerializer.Serialize(new OldSaved("Work", [], id)), JsonSerializer.Serialize(normal));

        var linked = new NewSaved("Q3 report", [], id, TaskLinks.LinksForSave([Id(1), Id(2)]), TaskLinks.NamedFromTaskForSave(true));
        var json = JsonSerializer.Serialize(linked);
        Assert.Contains("\"LinkedTasks\"", json);
        Assert.Contains("\"NamedFromTask\":true", json);
        var back = JsonSerializer.Deserialize<NewSaved>(json)!;
        Assert.Equal([Id(1), Id(2)], back.LinkedTasks);
        Assert.True(back.NamedFromTask);
    }

    [Theory]
    [InlineData("""{"Name":"Work","Urls":[],"LinkedTasks":123,"NamedFromTask":"yes"}""")]
    [InlineData("""{"Name":"Work","Urls":[],"LinkedTasks":"bad","NamedFromTask":1}""")]
    [InlineData("""{"Name":"Work","Urls":[],"LinkedTasks":{"a":1},"NamedFromTask":[]}""")]
    [InlineData("""{"Name":"Work","Urls":[],"LinkedTasks":[1,2],"NamedFromTask":{}}""")]
    public void Lenient_survives_wrong_json_types_without_losing_view(string json)
    {
        var back = JsonSerializer.Deserialize<NewSaved>(json)!;
        Assert.Equal("Work", back.Name);
        Assert.Null(back.LinkedTasks);
        Assert.Null(back.NamedFromTask);
    }

    // ── Auto-close and UntouchedDefault rules ──

    [Fact]
    public void Linked_view_is_never_auto_closed_and_never_untouched_default()
    {
        Assert.True(TaskLinks.CanAutoClose(tabCount: 0, viewCount: 2, linkedTaskCount: 0));
        Assert.False(TaskLinks.CanAutoClose(tabCount: 0, viewCount: 2, linkedTaskCount: 1));
        Assert.False(TaskLinks.CanAutoClose(tabCount: 1, viewCount: 2, linkedTaskCount: 0));
        Assert.False(TaskLinks.CanAutoClose(tabCount: 0, viewCount: 1, linkedTaskCount: 0));

        Assert.True(TaskLinks.IsUntouchedDefault(isDefaultView: true, "General", tabCount: 0, linkedTaskCount: 0));
        Assert.False(TaskLinks.IsUntouchedDefault(isDefaultView: true, "General", tabCount: 0, linkedTaskCount: 1));
        Assert.False(TaskLinks.IsUntouchedDefault(isDefaultView: true, "Renamed", tabCount: 0, linkedTaskCount: 0));
    }

    // ── Source wiring checks (Models, ViewManager, ViewManager.Outlook) ──

    [Fact]
    public void Models_clears_NamedFromTask_before_OnChanged_and_persists_leniently()
    {
        var models = SourceText.Read("Models.cs");
        var nameProp = SourceText.Body(models, "public string Name {");
        var clearAt = nameProp.IndexOf("NamedFromTask = false;", StringComparison.Ordinal);
        var notifyAt = nameProp.IndexOf("OnChanged();", StringComparison.Ordinal);
        Assert.True(clearAt > 0 && clearAt < notifyAt);

        Assert.Contains("[property: JsonConverter(typeof(Lenient<List<string>?>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? LinkedTasks = null", models);
        Assert.Contains("[property: JsonConverter(typeof(Lenient<bool?>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NamedFromTask = null", models);
        Assert.Contains("TaskLinks.Deduplicate(list);", SourceText.Body(models, "FromSaved(SavedState? s)"));
        Assert.Contains("TaskLinks.IsUntouchedDefault(ReferenceEquals(w, _defaultView), w.Name, w.Tabs.Count, w.LinkedTasks.Count)", models);
    }

    [Fact]
    public void ViewManager_wires_auto_close_undo_and_add_order()
    {
        var vm = SourceText.Read("ViewManager.cs");
        Assert.Contains("TaskLinks.CanAutoClose(ws.Tabs.Count, Views.Count, ws.LinkedTasks.Count)", SourceText.Body(vm, "void AutoClose("));

        var add = SourceText.Body(vm, "public Workspace AddWorkspace(string name, bool namedFromTask = false)");
        var setAdd = add.IndexOf("ws.NamedFromTask = namedFromTask;", StringComparison.Ordinal);
        var insertAdd = add.IndexOf("Views.Add(ws);", StringComparison.Ordinal);
        Assert.True(setAdd > 0 && setAdd < insertAdd);

        var close = SourceText.Body(vm, "void CloseWithUndo(");
        Assert.Contains("ws.LinkedTasks.ToList(), ws.NamedFromTask", close);

        var restore = SourceText.Body(vm, "void Restore(ClosedView c)");
        var setRestore = restore.IndexOf("NamedFromTask = c.NamedFromTask", StringComparison.Ordinal);
        var filterRestore = restore.IndexOf("TaskLinks.FilterForRestore(Views, c.LinkedTasks)", StringComparison.Ordinal);
        var insertRestore = restore.IndexOf("Views.Insert(", StringComparison.Ordinal);
        Assert.True(setRestore > 0 && setRestore < insertRestore);
        Assert.True(filterRestore > 0 && filterRestore < insertRestore);
    }

    [Fact]
    public void Outlook_uses_CategoryNameOf_at_all_four_category_sites()
    {
        var outlook = SourceText.Read("ViewManager.Outlook.cs");
        Assert.Equal(4, Regex.Matches(outlook, @"TaskLinks\.CategoryNameOf\(ws\)").Count);
        Assert.DoesNotMatch(@"(Ensure|Rename)CategoryAsync\([^;]*\bws\.Name\b", outlook);
    }
}
