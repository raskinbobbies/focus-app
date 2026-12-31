using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Settings revamp PR 1 (owner, 2026-12-03): the window became a left list of 7 pages with every control moved as is.
/// SettingsWindow.xaml is read as XML: each control's x:Name and handlers are still there, on the page the design says,
/// and no setting's default changed.
public class SettingsLayoutTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly string[] Events = ["Click", "Checked", "KeyDown", "TextChanged", "PreviewMouseWheel", "PreviewMouseLeftButtonDown", "SelectionChanged"];

    // One parse, so elements found by different queries compare equal.
    static readonly XElement Root = Read();
    static XElement Xaml() => Root;

    static XElement Read([CallerFilePath] string me = "") =>
        XDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", "SettingsWindow.xaml"))).Root!;

    /// Page panel, its nav name, the x:Names on it and its "Event=Handler" pairs (one per use).
    static readonly (string Panel, string Title, string[] Names, string[] Handlers)[] Layout =
    [
        ("GeneralPage", "General", ["Looks", "Startup", "Overlay", "OverlayFullScreen", "TaskOpenViews", "TaskOpenViewsStatus", "GeneralMore", "SavePower"],
            ["Checked=Look_Checked", "Checked=Look_Checked", "Checked=Look_Checked", "Click=Startup_Click", "Click=Overlay_Click",
             "Click=OverlayFullScreen_Click", "Click=TaskOpenViews_Click", "Click=SavePower_Click"]),
        ("ViewsPage", "Views & tabs", ["Areas", "Webs", "WebInBrowser", "WebBuiltIn", "SplitPanes", "NewWindowsJoin", "ViewStrip"],
            ["Checked=Area_Checked", "Checked=Area_Checked", "Checked=Area_Checked", "Checked=Web_Checked", "Checked=Web_Checked",
             "Click=SplitPanes_Click", "Click=NewWindowsJoin_Click", "Click=ViewStrip_Click"]),
        ("RulesPage", "Rules", ["NoRules", "RuleRows"], ["PreviewMouseWheel=List_PreviewMouseWheel"]),
        ("AppsPage", "Apps & windows",
            ["NoIgnored", "Ignored", "PickButton", "AppName", "Positions", "HelperState", "HelperStartButton",
             "HelperInstallButton", "HelperRemoveButton", "HiddenAdminState", "HiddenAdminButton"],
            ["PreviewMouseWheel=List_PreviewMouseWheel", "Click=Remove_Click", "Click=Pick_Click", "Click=Add_Click",
             "KeyDown=AppName_KeyDown", "TextChanged=AppName_TextChanged", "Checked=Edge_Checked", "Checked=Edge_Checked",
             "Checked=Edge_Checked", "Checked=Edge_Checked", "Click=HelperStart_Click", "Click=HelperInstall_Click",
             "Click=HelperRemove_Click", "Click=HiddenAdmin_Click"]),
        ("EmailPage", "Email & Outlook", ["OutlookCategories"], ["Click=OutlookCategories_Click"]),
        ("ShortcutsPage", "Shortcuts", ["SwitcherKey", "OverviewKey", "Keys"],
            ["Checked=SwitcherKey_Checked", "Checked=SwitcherKey_Checked", "Checked=SwitcherKey_Checked", "Click=OverviewKey_Click"]),
        ("UpdatesPage", "Updates & diagnostics", ["CheckUpdates", "UpdateVersion", "UpdateStatus", "UpdateCheckButton", "UpdateInstallButton", "ReportGlitchButton", "ReportGlitchStatus"],
            ["Click=CheckUpdates_Click", "Click=UpdateCheck_Click", "Click=UpdateInstall_Click", "Click=ReportGlitch_Click"]),
        ("HandsOffPage", "Hands off", ["NoHandsOff", "HandsOffRows", "HandsOffName"],
            ["PreviewMouseWheel=List_PreviewMouseWheel", "Click=HandsOffRemove_Click", "Click=HandsOffAdd_Click",
             "KeyDown=HandsOffName_KeyDown", "TextChanged=HandsOffName_TextChanged"]),
    ];

    // Outside every page: the search box and its parts, the nav, the scroller and the shared problem line.
    static readonly string[] Shell = ["SearchBox", "SearchClear", "SearchStatus", "Nav", "Page", "Problem"];

    static string? Name(XElement e) => (string?)e.Attribute(X + "Name");

    static IEnumerable<string> HandlersIn(IEnumerable<XElement> els) =>
        els.SelectMany(e => Events.Select(ev => e.Attribute(ev) is { } a ? $"{ev}={a.Value}" : null)).OfType<string>();

    /// Everything but Window.Resources (its templates' parts are named too).
    static IEnumerable<XElement> Body() => Xaml().Elements().Where(e => !e.Name.LocalName.Contains('.')).SelectMany(e => e.DescendantsAndSelf());

    static XElement Panel(string name) => Body().Single(e => Name(e) == name);

    [Fact]
    public void Every_control_sits_on_its_page_with_its_handlers()
    {
        foreach (var (panel, title, names, handlers) in Layout)
        {
            var p = Panel(panel);
            Assert.Equal(title, (string?)p.Attribute(XName.Get("AutomationProperties.Name")));
            Assert.Equal(names.Order(), p.Descendants().Select(Name).OfType<string>().Order());
            Assert.Equal(handlers.Order(), HandlersIn(p.Descendants()).Order());
        }
    }

    [Fact]
    public void Nothing_else_is_named_or_handled_outside_the_pages()
    {
        var pages = Layout.Select(l => Panel(l.Panel)).ToList();
        var outside = Body().Where(e => !pages.Any(p => p == e || p.Descendants().Contains(e))).ToList();
        Assert.Equal(Shell.Order(), outside.Select(Name).OfType<string>().Order());
        Assert.Equal(["Click=SearchClear_Click", "PreviewMouseLeftButtonDown=Nav_PreviewMouseLeftButtonDown", "SelectionChanged=Nav_SelectionChanged", "TextChanged=Search_TextChanged"],
            HandlersIn(outside).Order());
    }

    [Fact]
    public void Every_handler_is_defined_once_in_the_code()
    {
        var code = SourceText.Read("SettingsWindow.xaml.cs") + SourceText.Read("SettingsWindow.Rules.cs") + SourceText.Read("SettingsWindow.Search.cs");
        foreach (var h in HandlersIn(Body()).Select(p => p.Split('=')[1]).Distinct())
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(code, $@"\bvoid {h}\(object sender, "));
    }

    [Fact]
    public void Nav_lists_the_pages_in_order_with_Hands_off_last_and_set_apart()
    {
        var nav = Panel("Nav");
        Assert.Equal("Settings pages", (string?)nav.Attribute(XName.Get("AutomationProperties.Name")));
        Assert.Equal("Once", (string?)nav.Attribute(XName.Get("KeyboardNavigation.TabNavigation")));
        var items = nav.Elements(P + "ListBoxItem").ToList();
        var spoken = items.Select(i => (string?)i.Attribute(XName.Get("AutomationProperties.Name")) ?? (string?)i.Attribute("Content"));
        Assert.Equal(Layout.Select(l => l.Title), spoken);
        Assert.NotNull(items[^1].Attribute("Margin"));
        // The page list in the code follows the same order.
        var code = SourceText.Read("SettingsWindow.xaml.cs");
        Assert.Contains("StackPanel[] Pages => [" + string.Join(", ", Layout.Select(l => l.Panel)) + "];", code);
        Assert.Contains("static int _lastPage;", code);
        // The constructor picks the page (without it nothing is selected and all 7 pages show stacked); the same
        // line in Nav_SelectionChanged's fallback doesn't count.
        Assert.Matches(@"\n        ShowSettings\(\);\n        Nav\.SelectedIndex = _lastPage;", SourceText.Body(code, "SettingsWindow(ViewManager views)"));
        var picked = SourceText.Body(code, "void Nav_SelectionChanged(");
        Assert.Contains("_lastPage = Nav.SelectedIndex;\n        Say(null);", picked);
    }

    [Fact]
    public void Safety_captions_keep_their_full_text()
    {
        string Captions(string page) => string.Join("\n", Panel(page).Descendants(P + "TextBlock").Select(t => (string?)t.Attribute("Text")).OfType<string>());
        Assert.Contains("\nFocus acts as if these apps don't exist: it never looks inside their process, watches, asks, draws or holds their windows. For games with anti-cheat. Held windows go back to the desktop when added. No program can promise an anti-cheat won't flag it.\n",
            Captions("HandsOffPage"));
        Assert.Contains("\nA name without an extension gets .exe. For any other file, type its full name, e.g. BlackCipher64.aes. * matches anything.",
            Captions("HandsOffPage"));
        Assert.Contains("\nOff each time Focus starts. While off, Focus adds, removes and renames no Outlook category; emails still open as tabs.",
            Captions("EmailPage"));
    }

    [Fact]
    public void Work_area_cap_beats_the_minimum_height()
    {
        var fit = SourceText.Body(SourceText.Read("SettingsWindow.xaml.cs"), "bool FitHeight(");
        Assert.Matches(@"MaxHeight = [^;]+;\n\s*MinHeight = Math\.Min\(MinHeightWanted, MaxHeight\);", fit);
        Assert.Contains("const double MinHeightWanted = " + (string?)Xaml().Attribute("MinHeight") + ";", SourceText.Read("SettingsWindow.xaml.cs"));
    }

    [Fact]
    public void Hands_off_and_Outlook_categories_are_never_folded_away()
    {
        string[] collapsible = ["Expander", "ToggleButton", "Popup", "ContextMenu", "ToolTip"];
        foreach (var name in new[] { "HandsOffPage", "NoHandsOff", "HandsOffRows", "HandsOffName", "OutlookCategories" })
        {
            var e = Panel(name);
            Assert.DoesNotContain(e.AncestorsAndSelf(), a => collapsible.Any(c => a.Name.LocalName.StartsWith(c)));
            Assert.DoesNotContain(e.AncestorsAndSelf(), a => (string?)a.Attribute("Visibility") is "Collapsed" or "Hidden");
        }
        Assert.DoesNotContain(Panel("HandsOffPage").Descendants(), d => collapsible.Any(c => d.Name.LocalName.StartsWith(c)));
    }

    [Fact]
    public void Window_is_wide_and_resizable()
    {
        var w = Xaml();
        Assert.Equal(("720", "560", "600", "440", "CanResize"),
            ((string?)w.Attribute("Width"), (string?)w.Attribute("Height"), (string?)w.Attribute("MinWidth"),
             (string?)w.Attribute("MinHeight"), (string?)w.Attribute("ResizeMode")));
        Assert.Null(w.Attribute("SizeToContent"));
    }

    [Fact]
    public void Rail_layout_and_switches_match_Task_settings()
    {
        var w = Xaml();
        var rootGrid = w.Elements(P + "Grid").Single();
        var cols = rootGrid.Element(P + "Grid.ColumnDefinitions")!.Elements(P + "ColumnDefinition").ToList();
        Assert.Equal(2, cols.Count);
        Assert.Equal("200", (string?)cols[0].Attribute("Width"));
        Assert.Equal("*", (string?)cols[1].Attribute("Width"));

        // Right content pane has a 1 px left hairline separator.
        var rightPane = rootGrid.Elements(P + "Border").Single(b => (string?)b.Attribute("Grid.Column") == "1");
        Assert.Equal("1,0,0,0", (string?)rightPane.Attribute("BorderThickness"));
        Assert.Equal("{DynamicResource Stroke}", (string?)rightPane.Attribute("BorderBrush"));

        // Switch style uses label-left, 40x20 track flush-right, MinHeight 36, Stroke off-state border/knob.
        var sw = w.Descendants(P + "Style").Single(s => (string?)s.Attribute(X + "Key") == "Switch");
        var root = sw.Descendants(P + "Grid").Single(g => (string?)g.Attribute(X + "Name") == "Root");
        Assert.Equal("36", (string?)root.Attribute("MinHeight"));
        var track = sw.Descendants(P + "Border").Single(b => (string?)b.Attribute(X + "Name") == "Track");
        Assert.Equal(("40", "20", "1", "{DynamicResource Stroke}"),
            ((string?)track.Attribute("Width"), (string?)track.Attribute("Height"), (string?)track.Attribute("Grid.Column"), (string?)track.Attribute("BorderBrush")));
        var knob = sw.Descendants(P + "Ellipse").Single(e => (string?)e.Attribute(X + "Name") == "Knob");
        Assert.Equal(("12", "12", "{DynamicResource Stroke}"),
            ((string?)knob.Attribute("Width"), (string?)knob.Attribute("Height"), (string?)knob.Attribute("Fill")));

        // Heading style matches Task's Settings.Heading (14 SemiBold Fg).
        var heading = w.Descendants(P + "Style").Single(s => (string?)s.Attribute(X + "Key") == "Heading");
        string Setter(XElement style, string property) =>
            (string?)style.Elements(P + "Setter").Single(s => (string?)s.Attribute("Property") == property).Attribute("Value") ?? "";
        Assert.Equal("14", Setter(heading, "FontSize"));
        Assert.Equal("SemiBold", Setter(heading, "FontWeight"));
        Assert.Equal("{DynamicResource Fg}", Setter(heading, "Foreground"));

        // Segment style uses MinHeight 36; UpdateInstallButton uses PrimaryBtn with Accent/AccentFg.
        var segment = w.Descendants(P + "Style").Single(s => (string?)s.Attribute(X + "Key") == "Segment");
        Assert.Equal("36", Setter(segment, "MinHeight"));
        var primary = w.Descendants(P + "Style").Single(s => (string?)s.Attribute(X + "Key") == "PrimaryBtn");
        Assert.Equal("{DynamicResource Accent}", Setter(primary, "Background"));
        Assert.Equal("{DynamicResource AccentFg}", Setter(primary, "Foreground"));
        Assert.Equal("{StaticResource PrimaryBtn}", (string?)Panel("UpdateInstallButton").Attribute("Style"));
    }

    [Fact]
    public void Updates_nav_tab_shows_cobalt_dot_when_update_is_available_and_tab_is_unselected()
    {
        var w = Xaml();
        var navItem = w.Descendants(P + "Style").Single(s => (string?)s.Attribute(X + "Key") == "NavItem");
        var dot = navItem.Descendants(P + "Ellipse").Single(e => (string?)e.Attribute(X + "Name") == "UpdateDot");
        Assert.Equal(("6", "6", "{DynamicResource Accent}", "Collapsed", "Right"),
            ((string?)dot.Attribute("Width"), (string?)dot.Attribute("Height"), (string?)dot.Attribute("Fill"),
             (string?)dot.Attribute("Visibility"), (string?)dot.Attribute("DockPanel.Dock")));
        var trigger = navItem.Descendants(P + "MultiDataTrigger").Single(t =>
            t.Descendants(P + "Condition").Any(c => (string?)c.Attribute("Value") == "Update"));
        Assert.Contains(trigger.Descendants(P + "Condition"), c => (string?)c.Attribute("Value") == "False");
        Assert.Contains(trigger.Elements(P + "Setter"), s => (string?)s.Attribute("TargetName") == "UpdateDot" && (string?)s.Attribute("Value") == "Visible");
        Assert.Contains(trigger.Elements(P + "Setter"), s => (string?)s.Attribute("Property") == "ToolTip" && (string?)s.Attribute("Value") == "Update available");
        Assert.Contains(trigger.Elements(P + "Setter"), s => (string?)s.Attribute("Property") == "AutomationProperties.HelpText" && (string?)s.Attribute("Value") == "Update available. Open this tab to install.");

        var showUpdates = SourceText.Body(SourceText.Read("SettingsWindow.xaml.cs"), "void ShowUpdates()");
        Assert.Contains("Nav.Items[SettingsIndex.UpdatesPage] is ListBoxItem updatesTab", showUpdates);
        Assert.Contains("updatesTab.Tag = u.HasUpdate ? \"Update\" : null;", showUpdates);
    }

    [Fact]
    public void OverlayFullScreen_is_indented_under_Overlay_and_follows_its_enabled_state()
    {
        var rowId = XName.Get("SettingRow.Id", "clr-namespace:FocusApp");
        var generalRows = Panel("GeneralPage").Elements(P + "StackPanel").Where(e => e.Attribute(rowId) != null).ToList();
        var overlayIdx = generalRows.FindIndex(e => (string?)e.Attribute(rowId) == "Overlay");
        var fsIdx = generalRows.FindIndex(e => (string?)e.Attribute(rowId) == "OverlayFullScreen");
        Assert.True(overlayIdx >= 0 && fsIdx == overlayIdx + 1);
        Assert.Equal("24,8,0,0", (string?)generalRows[fsIdx].Attribute("Margin"));

        var code = SourceText.Read("SettingsWindow.xaml.cs");
        Assert.Contains("OverlayFullScreen.IsEnabled = s.ShowViewOverlay;", SourceText.Body(code, "void ShowSettings()"));
        Assert.Contains("OverlayFullScreen.IsEnabled = shown;", SourceText.Body(code, "void Overlay_Click("));
        Assert.Contains("ShowKeys();", SourceText.Body(code, "void OverviewKey_Click("));
    }

    [Fact]
    public void Minimal_pill_scrollbars_are_defined_in_SettingsWindow_resources()
    {
        var resources = Xaml().Element(P + "Window.Resources")!;
        var sbStyle = resources.Elements(P + "Style").Single(s => (string?)s.Attribute("TargetType") == "ScrollBar" && s.Attribute(X + "Key") == null);
        Assert.Equal("8", (string?)sbStyle.Elements(P + "Setter").Single(s => (string?)s.Attribute("Property") == "Width").Attribute("Value"));
        var svStyle = resources.Elements(P + "Style").Single(s => (string?)s.Attribute("TargetType") == "ScrollViewer" && s.Attribute(X + "Key") == null);
        var vBar = svStyle.Descendants(P + "ScrollBar").Single(b => (string?)b.Attribute(X + "Name") == "PART_VerticalScrollBar");
        Assert.Equal("0", (string?)vBar.Attribute("Opacity"));
        Assert.Contains(svStyle.Descendants(P + "DataTrigger"), t => ((string?)t.Attribute("Binding") ?? "").Contains("SystemParameters.HighContrast"));
    }

    [Fact]
    public void Defaults_are_unchanged()
    {
        var s = new Settings();
        Assert.Equal(Appearance.MatchWindows, s.Appearance);
        Assert.Equal(StripEdge.Right, s.StripPosition);
        Assert.Empty(s.IgnoredApps);
        Assert.Equal(TabArea.Top, s.NewTabArea);
        Assert.False(s.BuiltInWebTabs);
        Assert.Empty(s.SortRules);
        Assert.True(s.NewViewsShowTitleBars);
        Assert.True(s.ShowViewOverlay);
        Assert.True(s.ShowViewStrip);
        Assert.False(s.HideOverlayInFullScreen);
        Assert.True(s.OverviewShortcut);
        Assert.Equal(SwitcherShortcut.CtrlAltK, s.SwitcherShortcut);
        Assert.False(s.KeepEmailPanelOpen);
        Assert.True(s.SplitPanes);
        Assert.False(s.ChangeOutlookCategories);
        Assert.True(s.SaveBackgroundPower);
        Assert.True(s.NewWindowsJoin);
        Assert.False(s.AllowTaskOpenViews);
        Assert.True(s.CheckForUpdates);
    }

    [Fact]
    public void Hands_off_defaults_are_the_eleven_built_in_names()
    {
        string[] ten =
        [
            "MapleStory.exe", "nexon_launcher.exe", "NexonLauncher.exe", "BlackCipher.aes", "BlackCipher64.aes",
            "VALORANT-Win64-Shipping.exe", "vgc.exe", "FortniteClient-Win64-Shipping.exe", "EasyAntiCheat*.exe", "BEService.exe",
            "nexon_client.exe", // owner, 2026-12-07 (sweep 2 #3)
        ];
        Assert.Equal(ten, HandsOffList.Defaults);
        Assert.Equal(ten, new Settings().HandsOffApps);
    }
}
