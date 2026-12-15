using FocusApp.Outlook;
using Xunit;

namespace Focus.Tests;

/// Park may use Outlook's answer only for the tab's own email (Decision 17).
public class MailIdRuleTests
{
    static readonly MailIds Mail = new("entry-a", "store-a");

    /// Records each read, in order.
    sealed class FakeItem : IMailItem
    {
        public List<string> Reads { get; } = new();
        public Func<string?> Entry = () => "entry-a", Store = () => "store-a";
        public Func<bool?> IsSent = () => true;
        public Func<bool> IsSaved = () => true;
        public string? EntryId { get { Reads.Add("entry"); return Entry(); } }
        public string? StoreId { get { Reads.Add("store"); return Store(); } }
        public bool? Sent { get { Reads.Add("sent"); return IsSent(); } }
        public bool Saved { get { Reads.Add("saved"); return IsSaved(); } }
        public bool StateRead => Reads.Contains("sent") || Reads.Contains("saved");
    }

    static bool? Ask(MailIds expected, IMailItem item) => MailIdRule.Saved(expected, item, _ => false);

    [Fact]
    public void TheTabsEmailSentAndSavedIsAYesWithItsIdsReadFirst()
    {
        var item = new FakeItem();
        Assert.True(Ask(Mail, item));
        Assert.Equal(["entry", "store", "sent", "saved"], item.Reads);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(null, true)] // no Sent at all
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void TheTabsEmailUnsentOrUnsavedIsANo(bool? sent, bool saved) =>
        Assert.False(Ask(Mail, new FakeItem { IsSent = () => sent, IsSaved = () => saved }));

    public static TheoryData<string?, string?, string?, string?> NotTheSame => new()
    {
        { "entry-a", "store-a", "entry-b", "store-a" },
        { "entry-a", "store-a", "entry-a", "store-b" },
        { "entry-a", "store-a", "entry-b", "store-b" },
        { "entry-a", "store-a", "store-a", "entry-a" },
        // Exact: not by case, spaces or the start, and not by culture (a soft hyphen is ignored there).
        { "entry-a", "store-a", "ENTRY-A", "store-a" },
        { "entry-a", "store-a", "entry-a", "STORE-A" },
        { "entry-a", "store-a", "entry-a ", "store-a" },
        { "entry-a", "store-a", "entry-a", "store-a0" },
        { "entry-a", "store-a", "entry\u00AD-a", "store-a" },
        { "entry-a", "store-a", "entry-a", "store\u00AD-a" },
        // Missing or empty, on either side or both.
        { null, "store-a", "entry-a", "store-a" },
        { "", "store-a", "entry-a", "store-a" },
        { "entry-a", null, "entry-a", "store-a" },
        { "entry-a", "", "entry-a", "store-a" },
        { "entry-a", "store-a", null, "store-a" },
        { "entry-a", "store-a", "", "store-a" },
        { "entry-a", "store-a", "entry-a", null },
        { "entry-a", "store-a", "entry-a", "" },
        { null, "store-a", null, "store-a" },
        { "", "store-a", "", "store-a" },
        { "entry-a", null, "entry-a", null },
        { "entry-a", "", "entry-a", "" },
        { null, null, null, null },
        { "", "", "", "" },
    };

    [Theory]
    [MemberData(nameof(NotTheSame))]
    public void AnyOtherOrMissingIdIsNotKnownAndItsStateIsNeverRead(string? entry, string? store, string? itemEntry, string? itemStore)
    {
        var item = new FakeItem { Entry = () => itemEntry, Store = () => itemStore };
        Assert.Null(Ask(new(entry, store), item));
        Assert.False(item.StateRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnIdThatThrowsIsNotKnownAndItsStateIsNeverRead(bool entry)
    {
        var item = new FakeItem();
        if (entry) item.Entry = () => throw new InvalidOperationException();
        else item.Store = () => throw new InvalidOperationException();
        Assert.Null(Ask(Mail, item));
        Assert.False(item.StateRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStateThatThrowsIsNotKnown(bool sent)
    {
        var item = new FakeItem();
        if (sent) item.IsSent = () => throw new InvalidOperationException();
        else item.IsSaved = () => throw new InvalidOperationException();
        Assert.Null(Ask(Mail, item));
    }

    [Fact]
    public void ADeadOutlookStillReachesTheCallerSoItDisconnects()
    {
        var item = new FakeItem { Entry = () => throw new InvalidOperationException() };
        Assert.Throws<InvalidOperationException>(() => MailIdRule.Saved(Mail, item, ex => ex is InvalidOperationException));
        Assert.False(item.StateRead);
    }

    // ── After the wait ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void TheAnswerStandsWhileTheTabsIdsAreTheSame(bool? answer) =>
        Assert.Equal(answer, MailIdRule.AfterWait(Mail, new("entry-a", "store-a"), answer));

    [Theory]
    [MemberData(nameof(NotTheSame))]
    public void TheAnswerIsNotKnownOnceTheTabsIdsChange(string? entry, string? store, string? nowEntry, string? nowStore)
    {
        foreach (bool? answer in new bool?[] { true, false, null })
            Assert.Null(MailIdRule.AfterWait(new(entry, store), new(nowEntry, nowStore), answer));
    }

    // ── The calling code ──
    // These read the source because the calling code needs WPF and Outlook. They're a warning sign that it
    // changed, not proof that it works.

    [Fact]
    public void WarningSign_TheOutlookCheckReadsOneItemAndOnlyThroughTheRule()
    {
        var code = Part("src/Focus/Outlook/OutlookService.cs", "Task<bool?> InspectorSavedAsync(", "\n    });");
        Assert.Equal(1, Count(code, "CurrentItem"));
        Assert.Equal(1, Count(code, "MailIdRule.Saved(expected, new OpenItem((object)item), OutlookCom.IsDead)"));
        Assert.DoesNotContain(".Sent", code);
        Assert.DoesNotContain("item.Saved", code);
        Assert.Contains("finally { OutlookCom.Release(item); OutlookCom.Release(insp); }", code);
        Assert.DoesNotContain("Log(", code);

        var item = Part("src/Focus/Outlook/OutlookService.cs", "sealed class OpenItem(", "\n    }");
        Assert.DoesNotContain("CurrentItem", item);
        Assert.Contains("string? EntryId => (string?)item.EntryID;", item);
        Assert.Contains("dynamic? parent = item.Parent;", item);
        Assert.Contains("return (string?)parent?.StoreID;", item);
        Assert.Contains("bool? Sent => TryGet(() => (bool?)(bool)item.Sent);", item);
        Assert.Contains("bool Saved => (bool)item.Saved;", item);
        Assert.Contains("finally { OutlookCom.Release(parent); }", item);

        var find = Part("src/Focus/Outlook/OutlookService.cs", "dynamic? FindInspector(", "\n    }");
        Assert.Contains("finally { if (!found) OutlookCom.Release(insp); }", find);
    }

    [Fact]
    public void WarningSign_ParkChecksTheIdsItAskedWithAndUsesThemForTheGreyTab()
    {
        const string park = "src/Focus/ViewManager.Park.cs";
        var code = Part(park, "async Task ParkAsync(", "\n    }");
        Assert.Contains("asks.Add((win, win.MailIds, IsSaved(win, win.MailIds)))", code);
        string[] order =
        [
            "await ask;",
            "if (win.IsEmail) saved = Outlook.MailIdRule.AfterWait(mail, win.MailIds, saved);",
            "ParkRule.AfterAnswer(check, saved)",
            "if (next == ParkNext.Failed)",
            "ClosedTab.Email(win.Title, mail.EntryId!, mail.StoreId!)",
            "wasMail) = (_parkClosing.GetValueOrDefault(win.Hwnd), win.ParkClosing, win.ParkMail);",
            "(win.ParkClosing, win.ParkMail) = (wasClosing, wasMail);", // an undo puts an earlier Park's back
            "ParkRule.Close(() => { _parkClosing[win.Hwnd] = closed; win.ParkMail = win.IsEmail ? closed : null; win.ParkClosing = true; }",
            "CloseAsk.Run(",
        ];
        var at = order.Select(s => code.IndexOf(s, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, at);
        Assert.Equal(at.Order(), at);
        Assert.Equal(1, Count(code, "await ")); // nothing else waits between the check and the ask
        Assert.DoesNotContain("win.MailEntryId", code);
        Assert.DoesNotContain("win.MailStoreId", code);

        var timer = Part(park, "async Task GiveBackIfStillOpen(", "\n    }");
        Assert.Contains("PutClosedInPlace(f.Ws, win, closed);", timer);
        Assert.DoesNotContain("ClosedTab.Email(", timer);

        var asks = Part(park, "async Task<bool?> IsSaved(", "\n    }");
        Assert.Contains("InspectorSavedAsync(t.Hwnd, mail)", asks);
        Assert.DoesNotContain("t.Title", asks);
        Assert.DoesNotContain("ex.Message", asks);
    }

    [Fact]
    public void WarningSign_TheSavedClosedTabKeepsTheCheckedIds()
    {
        var code = Part("src/Focus/ClosedTab.cs", "static SavedTab? ForTab(", "\n    };");
        var kept = code.IndexOf("WindowTab { IsEmail: true, ParkClosing: true, ParkMail: { } c } => ForTab(c),", StringComparison.Ordinal);
        Assert.InRange(kept, 0, code.IndexOf("WindowTab { IsEmail: true, MailEntryId:", StringComparison.Ordinal));
        var tab = Part("src/Focus/ClosedTab.cs", "public sealed class ClosedTab", "ClosedState _state");
        Assert.Contains("public string? EntryId { get; }", tab);
        Assert.Contains("public string? StoreId { get; }", tab);
    }

    static int Count(string code, string text) => code.Split(text).Length - 1;

    /// The source from `start` to the first `end` after it.
    static string Part(string file, string start, string end)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, file);
            if (!File.Exists(path)) continue;
            var code = File.ReadAllText(path).ReplaceLineEndings("\n");
            var from = code.IndexOf(start, StringComparison.Ordinal);
            Assert.True(from >= 0, $"{file} has no \"{start}\"");
            var to = code.IndexOf(end, from, StringComparison.Ordinal);
            Assert.True(to > from, $"{file} has no end after \"{start}\"");
            return code[from..to];
        }
        throw new FileNotFoundException(file);
    }
}
