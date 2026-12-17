using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Settings revamp PR 2 (owner, 2026-12-03): each setting is a title and one plain line, and rarely used settings sit in
/// a closed "More" at the bottom of their page. PR 5 (owner, 2026-12-04): the long text sits in a small ⓘ beside the
/// title, shown as a tooltip, instead of a "Details" drop-down. Nothing is deleted.
public class SettingsRowsTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XName Auto = XName.Get("AutomationProperties.Name");
    static readonly XName Help = XName.Get("AutomationProperties.HelpText");

    static readonly XElement Root = Read();

    static XElement Read([CallerFilePath] string me = "") =>
        XDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", "SettingsWindow.xaml"))).Root!;

    static string? Name(XElement e) => (string?)e.Attribute(X + "Name");
    static IEnumerable<XElement> Body() => Root.Elements().Where(e => !e.Name.LocalName.Contains('.')).SelectMany(e => e.DescendantsAndSelf());
    static XElement Named(string n) => Body().Single(e => Name(e) == n);
    static IEnumerable<XElement> Expanders() => Body().Where(e => e.Name == P + "Expander");
    static bool Is(XElement e, string style) => (string?)e.Attribute("Style") == "{StaticResource " + style + "}";
    static IEnumerable<XElement> Mores() => Expanders().Where(e => Is(e, "More"));
    static IEnumerable<XElement> Tips() => Body().Where(e => e.Name == P + "Button" && Is(e, "InfoTip"));

    /// Each ⓘ's name and long text: the 15 Details texts of feat/fractal #267 (a copy; what the drop-downs held).
    static readonly (string Name, string Text)[] Details267 =
    [
        ("About: Appearance", "Focus's own windows, the view buttons and built-in web tabs. Apps you add keep their own look. Windows high contrast always wins."),
        ("About: Show floating view switcher", "A small pill over every app with the current view. Click it to switch views, drag it to move it."),
        ("About: Hide floating view switcher in full-screen apps", "Off: the pill stays over full-screen videos, games and browsers. On: it hides while an app is full screen on its monitor."),
        ("About: Save power for apps in background views", "An app whose only windows are in views you can't see runs in Windows efficiency mode (EcoQoS) until one of them shows. Apps playing sound, remote desktops, virtual machines and apps in Don't add automatically are left alone."),
        ("About: New tabs go to", "The tab area a new tab joins. Right-click any tab and pick Move to for another area."),
        ("About: Web tabs open in", "Where New web tab (Ctrl+T) opens. A default-browser window is an app tab with your logins, extensions and history."),
        ("About: Show app title bars in new views", "Each view can still change this from its pill's right-click menu."),
        ("About: New windows join their view", "On: a window an app in a view opens (a pop-up, a dialog, another document) joins that view as a tab. Off: it opens on the desktop, unless a rule on the Rules page matches it. A rule on the Rules page that matches a new window sorts it first and wins over this."),
        ("About: Split panes", "On: a view saved with split panes shows one window in each pane. Off: it shows as one pane, and its split is kept for when you turn this on."),
        ("About: Overview shortcut (Alt+Q)", "Alt+Q shows all views at once. While on, Focus takes Alt+Q from every app (Office uses it for its Search box), except a Hands off app in front, and, once you have opened the overview, keeps a picture of each shown app about once a minute. The buttons open the overview either way."),
        ("About: Rules", "New windows and new mail that go to a view by themselves. Make one from a tab's or an email's right-click menu: Always put … here."),
        ("About: Don't add automatically", "These apps never show the drop strip, never join a view on their own, and can't be picked in Add open window."),
        ("About: Drop strip position", "Where the strip appears while you drag a window. It moves on the next drag."),
        ("About: Keep email panel open", "Off: the email panel hides by itself 2 seconds after the pointer leaves it. On: it stays until you hide it."),
        ("About: Let Focus change Outlook categories", "On: Focus adds a \"Focus: view name\" category to emails you put in a view, renames it when you rename the view, and uses it for replies and mail rules. Outlook may sync categories to your mail account, where others with access can see them. Off: Focus never adds, removes or renames a category. Emails still open as tabs. You can't add emails to the email panel, and replies and mail rules don't go to views. Categories already on emails stay as they are. This is off each time Focus starts."),
    ];

    /// Info tips added for new settings after feat/fractal #267.
    static readonly (string Name, string Text)[] AddedTips =
    [
        ("About: Connect with Task", "Off by default. Connects locally for your Windows account only — nothing leaves your PC. While on, Task can open or update views, Focus can finish or snooze tasks, add next-step notes, create tasks from tabs or emails, sync your theme, and suggest view names using Task's local AI."),
    ];

    /// The x:Names inside each page's More (none for a page that has none).
    static readonly (string Page, string? More, string[] Held)[] MoreOf =
    [
        ("GeneralPage", "GeneralMore", ["OverlayFullScreen", "SavePower"]),
        ("ViewsPage", "ViewsMore", ["TitleBars", "NewWindowsJoin"]),
        ("SplitPage", null, []),
        ("RulesPage", null, []),
        ("AppsPage", "AppsMore", ["HelperState", "HelperStartButton", "HelperInstallButton", "HelperRemoveButton", "HiddenAdminState", "HiddenAdminButton"]),
        ("EmailPage", null, []),
        ("ShortcutsPage", null, []),
        ("UpdatesPage", null, []),
        ("HandsOffPage", null, []),
    ];

    [Fact]
    public void Each_page_More_holds_exactly_the_specs_More_items()
    {
        foreach (var (page, more, held) in MoreOf)
        {
            var inPage = Named(page).Descendants().Where(e => Is(e, "More")).ToList();
            if (more == null) { Assert.Empty(inPage); continue; }
            var m = Assert.Single(inPage);
            Assert.Equal(more, Name(m));
            Assert.Equal(held.Order(), m.Descendants().Select(Name).OfType<string>().Order());
        }
        Assert.Equal(3, Mores().Count());
    }

    [Fact]
    public void The_only_drop_downs_are_the_three_Mores_and_they_are_closed_by_default()
    {
        Assert.All(Expanders(), e => Assert.NotEqual("True", (string?)e.Attribute("IsExpanded")));
        Assert.All(Expanders(), e => Assert.True(Is(e, "More")));
        Assert.Equal(3, Expanders().Count());
        // The Details style and its template are gone, and nothing refers to them.
        Assert.DoesNotContain(Root.Descendants(), e => (string?)e.Attribute(X + "Key") == "Details" || (string?)e.Attribute("Style") == "{StaticResource Details}");
        Assert.DoesNotContain(Body(), e => ((string?)e.Attribute(Auto) ?? "").StartsWith("Details:"));
    }

    [Fact]
    public void Every_former_Details_text_is_exactly_once_an_info_tip_with_its_name()
    {
        var expected = Details267.Concat(AddedTips).ToList();
        var tips = Tips().Select(t => ((string?)t.Attribute(Auto) ?? "", (string?)t.Attribute(Help) ?? "")).ToList();
        Assert.Equal(expected.Count, tips.Count);
        Assert.Equal(expected.Order(), tips.Order()); // each name and text, once, none lost or changed
        Assert.Equal(tips.Count, tips.Select(t => t.Item1).Distinct().Count());
        Assert.Equal(tips.Count, tips.Select(t => t.Item2).Distinct().Count());
    }

    [Fact]
    public void An_info_tip_is_a_focusable_button_whose_tooltip_shows_its_text_in_a_wrapping_box_that_stays_while_hovered()
    {
        Assert.All(Tips(), t =>
        {
            // One ToolTip, in the InfoToolTip style (which reads the button's HelpText), and no text of its own.
            var tip = Assert.Single(t.Elements(P + "Button.ToolTip")).Elements().Single();
            Assert.Equal(P + "ToolTip", tip.Name);
            Assert.Equal("{StaticResource InfoToolTip}", (string?)tip.Attribute("Style"));
            Assert.Null(tip.Attribute("Content"));
            Assert.Empty(tip.Elements());
            Assert.Null(t.Attribute("Focusable")); // from the style, which sets it true
            Assert.Null(t.Attribute("IsTabStop")); // so Tab reaches it
        });
        string Setter(XElement style, string property) =>
            (string?)style.Elements(P + "Setter").Single(s => (string?)s.Attribute("Property") == property).Attribute("Value") ?? "";
        XElement Style(string key) => Root.Descendants(P + "Style").Single(s => (string?)s.Attribute(X + "Key") == key);
        var button = Style("InfoTip");
        Assert.Equal("True", Setter(button, "Focusable"));
        Assert.Equal("150", Setter(button, "ToolTipService.InitialShowDelay"));
        Assert.Equal("60000", Setter(button, "ToolTipService.ShowDuration"));
        var tooltip = Style("InfoToolTip");
        Assert.Equal("360", Setter(tooltip, "MaxWidth"));
        Assert.Contains("PlacementTarget.(AutomationProperties.HelpText)", Setter(tooltip, "Content"));
        Assert.Contains("TextWrapping=\"Wrap\"", tooltip.Descendants(P + "TextBlock").Single().ToString());
    }

    [Fact]
    public void Tab_focus_opens_the_info_tip_and_leaving_closes_it()
    {
        var style = Root.Descendants(P + "Style").Single(s => (string?)s.Attribute(X + "Key") == "InfoTip");
        var events = style.Elements(P + "EventSetter").ToDictionary(e => (string)e.Attribute("Event")!, e => (string)e.Attribute("Handler")!);
        Assert.Equal("InfoTip_GotKeyboardFocus", events["GotKeyboardFocus"]);
        Assert.Equal("InfoTip_LostKeyboardFocus", events["LostKeyboardFocus"]);
        var code = SourceText.Read("SettingsWindow.Info.cs");
        var got = SourceText.Body(code, "void InfoTip_GotKeyboardFocus(");
        Assert.Contains("InputManager.Current.MostRecentInputDevice is not KeyboardDevice", got);
        Assert.Contains("tip.PlacementTarget = button;\n        tip.IsOpen = true;", got);
        Assert.Contains("tip.IsOpen = false;", SourceText.Body(code, "void InfoTip_LostKeyboardFocus("));
    }

    [Fact]
    public void Each_info_tip_sits_in_the_row_of_its_setting_beside_its_title_and_the_long_text_is_not_the_visible_line()
    {
        foreach (var t in Tips())
        {
            var row = t.Ancestors().First(a => a.Attribute(XName.Get("SettingRow.Id", "clr-namespace:FocusApp")) != null);
            // Beside the title: with the heading, or with the switch, in one panel.
            var beside = t.Parent!.Elements().Where(e => e != t).ToList();
            Assert.Contains(beside, e => e.Name == P + "CheckBox" || (e.Name == P + "TextBlock" && ((string?)e.Attribute("Style")) == "{StaticResource Heading}"));
            // And the visible text of the row never repeats the long text.
            var help = (string)t.Attribute(Help)!;
            Assert.DoesNotContain(row.Descendants(P + "TextBlock"), tb => (string?)tb.Attribute("Text") == help);
        }
    }

    [Fact]
    public void Hands_off_and_Outlook_categories_are_in_no_More()
    {
        foreach (var n in new[] { "HandsOffPage", "NoHandsOff", "HandsOffRows", "HandsOffName", "OutlookCategories" })
            Assert.DoesNotContain(Named(n).AncestorsAndSelf(), a => a.Name == P + "Expander");
        Assert.DoesNotContain(Named("HandsOffPage").Descendants(), e => e.Name == P + "Expander");
        // Its "Off each time Focus starts" line stays visible, beside the switch, not in Details.
        var line = Named("EmailPage").Descendants(P + "TextBlock").Single(t => ((string?)t.Attribute("Text") ?? "").StartsWith("Off each time Focus starts."));
        Assert.DoesNotContain(line.Ancestors(), a => a.Name == P + "Expander");
        // Beside the switch, in its row: the switch sits with its ⓘ in one panel, and the line follows that panel.
        Assert.Equal(Named("OutlookCategories").Parent!.Parent, line.Parent);
        Assert.Same(Named("OutlookCategories").Parent, line.ElementsBeforeSelf().Last());
        Assert.DoesNotContain(Named("HandsOffPage").Descendants(P + "Button"), b => Is(b, "InfoTip")); // Hands off page unchanged
    }

    [Fact]
    public void Split_panes_page_says_where_to_split_in_plain_sight()
    {
        var page = Named("SplitPage");
        var line = page.Descendants(P + "TextBlock").Select(t => (string?)t.Attribute("Text")).OfType<string>().Single(t => t.Contains("Split right"));
        // It names the menus that really hold the entries: the tab's, the view menu (left-click), the pill's right-click.
        Assert.Contains("Split right with this tab", line);
        Assert.Contains("view menu (click the view's name)", line);
        Assert.Contains("right-click menu", line);
        Assert.Contains("Turning this off hides", line);
        var index = SettingsIndex.All.Single(r => r.Id == "SplitPanes");
        Assert.Contains("Split right with this tab", index.Description);
    }

    /// Every caption and help text the settings had before this PR (feat/fractal 20afbbc), as a visible Text now.
    static readonly string[] Before =
    [
        "Focus's own windows, the view buttons and built-in web tabs. Apps you add keep their own look. Windows high contrast always wins.",
        "The tab area a new tab joins. Right-click any tab and pick Move to for another area.",
        "Where New web tab (Ctrl+T) opens. A default-browser window is an app tab with your logins, extensions and history.",
        "New windows and new mail that go to a view by themselves. Make one from a tab's or an email's right-click menu: Always put … here.",
        "These apps never show the drop strip, never join a view on their own, and can't be picked in Add open window.",
        "Where the strip appears while you drag a window. It moves on the next drag.",
        "Focus acts as if these apps don't exist: it never looks inside their process, watches, asks, draws or holds their windows. For games with anti-cheat. Held windows go back to the desktop when added. No program can promise an anti-cheat won't flag it.",
        "A name without an extension gets .exe. For any other file, type its full name, e.g. BlackCipher64.aes. * matches anything.",
        "Off each time Focus starts. While off, Focus adds, removes and renames no Outlook category; emails still open as tabs.",
        "Focus starts in the tray when you sign in.",
        "A small pill over every app with the current view. Click it to switch views, drag it to move it.",
        "Off: the pill stays over full-screen videos, games and browsers. On: it hides while an app is full screen on its monitor.",
        "An app whose only windows are in views you can't see runs in Windows efficiency mode (EcoQoS) until one of them shows. Apps playing sound, remote desktops, virtual machines and apps in Don't add automatically are left alone.",
        "Each view can still change this from its pill's right-click menu.",
        "On: a view saved with split panes shows one window in each pane. Off: it shows as one pane, and its split is kept for when you turn this on.",
        "Alt+Q shows all views at once. While on, Focus takes Alt+Q from every app (Office uses it for its Search box), except a Hands off app in front, and, once you have opened the overview, keeps a picture of each shown app about once a minute. The buttons open the overview either way.",
        "Off: the email panel hides by itself 2 seconds after the pointer leaves it. On: it stays until you hide it.",
        "On: Focus adds a \"Focus: view name\" category to emails you put in a view, renames it when you rename the view, and uses it for replies and mail rules. Outlook may sync categories to your mail account, where others with access can see them. Off: Focus never adds, removes or renames a category. Emails still open as tabs. You can't add emails to the email panel, and replies and mail rules don't go to views. Categories already on emails stay as they are. This is off each time Focus starts.",
    ];

    [Fact]
    public void Every_caption_and_help_text_from_before_is_still_shown()
    {
        // A visible Text, or (the long ones) the HelpText of an ⓘ.
        var shown = Body().Where(e => e.Name == P + "TextBlock").Select(t => (string?)t.Attribute("Text")).OfType<string>()
            .Concat(Tips().Select(t => (string)t.Attribute(Help)!)).ToHashSet();
        foreach (var text in Before) Assert.Contains(text, shown);
        // The help texts a screen reader reads are still there too.
        var help = Body().Select(e => (string?)e.Attribute(Help)).OfType<string>().ToHashSet();
        foreach (var n in new[] { "Startup", "Overlay", "OverlayFullScreen", "SavePower", "TitleBars", "SplitPanes", "OverviewKey", "KeepMail", "OutlookCategories" })
            Assert.Contains((string)Named(n).Attribute(Help)!, Before);
        Assert.True(help.Count >= 9);
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, true)]   // needs an update or has a problem
    [InlineData(false, 1, true)]  // admin windows an earlier session left hidden
    [InlineData(false, 3, true)]
    [InlineData(true, 2, true)]
    public void Apps_More_opens_itself_only_when_something_needs_attention(bool helperNeedsAttention, int hidden, bool opens) =>
        Assert.Equal(opens, SettingsMore.AppsOpensItself(helperNeedsAttention, hidden));

    [Fact]
    public void ShowHelper_feeds_the_rule_from_the_helper_state_and_the_hidden_count()
    {
        var body = SourceText.Body(SourceText.Read("SettingsWindow.xaml.cs"), "void ShowHelper()");
        Assert.Contains("SettingsMore.AppsOpensItself(s is HelperInstall.State.Mismatch or HelperInstall.State.Unsafe or HelperInstall.State.NoPin, n))\n            AppsMore.IsExpanded = true;", body);
    }
}
