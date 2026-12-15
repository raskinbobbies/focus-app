using System.Text.Json;
using System.Text.Json.Nodes;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Decision 20: auto-sort rules, which window goes to which view.
public class SortRulesTests
{
    static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    static readonly HashSet<Guid> Live = [A, B];

    static SortSubject Excel(string? path = null, string title = "Book1 - Excel") => new("EXCEL", path, title);

    [Fact]
    public void AnAppRuleMatchesItsWindowsWhateverTheCase() =>
        Assert.Equal(A, SortRules.Match([new SortRule { ViewId = A, Process = "excel.exe" }], Excel(), Live)?.ViewId);

    [Fact]
    public void AnotherAppDoesNotMatch() =>
        Assert.Null(SortRules.Match([new SortRule { ViewId = A, Process = "WINWORD" }], Excel(), Live));

    [Fact]
    public void ARuleWithNoConditionNeverMatches() =>
        Assert.Null(SortRules.Match([new SortRule { ViewId = A }], Excel(), Live));

    [Fact]
    public void EveryConditionGivenMustMatch()
    {
        var rule = new SortRule { ViewId = A, Process = "EXCEL", Folder = @"C:\Work", TitleContains = "budget" };
        Assert.True(SortRules.Matches(rule, Excel(@"C:\Work\Budget.xlsx", "Budget.xlsx - Excel")));
        Assert.False(SortRules.Matches(rule, Excel(@"C:\Work\Plan.xlsx", "Plan.xlsx - Excel")));
        Assert.False(SortRules.Matches(rule, Excel(@"C:\Home\Budget.xlsx", "Budget.xlsx - Excel")));
        Assert.False(SortRules.Matches(rule, new("WINWORD", @"C:\Work\Budget.docx", "Budget.docx - Word")));
    }

    [Fact]
    public void AFolderRuleNeedsAKnownPath() =>
        Assert.False(SortRules.Matches(new SortRule { ViewId = A, Process = "EXCEL", Folder = @"C:\Work" }, Excel(null)));

    [Theory]
    [InlineData(@"C:\Work\a.xlsx", @"C:\Work", true)]
    [InlineData(@"c:\work\sub\a.xlsx", @"C:\Work\", true)]
    [InlineData(@"C:\Workshop\a.xlsx", @"C:\Work", false)]
    [InlineData(@"C:\Work", @"C:\Work", false)]
    [InlineData("https://x.sharepoint.com/Docs/Team/a.xlsx", "https://x.sharepoint.com/Docs", true)]
    [InlineData("https://x.sharepoint.com/Docs2/a.xlsx", "https://x.sharepoint.com/Docs", false)]
    public void InFolderIsOnFolderBoundaries(string path, string folder, bool inside) =>
        Assert.Equal(inside, SortRules.InFolder(path, folder));

    [Fact]
    public void TheFirstEnabledRuleInListOrderWins()
    {
        List<SortRule> rules =
        [
            new() { ViewId = A, Process = "EXCEL", Enabled = false },
            new() { ViewId = B, Process = "EXCEL" },
            new() { ViewId = A, Process = "excel.exe" }, // as specific as the one before: list order decides
        ];
        Assert.Equal(B, SortRules.Match(rules, Excel(), Live)?.ViewId);
    }

    [Fact]
    public void ARuleWhoseViewWasDeletedIsSkippedNotDeleted()
    {
        var gone = new SortRule { ViewId = Guid.NewGuid(), Process = "EXCEL" };
        List<SortRule> rules = [gone, new() { ViewId = B, Process = "EXCEL" }];
        Assert.Equal(B, SortRules.Match(rules, Excel(), Live)?.ViewId);
        Assert.Contains(gone, rules);
    }

    [Fact]
    public void WantsPathOnlyForAFolderRuleThatCouldMatchTheApp()
    {
        List<SortRule> rules = [new() { ViewId = A, Process = "WINWORD", Folder = @"C:\Work" }, new() { ViewId = A, Process = "EXCEL" }];
        Assert.False(SortRules.WantsPath(rules, "EXCEL"));
        Assert.True(SortRules.WantsPath(rules, "winword"));
        Assert.True(SortRules.WantsPath([new() { ViewId = A, Folder = @"C:\Work" }], "EXCEL"));
        Assert.False(SortRules.WantsPath([new() { ViewId = A, Folder = @"C:\Work", Enabled = false }], "EXCEL"));
    }

    [Theory]
    [InlineData(@"C:\Work\a.xlsx", @"C:\Work")]
    [InlineData("https://x.sharepoint.com/Docs/a.xlsx", "https://x.sharepoint.com/Docs")]
    [InlineData(@"C:\a.xlsx", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void FolderOfIsTheFilesFolder(string? path, string? folder) => Assert.Equal(folder, SortRules.FolderOf(path));

    [Fact]
    public void PuttingTheSameRuleForAnotherViewMovesIt()
    {
        var first = new SortRule { ViewId = A, Process = "EXCEL" };
        var other = new SortRule { ViewId = A, Process = "WINWORD" };
        var (rules, from) = SortRules.Put([first, other], new SortRule { ViewId = B, Process = "excel.exe" });
        Assert.Equal(A, from);
        Assert.Equal(2, rules.Count);
        Assert.Equal(B, rules[0].ViewId);
        Assert.Equal(first.Id, rules[0].Id); // kept its place and id
    }

    [Fact]
    public void PuttingANewRuleAddsItAtTheEnd()
    {
        var (rules, from) = SortRules.Put([new SortRule { ViewId = A, Process = "EXCEL" }],
            new SortRule { ViewId = A, Process = "EXCEL", Folder = @"C:\Work" });
        Assert.Null(from);
        Assert.Equal(2, rules.Count);
        Assert.Equal(@"C:\Work", rules[1].Folder);
    }

    [Fact]
    public void ForViewListsOnlyThisViewsMatchingRules()
    {
        List<SortRule> rules =
        [
            new() { ViewId = A, Process = "EXCEL" },
            new() { ViewId = B, Process = "EXCEL" },
            new() { ViewId = A, Process = "WINWORD" },
        ];
        Assert.Single(SortRules.ForView(rules, A, Excel()));
    }

    [Fact]
    public void DescribeNamesTheRule()
    {
        Assert.Equal("Excel windows", SortRules.Describe(new SortRule { Process = "EXCEL" }, "Excel"));
        Assert.Equal(@"Excel files from C:\Work", SortRules.Describe(new SortRule { Process = "EXCEL", Folder = @"C:\Work" }, "Excel"));
    }

    [Fact]
    public void RulesRoundTripThroughJsonAndBadEntriesAreSkipped()
    {
        var rule = new SortRule { ViewId = A, Process = "EXCEL", Folder = @"C:\Work", Enabled = false };
        var array = JsonNode.Parse(JsonSerializer.Serialize(new[] { rule }))!.AsArray();
        array.Add(new JsonObject { ["ViewId"] = "not a guid", ["Process"] = "x" });
        array.Add(new JsonObject { ["ViewId"] = B.ToString() }); // no condition
        array.Add(JsonValue.Create(3));
        array.Add(new JsonObject { ["ViewId"] = B.ToString(), ["Process"] = "WINWORD" }); // no Id: one is made
        var read = SortRules.Parse(array);
        Assert.Equal(2, read.Count);
        Assert.Equal(rule, read[0]);
        Assert.True(read[1].Enabled);
        Assert.NotEqual(Guid.Empty, read[1].Id);
    }

    [Fact]
    public void ASpecificRuleBeatsAnEarlierAppRule()
    {
        List<SortRule> rules =
        [
            new() { ViewId = A, Process = "EXCEL" },
            new() { ViewId = B, Process = "EXCEL", Folder = @"C:\Work" },
        ];
        Assert.Equal(B, SortRules.Match(rules, Excel(@"C:\Work\a.xlsx"), Live)?.ViewId);
        Assert.Equal(A, SortRules.Match(rules, Excel(@"C:\Home\a.xlsx"), Live)?.ViewId);
        Assert.Equal(A, SortRules.Match(rules, Excel(null), Live)?.ViewId);
    }

    [Fact]
    public void ATitleRuleCountsAsSpecific() =>
        Assert.Equal(B, SortRules.Match(
            [new SortRule { ViewId = A, Process = "EXCEL" }, new SortRule { ViewId = B, TitleContains = "book1" }], Excel(), Live)?.ViewId);

    [Fact]
    public void ADisabledSpecificRuleLetsTheAppRuleMatch() =>
        Assert.Equal(A, SortRules.Match(
            [new SortRule { ViewId = A, Process = "EXCEL" }, new SortRule { ViewId = B, Process = "EXCEL", Folder = @"C:\Work", Enabled = false }],
            Excel(@"C:\Work\a.xlsx"), Live)?.ViewId);

    [Theory]
    [InlineData("EXCEL", true)]
    [InlineData("?", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("ApplicationFrameHost", false)]
    [InlineData("javaw.exe", false)]
    public void CanRuleRefusesUnknownAndSharedHosts(string? process, bool ok) => Assert.Equal(ok, SortRules.CanRule(process));

    [Fact]
    public void SameConditionsIgnoresSlashDirectionAndTrailingSlash() =>
        Assert.True(SortRules.SameConditions(
            new SortRule { Process = "EXCEL", Folder = "C:/Work/Team/" },
            new SortRule { Process = "excel.exe", Folder = @"c:\work\team" }));

    [Fact]
    public void ALateReadKeepsThisRunsRulesAndAddsTheFilesOthers()
    {
        var mine = new SortRule { ViewId = B, Process = "EXCEL" };
        var fileSame = new SortRule { ViewId = A, Process = "excel" }; // same conditions: this run's wins
        var fileOther = new SortRule { ViewId = A, Process = "WINWORD" };
        var fileSameId = new SortRule { Id = mine.Id, ViewId = A, Process = "notepad" };
        var (rules, taken) = SortRules.Merge([mine], [fileSame, fileOther, fileSameId]);
        Assert.Equal(1, taken);
        Assert.Equal([mine, fileOther], rules);
    }

    [Fact]
    public void AnOldSettingsFileWithoutRulesReadsAsNone()
    {
        var root = JsonNode.Parse("""{ "SidebarWidth": 300, "NewWindowsJoin": true }""")!.AsObject();
        Assert.Empty(SortRules.Parse(root["SortRules"] as JsonArray));
        Assert.Empty(SortRules.Parse(JsonNode.Parse("""{ "SortRules": "not an array" }""")!["SortRules"] as JsonArray));
    }

    // ---- email rules (PR 2) ----

    static MailSubject Mail(string? from = "Bob@Acme.com", string subject = "Invoice 42") => new(from, subject);

    [Fact]
    public void AnAddressRuleMatchesThatSenderWhateverTheCase()
    {
        var rule = new SortRule { ViewId = A, Sender = "bob@acme.com" };
        Assert.True(SortRules.MatchesMail(rule, Mail()));
        Assert.False(SortRules.MatchesMail(rule, Mail("ann@acme.com")));
        Assert.False(SortRules.MatchesMail(rule, Mail(null)));
    }

    [Fact]
    public void ADomainRuleMatchesThatDomainAndItsSubdomainsOnly()
    {
        var rule = new SortRule { ViewId = A, Sender = "@acme.com" };
        Assert.True(SortRules.MatchesMail(rule, Mail("ann@ACME.com")));
        Assert.True(SortRules.MatchesMail(rule, Mail("bob@mail.acme.com")));
        Assert.False(SortRules.MatchesMail(rule, Mail("bob@notacme.com")));
        Assert.False(SortRules.MatchesMail(rule, Mail("bob@acme.com.evil.net")));
    }

    [Theory]
    [InlineData("@gmail.com", true)]
    [InlineData("@Hotmail.com", true)]
    [InlineData("@yahoo.co.uk", true)]
    [InlineData("@gmx.de", true)]
    [InlineData("@proton.me", true)]
    [InlineData("@yandex.ru", true)]
    [InlineData("@mail.ru", true)]
    [InlineData("@web.de", true)]
    [InlineData("@comcast.net", true)]
    [InlineData("@acme.com", false)]
    [InlineData("@mygmail.com", false)]
    public void FreeMailDomainsAreKnown(string domain, bool free) => Assert.Equal(free, SortRules.IsFreeMail(domain));

    [Fact]
    public void SubjectTextAndSenderMustBothMatch()
    {
        var rule = new SortRule { ViewId = A, Sender = "@acme.com", SubjectContains = "invoice" };
        Assert.True(SortRules.MatchesMail(rule, Mail()));
        Assert.False(SortRules.MatchesMail(rule, Mail(subject: "Lunch")));
        Assert.True(SortRules.MatchesMail(new SortRule { ViewId = A, SubjectContains = "INVOICE" }, Mail(null)));
    }

    [Fact]
    public void EmailRulesNeverTakeWindowsAndWindowRulesNeverTakeMail()
    {
        var mail = new SortRule { ViewId = A, SubjectContains = "Excel" };
        var window = new SortRule { ViewId = B, Process = "EXCEL" };
        Assert.Null(SortRules.Match([mail], Excel(), Live));
        Assert.Null(SortRules.MatchMail([window], Mail(subject: "Excel"), Live));
        Assert.True(SortRules.IsMailRule(mail) && !SortRules.IsWindowRule(mail));
        Assert.True(SortRules.IsWindowRule(window) && !SortRules.IsMailRule(window));
    }

    [Fact]
    public void ARuleWithBothKindsOfConditionMatchesNeither()
    {
        var mixed = new SortRule { ViewId = A, Process = "EXCEL", Sender = "@acme.com" };
        Assert.Null(SortRules.Match([mixed], Excel(), Live));
        Assert.Null(SortRules.MatchMail([mixed], Mail(), Live));
    }

    [Fact]
    public void AnAddressBeatsAnEarlierDomainRule()
    {
        var rules = new[] { new SortRule { ViewId = A, Sender = "@acme.com" }, new SortRule { ViewId = B, Sender = "bob@acme.com" } };
        Assert.Equal(B, SortRules.MatchMail(rules, Mail(), Live)?.ViewId);
        Assert.Equal(A, SortRules.MatchMail(rules, Mail("ann@acme.com"), Live)?.ViewId);
    }

    [Fact]
    public void AMailRuleForADeletedOrOffViewIsSkipped()
    {
        var rules = new[] { new SortRule { ViewId = Guid.NewGuid(), Sender = "bob@acme.com" },
            new SortRule { ViewId = A, Sender = "bob@acme.com", Enabled = false }, new SortRule { ViewId = B, Sender = "@acme.com" } };
        Assert.Equal(B, SortRules.MatchMail(rules, Mail(), Live)?.ViewId);
    }

    [Fact]
    public void TheSenderIsWantedOnlyByAnEnabledSenderRule()
    {
        Assert.False(SortRules.WantsSender([new SortRule { ViewId = A, SubjectContains = "x" }, new SortRule { ViewId = A, Process = "EXCEL" }]));
        Assert.False(SortRules.WantsSender([new SortRule { ViewId = A, Sender = "@acme.com", Enabled = false }]));
        Assert.True(SortRules.WantsSender([new SortRule { ViewId = A, Sender = "@acme.com" }]));
    }

    [Theory]
    [InlineData("bob@Acme.com", "@acme.com")]
    [InlineData(" bob@acme.com ", "@acme.com")]
    [InlineData("bob@mail.Acme.com", "@acme.com")]
    [InlineData("bob@a.b.example.de", "@example.de")]
    [InlineData("bob@acme.co.uk", "@acme.co.uk")]
    [InlineData("bob@mail.acme.co.uk", "@acme.co.uk")]
    [InlineData("bob@mail.acme.com.au", "@acme.com.au")]
    [InlineData("bob@localhost", "@localhost")]
    [InlineData("/O=EXCHANGELABS/OU=X/CN=BOB", null)]
    [InlineData("bob@", null)]
    [InlineData("", null)]
    public void DomainOf(string address, string? domain) => Assert.Equal(domain, SortRules.DomainOf(address));

    [Fact]
    public void PuttingTheSameSenderInAnotherViewMovesTheRule()
    {
        var (rules, from) = SortRules.Put([new SortRule { ViewId = A, Sender = "Bob@acme.com" }], new SortRule { ViewId = B, Sender = "bob@acme.com" });
        Assert.Single(rules);
        Assert.Equal(B, rules[0].ViewId);
        Assert.Equal(A, from);
        Assert.Equal(2, SortRules.Put(rules, new SortRule { ViewId = B, Sender = "@acme.com" }).Rules.Count);
    }

    [Fact]
    public void MailRulesAreDescribedBySenderAndSubject()
    {
        Assert.Equal("Mail from @acme.com", SortRules.Describe(new SortRule { Sender = "@acme.com" }, ""));
        Assert.Equal("Mail from bob@acme.com about “Q3”", SortRules.Describe(new SortRule { Sender = "bob@acme.com", SubjectContains = "Q3" }, ""));
    }

    [Fact]
    public void StopPuttingListsOnlyThisViewsMatchingMailRules()
    {
        var rules = new[] { new SortRule { ViewId = A, Sender = "@acme.com" }, new SortRule { ViewId = B, Sender = "@acme.com" },
            new SortRule { ViewId = A, Sender = "@other.com" }, new SortRule { ViewId = A, Process = "EXCEL" } };
        Assert.Single(SortRules.ForViewMail(rules, A, Mail()));
    }

    [Fact]
    public void AnEmailRuleIsReadBackFromSettings()
    {
        var json = JsonSerializer.Serialize(new[] { new SortRule { ViewId = A, Sender = "@acme.com", SubjectContains = "x" } });
        var parsed = SortRules.Parse(JsonNode.Parse(json) as JsonArray);
        Assert.Equal("@acme.com", Assert.Single(parsed).Sender);
        Assert.Equal("x", parsed[0].SubjectContains);
    }
}
