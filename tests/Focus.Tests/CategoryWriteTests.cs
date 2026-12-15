using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp.Outlook;
using Xunit;

namespace Focus.Tests;

/// "Let Focus change Outlook categories": off, no category write reaches Outlook; on, the same writes as before.
/// Fakes and source text only: no test touches Outlook.
public class CategoryWriteTests
{
    // ── The list arithmetic (main's SetCategory rules, moved into CategoryWriteRule) ──

    /// Main's SetCategory list code, copied as it was, to compare against.
    static string? MainEdit(string? current, string cat, bool add, string? replacement)
    {
        var list = (current ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        bool has = list.RemoveAll(c => string.Equals(c, cat, StringComparison.OrdinalIgnoreCase)) > 0;
        if (add && has) return null;
        if (add) list.Add(cat);
        else if (has && replacement != null) list.Add(replacement);
        else if (!has) return null;
        return string.Join(", ", list.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null, "Focus: A", true, null)]
    [InlineData("", "Focus: A", true, null)]
    [InlineData("Red, Focus: A", "Focus: A", true, null)]            // already tagged: no change
    [InlineData("Red", "Focus: A", true, null)]
    [InlineData(" red ;; Blue , ,focus: a, Red", "Focus: A", false, null)] // spaces, empty entries, mixed case
    [InlineData("Red, Blue", "Focus: A", false, null)]               // not tagged: no change
    [InlineData("Red, focus: a, RED", "Focus: A", false, "Focus: B")] // replace, duplicates dropped
    [InlineData("Red", "Focus: A", false, "Focus: B")]               // nothing to replace: no change
    [InlineData("Focus: B, Focus: A", "Focus: A", false, "focus: b")]
    public void EditMatchesMain(string? current, string cat, bool add, string? replacement) =>
        Assert.Equal(MainEdit(current, cat, add, replacement), CategoryWriteRule.Edit(current, cat, add, replacement));

    [Fact]
    public void EditExamples()
    {
        Assert.Equal("Red, Focus: A", CategoryWriteRule.Edit("Red", "Focus: A", true));
        Assert.Null(CategoryWriteRule.Edit("red, FOCUS: A", "Focus: A", true));
        Assert.Equal("Red, Blue", CategoryWriteRule.Edit(" Red ; focus: a ;, Blue", "Focus: A", false));
        Assert.Equal("Red, Focus: B", CategoryWriteRule.Edit("Red, Focus: A, red", "Focus: A", false, "Focus: B"));
        Assert.Equal(["a", "b"], CategoryWriteRule.Split(" a ;, b,"));
    }

    // ── The one write: CategoryWriter.Apply with a fake item ──

    sealed class FakeItem(string? categories, bool savesOnChange) : ICategoryItem
    {
        public readonly List<string> Calls = [];
        string? _categories = categories;
        public string? Categories
        {
            get { Calls.Add("get"); return _categories; }
            set { Calls.Add("set " + value); _categories = value; }
        }
        public bool SavesOnChange { get { Calls.Add("class/sent"); return savesOnChange; } }
        public void Save() => Calls.Add("save");
    }

    public static TheoryData<string?, string, bool, string?, bool, bool> Ops => new()
    {
        { "Red", "Focus: A", true, null, false, true },          // tag a received email
        { "Red", "Focus: A", true, null, false, false },         // tag a compose window (in memory)
        { "Red", "Focus: A", true, null, true, false },          // a dragged draft (saveUnsent)
        { "Red, Focus: A", "Focus: A", false, null, false, true },  // untag
        { "Focus: A", "Focus: A", false, "Focus: B", false, true }, // rename retag
        { "Focus: A", "Focus: A", true, null, false, true },     // already tagged
    };

    [Theory]
    [MemberData(nameof(Ops))]
    public void OffTouchesNothing(string? current, string cat, bool add, string? replacement, bool saveUnsent, bool saves)
    {
        var item = new FakeItem(current, saves);
        Assert.False(CategoryWriter.Apply(false, item, cat, add, replacement, saveUnsent));
        Assert.Empty(item.Calls); // not even read
    }

    [Theory]
    [MemberData(nameof(Ops))]
    public void OnWritesAsMainDid(string? current, string cat, bool add, string? replacement, bool saveUnsent, bool saves)
    {
        var item = new FakeItem(current, saves);
        var next = MainEdit(current, cat, add, replacement);
        Assert.Equal(next != null, CategoryWriter.Apply(true, item, cat, add, replacement, saveUnsent));
        var expected = new List<string> { "get" };
        if (next != null)
        {
            expected.Add("set " + next);
            if (!saveUnsent) expected.Add("class/sent"); // read after the set, as main did
            if (saveUnsent || saves) expected.Add("save");
        }
        Assert.Equal(expected, item.Calls);
    }

    // ── Messages ──

    [Fact]
    public void OffMessagesNameSettingsAndCount()
    {
        string[] all = [CategoryWriteRule.DropOff(0), CategoryWriteRule.DropOff(1), CategoryWriteRule.DropOff(3), CategoryWriteRule.RemoveOff];
        Assert.All(all, m => Assert.Contains("Settings", m));
        Assert.Contains("can't be added", CategoryWriteRule.DropOff(0));
        Assert.StartsWith("Stopped after 1 email:", CategoryWriteRule.DropOff(1));
        Assert.StartsWith("Stopped after 3 emails:", CategoryWriteRule.DropOff(3));
        var closing = new Regex(@"\b(close|fix|resolve)[sd]?\b\W*#?\d", RegexOptions.IgnoreCase);
        Assert.All(all, m => Assert.DoesNotMatch(closing, m));
    }

    // ── Source text: every write site is gated, and no new one appears unreviewed ──

    static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src");
    static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Src(), .. parts])).ReplaceLineEndings("\n");
    static string Os => Read("Focus", "Outlook", "OutlookService.cs");

    /// The text from `start` to its matching closing brace (or ");" for a one-line lambda).
    static string Body(string code, string start)
    {
        int at = code.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at >= 0, "not found: " + start);
        int open = code.IndexOf('{', at), depth = 0;
        for (int i = open; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return code[at..(i + 1)];
        }
        throw new InvalidOperationException("unbalanced: " + start);
    }

    static int Count(string code, string pattern) => Regex.Matches(code, pattern).Count;

    [Theory]
    [InlineData(@"\.Categories\s*=(?!=)", 1)]
    [InlineData(@"\.Name\s*=(?!=)", 1)]
    [InlineData(@"\.Color\s*=(?!=)", 2)]
    [InlineData(@"\.UnRead\s*=(?!=)", 0)]
    [InlineData(@"\.Save\(", 1)]
    [InlineData(@"\.SaveAs\(", 0)]
    [InlineData(@"\.Delete\(", 0)]
    [InlineData(@"\.Move\(", 0)]
    [InlineData(@"\.Send\(", 0)]
    [InlineData(@"\.Close\(", 0)]
    [InlineData(@"\.SetProperty\(", 0)]
    [InlineData(@"\.ClearConversationCategories\(", 0)]
    [InlineData(@"\.MarkAsTask\(", 0)]
    [InlineData(@"Categories\.Add\(", 0)]
    [InlineData(@"cats\.Add\(", 1)]
    [InlineData(@"Categories\.Remove\(", 0)]
    [InlineData(@"\.Display\(", 1)]
    [InlineData(@"\.(Copy|Forward|Reply|ReplyAll|PrintOut)\(", 0)]
    public void OutlookWriteCallsArePinned(string pattern, int count)
    {
        var code = Os + Read("Focus", "Outlook", "OutlookCom.cs") + Read("Focus", "Outlook", "OutlookSelftest.cs");
        Assert.Equal(count, Count(code, pattern));
    }

    [Fact]
    public void TheOneItemWriteIsInComItemAndCategoryWriter()
    {
        var com = Body(Os, "sealed class ComItem(");
        Assert.Equal(1, Count(com, @"\.Categories\s*=(?!=)"));
        Assert.Equal(1, Count(com, @"\.Save\("));
        var rule = Read("Focus", "Outlook", "CategoryWriteRule.cs");
        Assert.Equal(1, Count(rule, @"\.Categories\s*=(?!=)"));
        Assert.Equal(1, Count(rule, @"\.Save\(\)"));
        Assert.Contains("if (!writesOn) return false;", Body(rule, "public static bool Apply("));
    }

    [Fact]
    public void SetCategoryHasSevenCallersAndChecksTheGate()
    {
        Assert.Equal(8, Count(Os, @"SetCategory\(")); // 7 calls (a move's two writes are one loop) and the declaration
        Assert.Contains("void SetCategory(dynamic item, string cat, bool add, string? replacement = null, bool saveUnsent = false) =>\n        CategoryWriter.Apply(_categoryWrites,", Os);
    }

    [Fact]
    public void ComCodeLivesOnlyInKnownFiles()
    {
        var files = Directory.EnumerateFiles(Src(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bdynamic\b"))
            .Select(f => Path.GetFileName(f)).Order().ToArray();
        Assert.Equal(["OfficeDocs.cs", "OutlookService.cs"], files);
    }

    [Fact]
    public void EachWriteSiteChecksTheGateFirst()
    {
        var os = Os;
        Assert.StartsWith("void EnsureMaster(string cat, int colour)\n    {\n        if (!_categoryWrites) return;", Body(os, "void EnsureMaster("));
        var rename = Body(os, "public Task<string> RenameCategoryAsync(");
        Assert.True(rename.IndexOf("if (!_categoryWrites) return CategoryOf(viewId);") is var g && g > 0
            && g < rename.IndexOf("Session.Categories", StringComparison.Ordinal));
        foreach (var call in new[] { "public Task TagAsync(", "public Task UntagAsync(" })
        {
            var b = Body(os, call);
            Assert.True(b.IndexOf("if (!_categoryWrites) throw new CategoryWritesOff();") is var t && t > 0
                && t < b.IndexOf("WithItem(", StringComparison.Ordinal), call);
        }
        var drop = Body(os, "public Task<DropResult> TagSelectionAsync(");
        Assert.True(drop.IndexOf("if (!_categoryWrites) { Finish(new DropResult(0, 0, 0, false, Off: true), null); return; }") is var d0 && d0 > 0
            && d0 < drop.IndexOf("ActiveExplorer()", StringComparison.Ordinal));
        Assert.Contains("{\n                            // Switched off mid-drag: stop before this item.\n                            if (!_categoryWrites) { Finish(new DropResult(tagged, elsewhere, n, false, Off: true), null); return; }\n                            dynamic it = sel!.Item(next);", drop);
        var add = Body(os, "void OnInboxItemAdd(");
        Assert.True(add.IndexOf("if (!_categoryWrites) return;") is var a && a > 0
            && a < add.IndexOf("MatchRule(", StringComparison.Ordinal) && a < add.IndexOf("SetCategory(", StringComparison.Ordinal));
        var inline = Body(os, "void OnInlineResponse(");
        Assert.True(inline.IndexOf("if (!AutoTagReplies || !_categoryWrites) return;") is var i && i > 0
            && i < inline.IndexOf("SetCategory(", StringComparison.Ordinal));
    }

    [Fact]
    public void TagInspectorKeepsTheIdsWhenOff() // M1: off never costs a tab its ids, even mid-call
    {
        var tag = Body(Os, "public Task<InspectorItem?> TagInspectorAsync(");
        Assert.DoesNotContain("CategoryWritesOff", tag);
        var gate = tag.IndexOf("if (_categoryWrites)", StringComparison.Ordinal);
        var writes = Body(tag[gate..], "if (_categoryWrites)");
        Assert.Equal(1, Count(writes, @"SetCategory\("));
        Assert.Contains("foreach (var (c, add) in CategoryWriteRule.MoveSteps(from, CategoryOf(viewId))) SetCategory(item, c, add);", writes);
        Assert.Contains("Remember(item, viewId);", writes);
        Assert.Equal(1, Count(tag, @"SetCategory\(")); // none outside the gate
        Assert.Contains("return (InspectorItem?)ReadIds(item);", tag[(gate + writes.Length)..]); // after the gate, either way
    }

    [Fact]
    public void IdReadsWriteNothing()
    {
        foreach (var b in new[] { Body(Os, "public Task<InspectorItem?> InspectorIdsAsync("), Body(Os, "static InspectorItem ReadIds(") })
        {
            Assert.DoesNotContain("SetCategory", b);
            Assert.DoesNotContain("Remember", b);
            Assert.DoesNotContain(".Save", b);
            // The only assignments are to locals.
            foreach (Match m in Regex.Matches(b, @"(\S+)\s*(?<![=!<>])=(?![=>])"))
                Assert.Contains(m.Groups[1].Value, new[] { "insp", "item", "compose", "parent" });
        }
    }

    [Fact]
    public void TheGateStartsOffAndIsSetBeforeTheFirstEnsure()
    {
        Assert.Contains("volatile bool _categoryWrites;", Os); // no initializer: false
        var vo = Read("Focus", "ViewManager.Outlook.cs");
        var start = Body(vo, "void StartOutlook()");
        Assert.True(start.IndexOf("{ CategoryWrites = CategoryWritesOn };") is var s && s > 0
            && s < start.IndexOf("Ensure(svc, ws)", StringComparison.Ordinal));
        var sel = Read("Focus", "Outlook", "OutlookSelftest.cs");
        Assert.True(sel.IndexOf("{ CategoryWrites = Settings.Current.ChangeOutlookCategories };") is var t && t > 0
            && t < sel.IndexOf("svc.EnsureCategoryAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void RemoveFromViewChecksOffBeforeTheRowGoes() // L3
    {
        var remove = Body(Read("Focus", "ViewManager.Outlook.cs"), "public async void RemoveMail(");
        var off = remove.IndexOf("if (!CategoryWritesOn) { HostWindowOf(ws)?.ShowCategoryOffToast(CategoryWriteRule.RemoveOff); return; }", StringComparison.Ordinal);
        Assert.True(off > 0);
        Assert.True(off < remove.IndexOf("ForgetNewMail(", StringComparison.Ordinal));
        Assert.True(off < remove.IndexOf("SetMail(", StringComparison.Ordinal));
    }

    /// Review L1: any new member assignment in OutlookService.cs (a COM property write of any kind, `+=` too)
    /// fails here until reviewed. 23 on main and with this switch.
    [Fact]
    public void OutlookServiceAssignmentsArePinned() =>
        Assert.Equal(23, Count(Os, @"\.\w+\s*[-+|&]?=(?![=>])"));

    // ── A rename's retag loop and the switch going off during it (review R1) ──

    [Fact]
    public void RetagStopsBeforeTheNextItemOnceOff()
    {
        bool on = true;
        var done = new List<int>();
        bool all = CategoryWriteRule.RetagWhileOn([1, 2, 3, 4], () => on, m => { done.Add(m); if (m == 2) on = false; });
        Assert.False(all);
        Assert.Equal([1, 2], done); // no write starts after the switch-off
        Assert.True(CategoryWriteRule.RetagWhileOn([3, 4], () => true, done.Add)); // the owed rest, back on
        Assert.Equal([1, 2, 3, 4], done);
        Assert.False(CategoryWriteRule.RetagWhileOn([1], () => false, _ => Assert.Fail("wrote while off")));
        Assert.True(CategoryWriteRule.RetagWhileOn(Array.Empty<int>(), () => false, _ => { }));
    }

    [Theory]
    [InlineData(null, "Focus: B", null)]
    [InlineData("Focus: A", "Focus: B", "Focus: A")]
    [InlineData("focus: b", "Focus: B", null)] // back on the same category: nothing owed
    public void PendingRetagIsOwedOnlyForAnotherCategory(string? from, string current, string? owed) =>
        Assert.Equal(owed, CategoryWriteRule.PendingRetag(from, current));

    [Fact]
    public void RenameChecksTheGateBeforeTheMasterAndEachItem()
    {
        var os = Os;
        var rename = Body(os, "public Task<string> RenameCategoryAsync(");
        // A gate check right before the master list is read and renamed.
        int gate = rename.IndexOf("if (!_categoryWrites) throw new CategoryWritesOff();\n            dynamic cats = Session.Categories;", StringComparison.Ordinal);
        Assert.True(gate > 0 && gate < rename.IndexOf("master!.Name = cat;", StringComparison.Ordinal));
        // The owed retag runs before anything else changes; stopped again, the maps stay.
        int owed = rename.IndexOf("_retagFrom.TryGetValue(viewId, out var from)", StringComparison.Ordinal);
        Assert.True(owed > rename.IndexOf("if (!_categoryWrites) return CategoryOf(viewId);", StringComparison.Ordinal)
            && owed < rename.IndexOf("var old = CategoryOf(viewId);", StringComparison.Ordinal));
        Assert.Contains("&& !Retag(viewId, from, CategoryOf(viewId)))\n                return CategoryOf(viewId);", rename);
        Assert.Contains("Retag(viewId, old, cat);", rename);
        Assert.DoesNotContain("foreach", rename); // the only retag loop is Retag's
        // Retag: the switch is checked before each item's WithItem, and a stop is recorded as owed.
        var retag = Body(os, "bool Retag(string viewId, string from, string to)");
        Assert.Contains("CategoryWriteRule.RetagWhileOn(Query(from, int.MaxValue), () => _categoryWrites, m =>\n        {\n            try { WithItem(", retag);
        Assert.Contains("_retagFrom.TryAdd(viewId, from);", retag);
        Assert.DoesNotContain("foreach", retag);
        // N1: an owed retag's old name stays reserved, also for a deleted view until its Undo expires, so no
        // other view can take it and then have its emails moved by the owed retag.
        Assert.Contains("_viewCategory.Concat(_reserved).Concat(_retagFrom).Any(kv => kv.Key != viewId", Body(os, "bool TakenByOther("));
        Assert.DoesNotContain("_retagFrom", Body(os, "public Task ForgetViewAsync("));
        Assert.Contains("public Task ReleaseViewAsync(string viewId) => Run(() => { _reserved.Remove(viewId); _retagFrom.Remove(viewId); });", os);
    }

    [Fact]
    public void OffMidCallDoesntRememberOrCount() // review L2
    {
        var os = Os;
        Assert.Contains("SetCategory(item, CategoryOf(viewId), true); if (_categoryWrites) Remember(item, viewId);", Body(os, "public Task TagAsync("));
        Assert.Contains("SetCategory(it, cat, true, saveUnsent: true);\n                                // Off during this item: not remembered or counted (the toast counts low, never high).\n                                if (!_categoryWrites) { Finish(new DropResult(tagged, elsewhere, n, false, Off: true), null); return; }\n                                Remember(it, viewId);\n                                tagged++;", Body(os, "public Task<DropResult> TagSelectionAsync("));
        Assert.Contains("SetCategory(item, c, add);\n                if (_categoryWrites) Remember(item, viewId);", Body(os, "public Task<InspectorItem?> TagInspectorAsync("));
        var add = Body(os, "void OnInboxItemAdd(");
        Assert.Contains("if (AutoTagReplies && _categoryWrites) Remember(item, viewId);", add);
        // Review 2 L2: a skipped write raises no event and logs nothing.
        Assert.Contains("SetCategory(item, cat, true);\n            if (!_categoryWrites) return;", add);
        Assert.True(add.IndexOf("if (!_categoryWrites) return; // off mid-call", StringComparison.Ordinal) < add.IndexOf("Raise(", StringComparison.Ordinal));
        var inline = Body(os, "void OnInlineResponse(");
        Assert.True(inline.IndexOf("SetCategory(item, cat, true);\n            if (!_categoryWrites) return;", StringComparison.Ordinal) is var s && s > 0
            && s < inline.IndexOf("inline reply tagged", StringComparison.Ordinal));
    }

    // ── A move between views (TagInspectorAsync with untagViewId): tag first, then untag (review 2 L1) ──

    /// Applies `steps` to a fake item with writes on: the final list, saves and writes.
    static (string? List, int Saves, int Writes) Run((string Cat, bool Add)[] steps, string? start, bool sent)
    {
        var item = new FakeItem(start, sent);
        foreach (var (c, add) in steps) CategoryWriter.Apply(true, item, c, add);
        return (item.Categories, item.Calls.Count(x => x == "save"), item.Calls.Count(x => x.StartsWith("set ")));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", false)]
    [InlineData("Focus: A", true)]
    [InlineData("Red, Focus: A", true)]
    [InlineData("Red, Focus: A", false)]                 // compose window: no saves either way
    [InlineData("Focus: A, Red, Focus: B", true)]       // already in both
    [InlineData("Focus: B, Red", true)]                 // already in the new view only
    [InlineData("red ;; focus: a, Blue, RED", true)]    // case, duplicates, empty entries
    [InlineData("Blue", true)]                          // in neither
    public void MoveEndsAsMainDid(string? start, bool sent)
    {
        foreach (var (from, to) in new[] { ("Focus: A", "Focus: B"), ("focus: a", "Focus: B"), ("Focus: A", "Focus: A"), ("Focus: A", "focus: A"),
            ("Focus: A", "Focus: a;b"), ("Focus: A", "Focus: a,b"), ("Focus: A", "Focus: x "), ("Focus: a;b", "Focus: B") }) // odd names: main's order
        {
            var main = Run([(from, false), (to, true)], start, sent);
            var moved = Run(CategoryWriteRule.MoveSteps(from, to), start, sent);
            Assert.Equal(main.List, moved.List);
            Assert.Equal(main.Saves, moved.Saves);
            Assert.Equal(main.Writes, moved.Writes);
        }
        Assert.Equal(Run([("Focus: B", true)], start, sent), Run(CategoryWriteRule.MoveSteps(null, "Focus: B"), start, sent));
    }

    [Fact]
    public void MoveCutOffLeavesTheEmailInBothViews()
    {
        Assert.Equal([("Focus: B", true), ("Focus: A", false)], CategoryWriteRule.MoveSteps("Focus: A", "Focus: B"));
        var first = CategoryWriteRule.MoveSteps("Focus: A", "Focus: B")[0]; // switched off after this one
        Assert.Equal("Red, Focus: A, Focus: B", CategoryWriteRule.Edit("Red, Focus: A", first.Cat, first.Add));
        Assert.Equal([("Focus: A", false), ("focus: a", true)], CategoryWriteRule.MoveSteps("Focus: A", "focus: a")); // same name: main's order
        Assert.Equal([("Focus: B", true)], CategoryWriteRule.MoveSteps(null, "Focus: B"));
        Assert.Equal([("Focus: A", false), ("Focus: a;b", true)], CategoryWriteRule.MoveSteps("Focus: A", "Focus: a;b")); // not one entry: main's order
    }

    // ── The setting: off on every start, whatever settings.json says (settings review F3, L2) ──

    [Fact]
    public void TheSettingIsNeverReadWrittenOrMergedFromTheFile()
    {
        var s = Read("Focus", "Settings.cs");
        Assert.Contains("    [JsonIgnore]\n    public bool ChangeOutlookCategories { get => _changeOutlookCategories; set => _changeOutlookCategories = value; }\n    bool _changeOutlookCategories;\n", s);
        var parse = Body(s, "static Settings Parse(string text)");
        var removed = parse.IndexOf("root.Remove(nameof(ChangeOutlookCategories));", StringComparison.Ordinal);
        Assert.True(removed > 0 && removed < parse.IndexOf("root.Deserialize<Settings>()", StringComparison.Ordinal));
        Assert.Equal(1, Count(parse, "ChangeOutlookCategories")); // removed, never assigned
        Assert.Contains("or nameof(ChangeOutlookCategories)))", Body(s, "int MergeFrom(Settings file)"));
        // Only the settings page sets it (through ViewManager.SetCategoryWrites).
        var setters = Directory.EnumerateFiles(Path.Combine(Src(), "Focus"), "*.cs", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"ChangeOutlookCategories\s*=(?!=)"))
            .Select(f => Path.GetFileName(f)).Order().ToArray();
        Assert.Equal(["ViewManager.Outlook.cs"], setters);
    }
}
