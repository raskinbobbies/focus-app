using System.Text.Json;
using System.Text.Json.Serialization;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Saving and loading split layouts. Store's records need WPF, so these mirror them: Old* are today's shapes (what an
/// older build reads and writes), New* add the fractal fields with the same attributes as Store and SavedTab.
public class SplitSaveTests
{
    record OldTab(string Kind, string? Title = null, string? Area = null);
    record OldView(string Name, List<string> Urls, Guid? Id = null, List<OldTab>? Tabs = null, bool? Parked = null);

    record NewTab(string Kind, string? Title = null, string? Area = null,
        [property: JsonConverter(typeof(SplitSave.IdJson)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Pane = null);
    record NewView(string Name, List<string> Urls, Guid? Id = null, List<NewTab>? Tabs = null, bool? Parked = null,
        [property: JsonConverter(typeof(SplitSave.LayoutJson)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SplitNode? Layout = null,
        [property: JsonConverter(typeof(SplitSave.IdJson)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? FocusedPane = null);

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    static readonly Guid P1 = new("00000000-0000-0000-0000-000000000001"), P2 = new("00000000-0000-0000-0000-000000000002"),
        P3 = new("00000000-0000-0000-0000-000000000003"), Unknown = new("00000000-0000-0000-0000-0000000000ff");
    static readonly Guid ViewId = new("10000000-0000-0000-0000-000000000000");

    /// P1 | (P2 over P3), as SplitPane builds it.
    static SplitNode ThreePanes()
    {
        var (t, _) = SplitTree.SplitPane(new Pane(P1), P1, SplitDir.Horizontal, newId: P2);
        return SplitTree.SplitPane(t, P2, SplitDir.Vertical, newId: P3).Root;
    }

    /// What Store.ToSaved does, on the mirror records.
    static NewView Save(SplitNode root, Guid focused, params (string Title, Guid Pane)[] tabs)
    {
        var (layout, f) = SplitSave.ForSave(root, focused);
        return new NewView("Work", [], ViewId,
            [.. tabs.Select(t => new NewTab("app", t.Title, "Top", SplitSave.TabPaneForSave(root, t.Pane)))], null, layout, f);
    }

    static (SplitNode Root, Guid Focused, Guid[] Panes) LoadJson(string json)
    {
        var v = JsonSerializer.Deserialize<NewView>(json)!;
        return SplitSave.Load(v.Layout, [.. (v.Tabs ?? []).Select(t => t.Pane)], v.FocusedPane);
    }

    [Fact]
    public void OnePaneSavesTheSameBytesAsToday()
    {
        var saved = Save(new Pane(P1), P1, ("Mail", P1), ("Notes", Guid.Empty));
        Assert.Null(saved.Layout);
        Assert.Null(saved.FocusedPane);
        Assert.All(saved.Tabs!, t => Assert.Null(t.Pane));
        var today = new OldView("Work", [], ViewId, [new("app", "Mail", "Top"), new("app", "Notes", "Top")]);
        Assert.Equal(JsonSerializer.Serialize(today, Indented), JsonSerializer.Serialize(saved, Indented));
    }

    [Fact]
    public void SplitsRoundTrip()
    {
        var root = SplitTree.SetRatio(ThreePanes(), "", 0.3, new DipRect(0, 0, 1600, 900));
        var json = JsonSerializer.Serialize(Save(root, P3, ("A", P1), ("B", P2), ("C", P3), ("D", P3)));
        Assert.Contains("\"Layout\":{\"d\":\"h\",\"r\":0.3,\"a\":{\"p\":\"00000000-0000-0000-0000-000000000001\"}", json);
        var (r, focused, panes) = LoadJson(json);
        Assert.Equal(root, r);
        Assert.Equal(P3, focused);
        Assert.Equal([P1, P2, P3, P3], panes);
    }

    [Fact]
    public void OldFilesLoadAsOnePaneHoldingEveryTab()
    {
        var (r, focused, panes) = LoadJson("""{"Name":"Work","Urls":[],"Tabs":[{"Kind":"app","Title":"A"},{"Kind":"web"}]}""");
        var only = Assert.Single(SplitTree.Panes(r));
        Assert.Equal(only.Id, focused);
        Assert.Equal([only.Id, only.Id], panes);
    }

    [Theory]
    [InlineData("\"junk\"")]
    [InlineData("5")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"d\":\"x\",\"r\":0.5,\"a\":{\"p\":\"00000000-0000-0000-0000-000000000001\"},\"b\":{\"p\":\"00000000-0000-0000-0000-000000000002\"}}")]
    [InlineData("{\"d\":\"h\",\"r\":0.5}")]
    public void MalformedLayoutIsOnePaneAndTheRestStillLoads(string layout)
    {
        var json = $$"""{"Name":"Work","Urls":["https://a.example/"],"Layout":{{layout}},"FocusedPane":7,"Tabs":[{"Kind":"app","Title":"A","Pane":"nope"},{"Kind":"app","Title":"B","Pane":"00000000-0000-0000-0000-000000000002"}]}""";
        var v = JsonSerializer.Deserialize<NewView>(json)!;
        Assert.Equal("Work", v.Name);
        Assert.Equal(["https://a.example/"], v.Urls);
        Assert.Null(v.FocusedPane);
        Assert.Null(v.Tabs![0].Pane);
        var (r, focused, panes) = SplitSave.Load(v.Layout, [.. v.Tabs.Select(t => t.Pane)], v.FocusedPane);
        var only = Assert.Single(SplitTree.Panes(r));
        Assert.Equal(only.Id, focused);
        Assert.Equal([only.Id, only.Id], panes);
    }

    [Fact]
    public void BadPartsOfATreeAreRepaired()
    {
        // A NaN-like ratio, a split missing a child, a pane id that isn't one.
        var (r, _, panes) = LoadJson("""{"Name":"W","Urls":[],"Layout":{"d":"v","r":"x","a":{"p":"00000000-0000-0000-0000-000000000001"},"b":{"d":"h","r":0.5,"a":{"p":"bad"}}},"Tabs":[{"Kind":"app","Pane":"00000000-0000-0000-0000-000000000001"}]}""");
        var s = Assert.IsType<Split>(r);
        Assert.Equal(SplitDir.Vertical, s.Dir);
        Assert.Equal(0.5, s.Ratio);
        Assert.Equal(new Pane(P1), s.A);
        Assert.NotEqual(Guid.Empty, Assert.IsType<Pane>(s.B).Id);
        Assert.Equal([P1], panes);
    }

    [Fact]
    public void UnknownPanesGoToTheFirstPane()
    {
        var saved = Save(ThreePanes(), P2, ("A", P2), ("B", P3));
        saved = saved with { FocusedPane = Unknown, Tabs = [saved.Tabs![0], saved.Tabs[1] with { Pane = Unknown }] };
        var (r, focused, panes) = LoadJson(JsonSerializer.Serialize(saved));
        Assert.Equal(P1, SplitTree.FirstPane(r));
        Assert.Equal(P1, focused);
        Assert.Equal([P2, P1], panes);
    }

    [Fact]
    public void SavingNamesTheFirstPaneForATabOrFocusWithNoKnownPane()
    {
        var saved = Save(ThreePanes(), Unknown, ("New", Guid.Empty), ("Gone", Unknown), ("Kept", P2));
        Assert.Equal(P1, saved.FocusedPane);
        Assert.Equal([P1, P1, P2], saved.Tabs!.Select(t => t.Pane));
    }

    [Fact]
    public void TabsOfFoldedPanesGoWhereRepairSays()
    {
        // A chain deeper than MaxDepth: the deepest split folds into its first pane.
        SplitNode deep = new Split(SplitDir.Horizontal, 0.5, new Pane(P2), new Pane(P3));
        for (var i = 0; i < SplitTree.MaxDepth; i++) deep = new Split(SplitDir.Vertical, 0.5, new Pane(Guid.NewGuid()), deep);
        deep = new Split(SplitDir.Horizontal, 0.5, new Pane(P1), deep);
        var json = JsonSerializer.Serialize(new NewView("W", [], Tabs: [new("app", Pane: P3), new("app", Pane: P1)], Layout: deep, FocusedPane: P3));
        var (r, focused, panes) = LoadJson(json);
        Assert.False(SplitTree.Contains(r, P3));
        var to = SplitTree.Repair(deep).Moved[P3];
        Assert.True(SplitTree.Contains(r, to));
        Assert.Equal(to, focused);
        Assert.Equal([to, P1], panes);
    }

    [Fact]
    public void OlderBuildsReadASplitFileAndKeepEveryTab()
    {
        var json = JsonSerializer.Serialize(Save(ThreePanes(), P2, ("A", P1), ("B", P3)), Indented);
        var old = JsonSerializer.Deserialize<OldView>(json)!;
        Assert.Equal(["A", "B"], old.Tabs!.Select(t => t.Title));
    }

    [Fact]
    public void WritingNeverThrowsOnABadTree()
    {
        var bad = new Split(SplitDir.Horizontal, double.NaN, new Pane(P1), null!);
        var json = JsonSerializer.Serialize(new NewView("W", [], Layout: bad));
        Assert.Contains("\"r\":0.5", json);
        Assert.Equal(new Pane(P1), LoadJson(json).Root);
    }

    [Fact]
    public void LateViewsMergeKeepsTheSplitFields()
    {
        // My "Shared" holds the live window; the late one's window is gone, so it is dropped from the late view,
        // which is rebuilt with its other tabs: the layout, focused pane and tab panes must come along.
        static AppWindowKey? Key(NewTab t) => new("x.exe", "Cls", t.Title, t.Area == "Left" ? 2 : 1, 1, 1);
        var late = Save(ThreePanes(), P3, ("Shared", P1), ("Other", P3)) with { Id = Guid.NewGuid() };
        var mine = new NewView("Mine", [], ViewId, [new("app", "Shared", "Left")]);
        var merged = LateViews.Merge([mine], [late], v => v.Id, _ => false, v => v.Tabs ?? [],
            (v, tabs) => v with { Tabs = tabs }, Key, _ => false);
        Assert.Equal(2, merged.Count);
        Assert.Single(merged[0].Tabs!);
        var kept = merged[1];
        Assert.NotSame(late, kept);
        Assert.Equal(late.Layout, kept.Layout);
        Assert.Equal(P3, kept.FocusedPane);
        Assert.Equal([P3], kept.Tabs!.Select(t => t.Pane));
        Assert.Contains("\"Layout\":{\"d\":\"h\"", JsonSerializer.Serialize(kept));
    }
}
