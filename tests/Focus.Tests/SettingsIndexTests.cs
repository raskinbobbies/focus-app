using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Settings revamp PR 3 (owner, 2026-12-03): the search box finds each setting by its name, line and keywords. The index
/// (SettingsIndex) is read against SettingsWindow.xaml as XML, so a setting added there without an entry here fails.
public class SettingsIndexTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace L = "clr-namespace:FocusApp";
    static readonly XName Auto = XName.Get("AutomationProperties.Name");
    static readonly XName Help = XName.Get("AutomationProperties.HelpText");
    static readonly XName RowId = L + "SettingRow.Id";

    static readonly XElement Root = Read();

    static XElement Read([CallerFilePath] string me = "") =>
        XDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", "SettingsWindow.xaml"))).Root!;

    static string? Name(XElement e) => (string?)e.Attribute(X + "Name");
    static IEnumerable<XElement> Body() => Root.Elements().Where(e => !e.Name.LocalName.Contains('.')).SelectMany(e => e.DescendantsAndSelf());
    static IEnumerable<XElement> Rows() => Body().Where(e => e.Attribute(RowId) != null);
    static XElement Row(string id) => Rows().Single(r => (string?)r.Attribute(RowId) == id);
    static IEnumerable<string> Ids(string query) => SettingsIndex.Search(query).Select(h => h.Entry.Id);
    static SettingEntry Entry(string id) => SettingsIndex.All.Single(e => e.Id == id);

    // ---- the index and the XAML agree ----

    [Fact]
    public void Every_row_in_the_XAML_has_exactly_one_entry_and_every_entry_has_a_row()
    {
        var ids = SettingsIndex.All.Select(e => e.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(ids.Order(), Rows().Select(r => (string)r.Attribute(RowId)!).Order());
        // Rows don't nest, so a control belongs to one row.
        Assert.All(Rows(), r => Assert.DoesNotContain(r.Descendants(), d => d.Attribute(RowId) != null));
    }

    [Fact]
    public void Every_entry_points_at_a_real_control_in_its_own_row()
    {
        foreach (var e in SettingsIndex.All)
        {
            Assert.Single(Row(e.Id).DescendantsAndSelf(), d => Name(d) == e.Id);
            Assert.Single(Body(), d => Name(d) == e.Id); // and nowhere else
        }
    }

    [Fact]
    public void Every_switch_and_choice_and_list_in_the_XAML_is_an_entry()
    {
        var entries = SettingsIndex.All.Select(e => e.Id).ToHashSet();
        // Each CheckBox, each group of RadioButtons (named on the panel holding them) and each list is a setting.
        var controls = Body().Where(e => e.Name == P + "CheckBox").Select(Name)
            .Concat(Body().Where(e => e.Name == P + "RadioButton").Select(r => r.Parent!).Distinct().Select(Name))
            .Concat(["RuleRows", "Ignored", "HandsOffRows", "HelperState"]);
        foreach (var n in controls) Assert.Contains(n!, entries);
        // And every x:Name inside a row is either its id or a part of that row, never a second setting's id.
        var others = Rows().SelectMany(r => r.Descendants().Select(Name).OfType<string>().Where(n => entries.Contains(n) && n != (string)r.Attribute(RowId)!));
        Assert.Empty(others);
    }

    [Fact]
    public void Each_entry_sits_on_its_page_and_in_a_More_only_when_it_says_so()
    {
        string[] pagePanels = ["GeneralPage", "ViewsPage", "SplitPage", "RulesPage", "AppsPage", "EmailPage", "ShortcutsPage", "UpdatesPage", "HandsOffPage"];
        foreach (var e in SettingsIndex.All)
        {
            var row = Row(e.Id);
            Assert.Equal(pagePanels[e.Page], Name(row.Ancestors().First(a => Name(a) is { } n && pagePanels.Contains(n))));
            var more = row.Ancestors().Where(a => a.Name == P + "Expander").ToList();
            Assert.Equal(e.InMore, more.Count == 1);
            Assert.All(more, m => Assert.Equal("{StaticResource More}", (string?)m.Attribute("Style")));
        }
        Assert.Equal(["General", "Views & tabs", "Split panes & overview", "Rules", "Apps & windows", "Email & Outlook", "Shortcuts", "Updates", "Hands off"], SettingsIndex.Pages);
        Assert.Equal("Updates", SettingsIndex.Pages[SettingsIndex.UpdatesPage]);
        Assert.Equal(SettingsIndex.All.Select(e => e.Page).Order(), SettingsIndex.All.Select(e => e.Page));
    }

    [Fact]
    public void Each_title_and_line_is_shown_in_its_row_and_each_Details_is_the_rows_info_tip()
    {
        foreach (var e in SettingsIndex.All)
        {
            var row = Row(e.Id);
            var shown = row.DescendantsAndSelf().SelectMany(d => new[] { (string?)d.Attribute("Text"), (string?)d.Attribute("Content"), (string?)d.Attribute(Auto) }).OfType<string>().ToList();
            Assert.Contains(shown, s => s.Equals(e.Title, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(shown, s => s.Contains(e.Description));
            // The index's Details text is the HelpText (and so the tooltip) of the row's one ⓘ, named "About: <title>".
            var tips = row.Descendants(P + "Button").Where(b => (string?)b.Attribute("Style") == "{StaticResource InfoTip}").ToList();
            Assert.Equal(e.Details.Length == 0 ? Array.Empty<string>() : new[] { e.Details }, tips.Select(b => (string?)b.Attribute(Help)).ToArray());
            Assert.All(tips, b => Assert.Equal("About: " + e.Title, (string?)b.Attribute(Auto)));
        }
    }

    // ---- finding ----

    [Fact]
    public void Each_title_finds_itself()
    {
        foreach (var e in SettingsIndex.All)
        {
            Assert.Single(SettingsIndex.Search(e.Title), h => h.Entry == e);
            Assert.Contains(e.Id, Ids(e.Title.ToUpperInvariant())); // any case
            Assert.Contains(e.Id, Ids("  " + e.Title + "  "));
        }
    }

    [Theory]
    [InlineData("pill", "Overlay")]
    [InlineData("pill", "OverlayFullScreen")]
    [InlineData("dark", "Looks")]
    [InlineData("keyboard", "OverviewKey")]
    [InlineData("shortcut", "OverviewKey")]
    [InlineData("alt", "OverviewKey")]
    [InlineData("alt+q", "OverviewKey")]
    [InlineData("game", "HandsOffRows")]
    [InlineData("anti-cheat", "HandsOffRows")]
    [InlineData("admin", "HelperState")]
    [InlineData("elevated", "HelperState")]
    [InlineData("outlook", "OutlookCategories")]
    [InlineData("outlook", "KeepMail")]
    public void Each_listed_keyword_finds_its_setting(string word, string id) => Assert.Contains(id, Ids(word));

    [Theory]
    [InlineData("dark", new[] { "Looks" })]
    [InlineData("keyboard", new[] { "OverviewKey", "Keys" })]
    [InlineData("alt+q", new[] { "OverviewKey" })]
    [InlineData("elevated", new[] { "HelperState" })]
    [InlineData("outlook", new[] { "KeepMail", "OutlookCategories" })]
    [InlineData("anti-cheat", new[] { "HandsOffRows" })]
    public void Keywords_find_only_the_settings_they_name(string word, string[] ids) => Assert.Equal(ids, Ids(word));

    [Fact]
    public void No_match_finds_nothing_and_says_so()
    {
        Assert.Empty(SettingsIndex.Search("zzzqx"));
        Assert.Empty(SettingsIndex.Search("dark zzzqx")); // every word must match
        Assert.Equal("No setting matches. Try another word.", SettingsIndex.Status(0));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_search_is_no_search(string? query)
    {
        Assert.True(SettingsIndex.IsBlank(query));
        Assert.Empty(SettingsIndex.Search(query));
    }

    [Fact]
    public void Words_match_the_start_of_a_word_and_all_of_them_must_match()
    {
        Assert.Contains("OverviewKey", Ids("sho alt")); // "shortcut" and "alt" are both in the one setting
        Assert.DoesNotContain("OverviewKey", Ids("ortcut")); // not the middle of a word
        Assert.Contains("HandsOffRows", Ids("cheat")); // after the dash of anti-cheat
        Assert.Contains("Startup", Ids("SIGN IN"));
    }

    [Fact]
    public void Words_found_only_in_the_info_tip_text_still_find_the_setting()
    {
        // "replies" is only in Outlook's ⓘ text, and "locally" is only in Connect with Task's ⓘ text.
        Assert.Equal("OutlookCategories", Assert.Single(SettingsIndex.Search("replies")).Entry.Id);
        // One word in the title and another only in the ⓘ text: found.
        Assert.Equal("OutlookCategories", Assert.Single(SettingsIndex.Search("email replies")).Entry.Id);
        Assert.Equal("TaskOpenViews", Assert.Single(SettingsIndex.Search("locally")).Entry.Id);
        foreach (var word in new[] { "timer", "snooze", "note", "theme", "suggest", "name", "ai" })
            Assert.Contains("TaskOpenViews", Ids(word));
        // Every ⓘ text finds its row by a word the title, line and keywords lack.
        foreach (var e in SettingsIndex.All.Where(e => e.Details.Length > 0))
            Assert.Contains(e.Id, Ids(e.Details.Split(' ').Last().Trim('.', ':', '"')));
    }

    [Fact]
    public void Hits_come_in_page_order()
    {
        var pages = SettingsIndex.Search("view").Select(h => h.Entry.Page).ToList();
        Assert.True(pages.Count > 2);
        Assert.Equal(pages.Order(), pages);
    }

    // ---- More and the line a screen reader hears ----

    [Fact]
    public void A_page_More_opens_for_a_hit_in_it_and_for_nothing_else()
    {
        var pill = SettingsIndex.Search("pill"); // Show floating view switcher (main) and Hide it in full screen (General's More)
        Assert.True(SettingsIndex.MoreOpens(pill, 0));
        Assert.False(SettingsIndex.MoreOpens(SettingsIndex.Search("dark"), 1));
        Assert.True(SettingsIndex.MoreOpens(SettingsIndex.Search("title bar"), 1));
        Assert.False(SettingsIndex.MoreOpens(SettingsIndex.Search("title bar"), 0));
        Assert.True(SettingsIndex.MoreOpens(SettingsIndex.Search("admin"), 4));
        // A hit only in the main part leaves More closed, and no hits leave every More closed.
        Assert.False(SettingsIndex.MoreOpens(SettingsIndex.Search("dark"), 0));
        Assert.False(SettingsIndex.MoreOpens(SettingsIndex.Search("start with windows"), 0));
        for (var page = 0; page < SettingsIndex.Pages.Length; page++) Assert.False(SettingsIndex.MoreOpens([], page));
    }

    [Theory]
    [InlineData(0, "No setting matches. Try another word.")]
    [InlineData(1, "1 setting")]
    [InlineData(2, "2 settings")]
    [InlineData(18, "18 settings")]
    public void The_count_is_said_as_N_settings(int count, string said) => Assert.Equal(said, SettingsIndex.Status(count));

    // ---- PR 4: the New windows join switch, and the lows from review-268 ----

    [Fact]
    public void New_windows_join_is_one_switch_in_Views_and_tabs_More_with_one_index_entry()
    {
        Assert.Equal(22, SettingsIndex.All.Count);
        Assert.Single(SettingsIndex.All, e => e.Id == "NewWindowsJoin");
        var e = Entry("NewWindowsJoin");
        Assert.Equal((1, true), (e.Page, e.InMore));
        var box = Body().Single(x => Name(x) == "NewWindowsJoin");
        Assert.Equal(P + "CheckBox", box.Name);
        Assert.Equal("NewWindowsJoin_Click", (string?)box.Attribute("Click"));
        Assert.Equal("ViewsMore", Name(box.Ancestors().Single(a => a.Name == P + "Expander" && (string?)a.Attribute("Style") == "{StaticResource More}")));
        Assert.Equal("ViewsPage", Name(box.Ancestors().First(a => Name(a) is "ViewsPage")));
        Assert.Contains("NewWindowsJoin", Ids("join"));
        Assert.Contains("NewWindowsJoin", Ids("popup"));
        Assert.Contains("NewWindowsJoin", Ids("new window"));
        Assert.True(SettingsIndex.MoreOpens(SettingsIndex.Search("join"), 1));
    }

    [Fact]
    public void New_windows_join_reads_and_writes_the_saved_setting_and_is_on_by_default()
    {
        Assert.True(new Settings().NewWindowsJoin);
        var code = SourceText.Read("SettingsWindow.xaml.cs");
        Assert.Contains("NewWindowsJoin.IsChecked = s.NewWindowsJoin;", SourceText.Body(code, "void ShowSettings()"));
        var click = SourceText.Body(code, "void NewWindowsJoin_Click(");
        Assert.Contains("Settings.Current.NewWindowsJoin = NewWindowsJoin.IsChecked == true;\n        Persist();", click);
    }

    [Fact]
    public void Pill_finds_the_view_overlay_and_not_Appearance()
    {
        var ids = Ids("pill").ToList();
        Assert.Contains("Overlay", ids);
        Assert.Contains("OverlayFullScreen", ids);
        Assert.DoesNotContain("Looks", ids);
    }

    [Fact]
    public void Clicking_the_page_already_picked_ends_the_search()
    {
        var nav = Body().Single(x => Name(x) == "Nav");
        Assert.Equal("Nav_PreviewMouseLeftButtonDown", (string?)nav.Attribute("PreviewMouseLeftButtonDown"));
        var body = SourceText.Body(SourceText.Read("SettingsWindow.xaml.cs"), "void Nav_PreviewMouseLeftButtonDown(");
        Assert.Contains("_searching", body);
        Assert.Contains("ListBoxItem { IsSelected: true }", body);
        Assert.Contains("SearchBox.Clear();", body);
    }

    [Fact]
    public void The_count_is_said_again_only_when_it_changes()
    {
        Assert.False(SettingsIndex.Announces("5 settings", "5 settings")); // typed a letter, same count
        Assert.True(SettingsIndex.Announces("5 settings", "3 settings"));
        Assert.True(SettingsIndex.Announces(null, "5 settings")); // the line was hidden: a new search says it
        Assert.True(SettingsIndex.Announces("1 setting", "No setting matches. Try another word."));
        var show = SourceText.Body(SourceText.Read("SettingsWindow.Search.cs"), "void ShowSearch(");
        Assert.Contains("SettingsIndex.Announces(SearchStatus.Visibility == Visibility.Visible ? SearchStatus.Text : null, said)", show);
        Assert.Contains("if (announce) UIElementAutomationPeer.CreatePeerForElement(SearchStatus)", show);
    }

    // ---- the window's wiring (source text; comments and line endings are stripped) ----

    [Fact]
    public void The_search_is_wired_to_the_index_and_Esc_clears_before_it_closes()
    {
        var code = SourceText.Read("SettingsWindow.xaml.cs");
        Assert.Contains("if (e.OriginalSource is TextBox { Text.Length: > 0 } box && box != SearchBox) { box.Clear(); Say(null); e.Handled = true; }\n"
            + "            else if (ClearSearch()) e.Handled = true;\n            else Close();", code);
        Assert.Contains("if (_searching) SearchBox.Clear();\n        ShowPage();", SourceText.Body(code, "void Nav_SelectionChanged("));
        var search = SourceText.Read("SettingsWindow.Search.cs");
        var show = SourceText.Body(search, "void ShowSearch(");
        Assert.Contains("SettingsIndex.MoreOpens(hits, page)", show);
        Assert.Contains("SettingsIndex.Status(hits.Count)", show);
        Assert.Contains("AutomationEvents.LiveRegionChanged", show);
        // A hit only shows its row: no Details to open (they are ⓘ tips now), and nothing about them to put back.
        Assert.Contains("row.Visibility = found.ContainsKey(id) ? Visibility.Visible : Visibility.Collapsed;", show);
        Assert.DoesNotContain("Descendants<Expander>", search);
        Assert.DoesNotContain("DetailsOnly", search);
        var end = SourceText.Body(search, "void EndSearch()");
        Assert.Contains("e.IsExpanded = was;", end);
        Assert.Contains("ShowPage();", end);
        Assert.Contains("ShowHelper();", end);
        Assert.Contains("SettingsIndex.IsBlank(SearchBox.Text)", SourceText.Body(search, "void Search_TextChanged("));
    }

    [Fact]
    public void The_search_box_and_its_status_line_are_named_for_a_screen_reader()
    {
        var box = Body().Single(e => Name(e) == "SearchBox");
        Assert.Equal("Search settings", (string?)box.Attribute(Auto));
        Assert.Equal("Polite", (string?)Body().Single(e => Name(e) == "SearchStatus").Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Clear search", (string?)Body().Single(e => Name(e) == "SearchClear").Attribute(Auto));
        // Before every page, so the status is the first thing on the right.
        var status = Body().Single(e => Name(e) == "SearchStatus");
        Assert.Contains(status.ElementsAfterSelf(), s => Name(s) == "GeneralPage");
    }

    [Fact]
    public void The_pages_in_the_index_and_the_Mores_in_the_window_agree()
    {
        var search = SourceText.Read("SettingsWindow.Search.cs");
        Assert.Contains("(int Page, Expander More)[] Mores => [(0, GeneralMore), (1, ViewsMore), (4, AppsMore)];", search);
        var moreByPage = SettingsIndex.All.Where(e => e.InMore).Select(e => e.Page).Distinct().Order();
        Assert.Equal([0, 1, 4], moreByPage);
    }
}
