using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Controls review batch E (owner, 2026-12-04): names, accessibility, the two list renames and the Keyboard & mouse list.
public class ControlsNamesTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XName Auto = XName.Get("AutomationProperties.Name");
    static readonly XName Tab = XName.Get("KeyboardNavigation.TabIndex");

    static XElement Xaml(string file, [CallerFilePath] string me = "") =>
        XDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", file))).Root!;

    static XElement Named(XElement root, string name) => root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    // ---- the Keyboard & mouse list ----

    static readonly Func<int, bool> None = _ => false;
    static readonly Func<int, bool> All = _ => true;

    static IEnumerable<string> Keys(IEnumerable<ShortcutGroup> groups) => groups.SelectMany(g => g.Rows).Select(r => r.Keys);

    [Fact]
    public void Global_keys_are_listed_only_when_registered()
    {
        var off = ShortcutList.Build(None, overviewShortcut: false);
        Assert.Equal(["In a view", "Mouse"], off.Select(g => g.Name)); // no Anywhere group at all
        Assert.DoesNotContain(Keys(off), k => k.StartsWith("Alt+") || k.StartsWith("Ctrl+Alt"));

        var on = ShortcutList.Build(All, overviewShortcut: true);
        Assert.Equal(["Anywhere", "In a view", "Mouse"], on.Select(g => g.Name));
        Assert.Equal(["Alt+`", "Ctrl+Alt+K", "Ctrl+Alt+1–9", "Ctrl+Alt+0", "Alt+Q", "Ctrl+Alt+G"], on[0].Rows.Select(r => r.Keys));
    }

    [Fact]
    public void Each_global_key_follows_its_own_registration()
    {
        Assert.Equal(["Ctrl+Alt+K"], Keys(ShortcutList.Build(id => id == HotkeyIds.Switcher, false)).Take(1));
        Assert.Equal(["Alt+`"], Keys(ShortcutList.Build(id => id == HotkeyIds.CycleNext, false)).Take(1));
        Assert.Equal(["Ctrl+Alt+0"], Keys(ShortcutList.Build(id => id == HotkeyIds.DigitBase, false)).Take(1));
        Assert.Equal(["Ctrl+Alt+G"], Keys(ShortcutList.Build(id => id == HotkeyIds.Glitch, false)).Take(1));
        // A digit given up because AltGr types with it is left out; the others stay.
        var german = ShortcutList.Build(id => id is >= HotkeyIds.DigitBase + 1 and <= HotkeyIds.DigitBase + 9 && id != HotkeyIds.DigitBase + 7 && id != HotkeyIds.DigitBase + 8, false);
        Assert.Equal("Ctrl+Alt+1, 2, 3, 4, 5, 6, 9", german[0].Rows.Single().Keys);
        Assert.DoesNotContain("Ctrl+Alt+0", Keys(german));
    }

    [Fact]
    public void Alt_Q_follows_its_setting_and_not_the_registration()
    {
        Assert.Contains("Alt+Q", Keys(ShortcutList.Build(None, overviewShortcut: true)));
        Assert.DoesNotContain("Alt+Q", Keys(ShortcutList.Build(All, overviewShortcut: false)));
    }

    [Fact]
    public void Every_line_has_keys_and_a_sentence_and_none_repeats()
    {
        var rows = ShortcutList.Build(All, true).SelectMany(g => g.Rows).ToList();
        Assert.All(rows, r => { Assert.False(string.IsNullOrWhiteSpace(r.Keys)); Assert.EndsWith(".", r.Does); });
        Assert.Equal(rows.Count, rows.Select(r => r.Keys).Distinct().Count());
        Assert.DoesNotContain(rows, r => r.Does.Contains("email panel", StringComparison.OrdinalIgnoreCase));
        var pillRightClick = rows.Single(r => r.Keys == "Right-click the view name");
        Assert.Contains("rename, colour, split, park, close", pillRightClick.Does);
        Assert.DoesNotContain("title bars", pillRightClick.Does, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_listed_window_keys_are_the_ones_the_window_handles()
    {
        var code = SourceText.Read("ViewWindow.xaml.cs");
        foreach (var key in new[] { "Key.T", "Key.W", "Key.L", "Key.F2", "Key.F6", "Key.Tab" })
            Assert.Contains("e.Key == " + key, code);
        var listed = Keys(ShortcutList.Build(All, true)).ToList();
        foreach (var k in new[] { "Ctrl+T", "Ctrl+W", "Ctrl+L", "F2", "F6", "Delete", "Ctrl+Space", "Esc" }) Assert.Contains(k, listed);
    }

    [Fact]
    public void Settings_shows_the_list_from_what_is_registered_and_it_is_searchable()
    {
        Assert.Contains("ShowKeys();", SourceText.Body(SourceText.Read("SettingsWindow.xaml.cs"), "void ShowSettings()"));
        Assert.Contains("Keys.ItemsSource = ShortcutList.Build(_views.HotkeyRegistered, s.OverviewShortcut, s.SwitcherShortcut, _views.SwitcherConflict);", SourceText.Body(SourceText.Read("SettingsWindow.xaml.cs"), "void ShowKeys()"));
        Assert.Contains("public bool HotkeyRegistered(int id) => _hotkeys?.IsRegistered(id) == true;", SourceText.Read("ViewManager.GettingAround.cs"));
        Assert.Contains("public bool IsRegistered(int id) => _registered.ContainsKey(id);", SourceText.Read("Hotkeys.cs"));
        var e = SettingsIndex.All.Single(s => s.Id == "Keys");
        Assert.Equal((5, "Keyboard & mouse", false), (e.Page, e.Title, e.InMore));
        foreach (var word in new[] { "keyboard", "shortcut", "hotkey", "mouse", "wheel", "middle", "ctrl", "f2", "esc" })
            Assert.Contains("Keys", SettingsIndex.Search(word).Select(h => h.Entry.Id));
    }

    // ---- the view window ----

    [Fact]
    public void The_email_button_is_removed_and_the_tab_order_has_no_two_stops_alike()
    {
        var row = Xaml("ViewWindow.xaml");
        Assert.DoesNotContain(row.Descendants(), e => (string?)e.Attribute(X + "Name") is "EmailButton" or "EmailBadge");
        // Every stop in the window-wide group has its own index (the pill and its rename box share 1: only one shows),
        // moving strictly left-to-right across TopRow before Row 1 (AddressBar, Reload).
        var stops = row.Descendants().Select(e => (Name: (string?)e.Attribute(X + "Name"), Index: (string?)e.Attribute(Tab)))
            .Where(s => s.Index != null && s.Name != "RenameBox").Select(s => s.Index!).ToList();
        Assert.Equal(stops.Count, stops.Distinct().Count());
        int TabOf(string name) => int.Parse((string)Named(row, name).Attribute(Tab)!);
        Assert.True(TabOf("Pill") < TabOf("AddButton"));
        Assert.True(TabOf("AddButton") < TabOf("EmailTabs"));
        Assert.True(TabOf("EmailTabs") < TabOf("TaskKeepGoingButton"));
        Assert.True(TabOf("TaskKeepGoingButton") < TabOf("TaskDoneButton"));
        Assert.True(TabOf("TaskDoneButton") < TabOf("TaskSnoozeButton"));
        Assert.True(TabOf("TaskSnoozeButton") < TabOf("TaskNoteButton"));
        Assert.True(TabOf("TaskNoteButton") < TabOf("UpdatePillButton"));
        Assert.True(TabOf("UpdatePillButton") < TabOf("PopButton"));
        Assert.True(TabOf("PopButton") < TabOf("OverviewButton"));
        Assert.True(TabOf("OverviewButton") < TabOf("MaxButton"));
        Assert.True(TabOf("MaxButton") < TabOf("AddressBar"));
        Assert.Equal("Switch view · scroll to step · right-click to rename, colour, split, park, or close",
            (string?)Named(row, "Pill").Attribute("ToolTip"));
    }

    [Fact]
    public void The_overview_tooltip_names_Alt_Q_only_while_the_shortcut_is_on()
    {
        Assert.Equal("Overview of all views (Alt+Q)", OverviewKeys.Tip(true));
        Assert.Equal("Overview of all views", OverviewKeys.Tip(false));
        var button = Named(Xaml("ViewWindow.xaml"), "OverviewButton");
        Assert.DoesNotContain("Alt+Q", (string)button.Attribute("ToolTip")!); // never fixed in the XAML
        Assert.Equal("OverviewButton_ToolTipOpening", (string?)button.Attribute("ToolTipOpening"));
        Assert.Contains("OverviewButton.ToolTip = OverviewKeys.Tip(Settings.Current.OverviewShortcut);", SourceText.Read("ViewWindow.xaml.cs"));
        Assert.Contains("OverviewHalf.ToolTip = OverviewKeys.Tip(Settings.Current.OverviewShortcut);", SourceText.Read("ViewOverlay.xaml.cs"));
    }

    [Fact]
    public void The_empty_state_says_Add_open_window_like_the_menu()
    {
        var button = Xaml("ViewWindow.xaml").Descendants(P + "Button").Single(b => (string?)b.Attribute("Click") == "AddWindow_Click" && (string?)b.Attribute(Auto) is "Add open window");
        Assert.Contains(button.Descendants(P + "TextBlock"), t => (string?)t.Attribute("Text") == "Add open window");
        Assert.DoesNotContain(button.Descendants(P + "TextBlock"), t => (string?)t.Attribute("Text") == "Add window");
    }

    // ---- one name for each thing ----

    [Fact]
    public void New_view_is_one_menu_row_with_the_Add_glyph_everywhere()
    {
        var glyph = SourceText.Read("NewViewItem.cs");
        Assert.Contains("public const string Text = \"New view\";", glyph);
        Assert.Contains("Header = Text", glyph);
        Assert.Contains("Text = ((char)0xE710).ToString()", glyph);
        Assert.Contains("Icon = glyph", glyph);
        var vw = SourceText.Read("ViewWindow.xaml.cs");
        Assert.DoesNotContain("\"+ New view\"", vw);
        Assert.DoesNotContain("Header = \"New view\"", vw);
        Assert.Contains("var add = NewViewItem.Make();", vw);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(vw, @"NewViewItem\.Make\(\)").Count); // the view menu and Move to view
        // The minimal tray menu no longer lists New view.
        var tray = SourceText.Read("Tray.cs");
        Assert.DoesNotContain("NewViewItem", tray);
        Assert.DoesNotContain("New view", tray);
        // The pill's list and the drop strip already use this text and glyph.
        Assert.Contains("new SwitcherItem(\"New view\", null, AddGlyph,", SourceText.Read("ViewOverlay.xaml.cs"));
        Assert.Contains("AddTarget(\"New view\", null);", SourceText.Read("DropStrip.cs"));
    }

    [Fact]
    public void The_floating_view_switcher_is_called_that_in_Settings_and_removed_from_the_tray()
    {
        Assert.DoesNotContain("Show floating view switcher", SourceText.Read("Tray.cs"));
        Assert.DoesNotContain("Show view overlay", SourceText.Read("Tray.cs"));
        var settings = Xaml("SettingsWindow.xaml");
        var shown = settings.Descendants().SelectMany(e => new[] { (string?)e.Attribute("Content"), (string?)e.Attribute("Text"), (string?)e.Attribute(Auto) }).OfType<string>().ToList();
        Assert.Contains("Show floating view switcher", shown);
        Assert.Contains("Hide floating view switcher in full-screen apps", shown);
        Assert.DoesNotContain(shown, s => s.Contains("view overlay", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["Show floating view switcher", "Hide floating view switcher in full-screen apps"],
            SettingsIndex.All.Where(e => e.Id is "Overlay" or "OverlayFullScreen").Select(e => e.Title));
        Assert.Contains("overlay", SettingsIndex.All.Single(e => e.Id == "Overlay").Keywords); // the old name still finds it
    }

    [Fact]
    public void Focus_strip_says_Drop_into_Focus_view()
    {
        // The admin helper's own strip keeps its text: a helper source change needs a shipped helper update.
        Assert.Contains("Refusal ?? \"Drop into Focus view\"", SourceText.Read("DropStrip.cs"));
    }

    // ---- the two lists ----

    [Fact]
    public void The_two_lists_are_named_and_each_says_how_it_differs()
    {
        var settings = Xaml("SettingsWindow.xaml");
        string Row(string id) => string.Join("\n", settings.Descendants(P + "TextBlock").Where(t => Under(t, id)).Select(t => (string?)t.Attribute("Text")));
        var dont = Row("Ignored");
        var off = Row("HandsOffRows");
        Assert.Contains("Don't add automatically", dont);
        Assert.Contains("For games, use Hands off.", dont);
        Assert.Contains("Hands off (never touch)", off);
        Assert.Contains("Stricter than Don't add automatically", off);
        Assert.DoesNotContain("Ignored apps", dont, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["Don't add automatically", "Hands off (never touch)"], SettingsIndex.All.Where(e => e.Id is "Ignored" or "HandsOffRows").Select(e => e.Title));
        // The old name still finds the first list; the page and its nav name stay "Hands off".
        Assert.Contains("Ignored", SettingsIndex.Search("ignored").Select(h => h.Entry.Id));
        Assert.Equal("Hands off", SettingsIndex.Pages[7]);
    }

    static bool Under(XElement e, string rowId) =>
        e.Ancestors().Any(a => (string?)a.Attribute(XName.Get("SettingRow.Id", "clr-namespace:FocusApp")) == rowId);

    [Fact]
    public void Settings_messages_use_the_new_list_name()
    {
        var code = SourceText.Read("SettingsWindow.xaml.cs");
        Assert.Contains("is already in the Don't add automatically list.", code);
        Assert.DoesNotContain("already ignored", code, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("public string RemoveLabel => $\"Remove {Name} from the Don't add automatically list\";", code);
    }
}
