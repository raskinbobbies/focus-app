using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Empty state refresh: cobalt two-pane Focus mark at 48 px and a "Create new view" button when no views exist.
public class EmptyStateTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XName Auto = XName.Get("AutomationProperties.Name");

    static string RawXaml(string file, [CallerFilePath] string me = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", file));

    static XElement Xaml(string file, [CallerFilePath] string me = "") =>
        XDocument.Parse(RawXaml(file, me)).Root!;

    static XElement Named(XElement root, string name) =>
        root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void Empty_state_uses_new_cobalt_two_pane_mark_without_old_icon_colours()
    {
        var raw = RawXaml("ViewWindow.xaml");
        Assert.DoesNotContain("#FFC53D", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("#4F8BFF", raw, StringComparison.OrdinalIgnoreCase);

        var hint = Named(Xaml("ViewWindow.xaml"), "EmptyHint");
        var icon = hint.Element(P + "Viewbox");
        Assert.NotNull(icon);
        Assert.Equal("48", (string?)icon.Attribute("Width"));
        Assert.Equal("48", (string?)icon.Attribute("Height"));

        var fills = icon.Descendants(P + "Rectangle").Select(r => (string?)r.Attribute("Fill")).ToList();
        Assert.Contains("#2563EB", fills);
        Assert.Contains("#FFFFFF", fills);
        Assert.Contains("#87A9F4", fills);
    }

    [Fact]
    public void No_views_empty_state_has_Create_new_view_button_wired_to_NewView()
    {
        var panel = Named(Xaml("ViewWindow.xaml"), "NoViewsButtons");
        Assert.Equal("Collapsed", (string?)panel.Attribute("Visibility"));

        var button = Assert.Single(panel.Descendants(P + "Button"));
        Assert.Equal("Create new view", (string?)button.Attribute(Auto));
        Assert.Contains(button.Descendants(P + "TextBlock"), t => (string?)t.Attribute("Text") == "Create new view");
        Assert.Contains(button.Descendants(P + "TextBlock"), t => (string?)t.Attribute("Text") == "\uE710");

        var handler = (string?)button.Attribute("Click");
        Assert.False(string.IsNullOrWhiteSpace(handler));

        var code = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains($"void {handler}(object sender, RoutedEventArgs e) => _views.NewView();", code);
    }

    [Fact]
    public void UpdateEmpty_toggles_NoViewsButtons_and_EmptyButtons_for_null_workspace()
    {
        var body = SourceText.Body(SourceText.Read("ViewWindow.xaml.cs"), "void UpdateEmpty()");
        Assert.Contains("_ws == null", body);
        Assert.Contains("TaskbarRules.DescribeEmptyState(!unbound, _views.Views.Count)", body);
        Assert.Contains("NoViewsButtons.Visibility =", body);
        Assert.Contains("UnboundViewsButtons.Visibility =", body);
        Assert.Contains("EmptyButtons.Visibility =", body);
        Assert.Contains("AddButton.IsEnabled = !unbound;", body);
        Assert.Contains("PopButton.IsEnabled = !unbound;", body);
        Assert.Contains("OverviewButton.IsEnabled = state.OverviewEnabled;", body);

        var noViews = TaskbarRules.DescribeEmptyState(hasBoundView: false, totalViews: 0);
        Assert.Equal("No views yet", noViews.Title);
        Assert.False(noViews.OverviewEnabled);

        var emptyView = TaskbarRules.DescribeEmptyState(hasBoundView: true, totalViews: 1);
        Assert.Equal("This view is empty", emptyView.Title);
        Assert.True(emptyView.OverviewEnabled);

        var unbound = TaskbarRules.DescribeEmptyState(hasBoundView: false, totalViews: 2);
        Assert.Equal("All views are popped out or parked", unbound.Title);
        Assert.True(unbound.OverviewEnabled);
    }

    [Fact]
    public void Zero_view_guards_block_ToggleOverview_ShowAll_and_ShowAll_menu_item()
    {
        var overview = SourceText.Body(SourceText.Read("ViewManager.Overview.cs"), "public void ToggleOverview(string how)");
        Assert.Contains("if (Quitting || Views.Count == 0) return;", overview);

        var showAll = SourceText.Body(SourceText.Read("ViewManager.GettingAround.cs"), "public void ShowAll()");
        Assert.Contains("if (Quitting || Views.Count == 0) return;", showAll);

        var pillClick = SourceText.Body(SourceText.Read("ViewWindow.xaml.cs"), "void Pill_Click(");
        RestoreListedTests.InOrder(pillClick,
            "var add = NewViewItem.Make();",
            "menu.Items.Add(add);",
            "if (_workspaces.Count > 0)",
            "Header = \"Show all windows\"");
    }

    [Fact]
    public void Store_FromSaved_preserves_MainPlacement_for_saved_zero_view_file()
    {
        var fromSaved = SourceText.Body(SourceText.Read("Models.cs"), "FromSaved(SavedState? s)");
        RestoreListedTests.InOrder(fromSaved,
            "if (s is { Workspaces: not null } && views.Count == 0)",
            "return ([], null, s.MainPlacement?.Validated());");
    }

    [Fact]
    public void Closing_last_view_keeps_main_window_unbound_and_shows_Undo_toast()
    {
        var vm = SourceText.Read("ViewManager.cs");
        var closeNow = SourceText.Body(vm, "public void CloseViewNow(Workspace ws)");
        Assert.Contains("Views.Count < 1", closeNow);
        Assert.DoesNotContain("Views.Count < 2", closeNow);

        var closeUndo = SourceText.Body(vm, "void CloseWithUndo(");
        RestoreListedTests.InOrder(closeUndo,
            "var hasOther = Views.Any(Other);",
            "if (nextShared != null) w.SwitchTo(nextShared);",
            "else if (hasOther) w.Unbind();",
            "else { w.Unbind(); w.EnterCompactEmpty(); }",
            "host = shown",
            "w is { Shared: true } ? w : OpenEmptyMain()",
            "if (onScreen && w!.Shared && w.View == null && hasOther)",
            "HideMainIfOtherVisible(w, \"delete view left no docked view\", keepToast: true);",
            "host.ShowToast(text, \"Undo\", () => Restore(closed));");

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var viewRow = SourceText.Body(vw, "Grid ViewRow(Workspace v, ContextMenu menu)");
        Assert.Contains("IsEnabled = _workspaces.Count >= 1", viewRow);
        Assert.DoesNotContain("The last view can't be closed", viewRow);

        var pillClick = SourceText.Body(vw, "void Pill_Click(");
        Assert.DoesNotContain("if (_ws == null) return;", pillClick);
        Assert.Contains("_workspaces.Count < 1", pillClick);
        Assert.DoesNotContain("_workspaces.Count < 2", pillClick);
    }

    [Fact]
    public void Startup_and_ShowLast_open_empty_main_window_when_zero_views_exist()
    {
        var vm = SourceText.Read("ViewManager.cs");
        var start = SourceText.Body(vm, "public void Start(bool hidden = false)");
        RestoreListedTests.InOrder(start,
            "var (list, active, main, fromFile) = Store.Load();",
            "if (fromFile)",
            "foreach (var ws in list) Views.Add(ws);",
            "Settings.Current.ForgetViewsExcept(Views.Select(w => w.Id));");

        var openStart = SourceText.Body(vm, "void OpenStartWindows()");
        RestoreListedTests.InOrder(openStart,
            "if (Views.Count == 0)",
            "OpenEmptyMain();",
            "return;");

        var showLast = SourceText.Body(vm, "public void ShowLast()");
        Assert.Contains("if (Views.Count == 0) { OpenEmptyMain(); return; }", showLast);

        var emptyMain = SourceText.Body(vm, "ViewWindow? OpenEmptyMain()");
        Assert.Contains("new ViewWindow(this, null, shared: true)", emptyMain);
        RestoreListedTests.InOrder(emptyMain,
            "w.EnterCompactEmpty();",
            "w.ShowView(place: false);");
    }

    [Fact]
    public void CenteredBox_scales_clamps_and_centers_across_dpi_and_work_areas()
    {
        // 100% DPI on 1920x1040 work area: 560x360 centered at (680, 340).
        var work1080 = new Box(0, 0, 1920, 1040);
        var b100 = PlacementRules.CenteredBox(work1080, PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip, 1.0);
        Assert.Equal(new Box(680, 340, 1240, 700), b100);
        Assert.Equal(560, b100.Width);
        Assert.Equal(360, b100.Height);

        // 150% DPI on 1920x1040 work area: 840x540 centered at (540, 250).
        var b150 = PlacementRules.CenteredBox(work1080, PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip, 1.5);
        Assert.Equal(new Box(540, 250, 1380, 790), b150);
        Assert.Equal(840, b150.Width);
        Assert.Equal(540, b150.Height);

        // Secondary monitor with negative coordinates.
        var leftMon = new Box(-1920, 0, 0, 1040);
        var bLeft = PlacementRules.CenteredBox(leftMon, PlacementRules.DefaultWidthDip, PlacementRules.DefaultHeightDip, 1.0);
        Assert.Equal(new Box(-1600, 110, -320, 930), bLeft);

        // Small work area clamps width and height to fit inside workArea.
        var tiny = new Box(10, 20, 510, 320); // 500x300
        var clamped = PlacementRules.CenteredBox(tiny, PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip, 1.0);
        Assert.Equal(tiny, clamped);

        // High DPI on small screen clamps only the overflowing dimension.
        var smallHighDpi = new Box(0, 0, 800, 600);
        var clampedW = PlacementRules.CenteredBox(smallHighDpi, PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip, 1.5);
        Assert.Equal(new Box(0, 30, 800, 570), clampedW);

        // Invalid DPI falls back to 1.0; degenerate work area stays >= 1x1.
        Assert.Equal(b100, PlacementRules.CenteredBox(work1080, PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip, 0));
        Assert.Equal(b100, PlacementRules.CenteredBox(work1080, PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip, double.NaN));
        var degen = PlacementRules.CenteredBox(new Box(5, 6, 5, 6), 0, -10, -1);
        Assert.Equal(new Box(5, 6, 6, 7), degen);
    }

    [Fact]
    public void Compact_empty_window_constants_and_lifecycle_wiring_preserve_MainPlacement()
    {
        var root = Xaml("ViewWindow.xaml");
        Assert.Equal(PlacementRules.DefaultWidthDip.ToString(), (string?)root.Attribute("Width"));
        Assert.Equal(PlacementRules.DefaultHeightDip.ToString(), (string?)root.Attribute("Height"));
        Assert.Equal(PlacementRules.DefaultMinWidthDip.ToString(), (string?)root.Attribute("MinWidth"));
        Assert.Equal(PlacementRules.DefaultMinHeightDip.ToString(), (string?)root.Attribute("MinHeight"));

        var vw = SourceText.Read("ViewWindow.xaml.cs");

        var onSource = SourceText.Body(vw, "protected override void OnSourceInitialized(EventArgs e)");
        RestoreListedTests.InOrder(onSource,
            "if (Shared && _ws == null) EnterCompactEmpty();",
            "else ApplyPlacement(Placement);");

        var enter = SourceText.Body(vw, "public void EnterCompactEmpty()");
        RestoreListedTests.InOrder(enter,
            "if (!Shared) return;",
            "_compactEmpty = true;",
            "MinWidth = PlacementRules.EmptyMinWidthDip;",
            "MinHeight = PlacementRules.EmptyMinHeightDip;",
            "if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;",
            "CenterOnMonitor(PlacementRules.EmptyWidthDip, PlacementRules.EmptyHeightDip);");

        var save = SourceText.Body(vw, "public void SavePlacement()");
        Assert.Contains("if (_compactEmpty ||", save);

        var current = SourceText.Body(vw, "public ViewPlacement? CurrentPlacement()");
        Assert.Contains("if (_compactEmpty ||", current);

        var showView = SourceText.Body(vw, "public void ShowView(bool place = true)");
        RestoreListedTests.InOrder(showView,
            "if (_compactEmpty)",
            "EnterCompactEmpty();",
            "else if (CurrentPlacement() is { } p)",
            "ApplyPlacement(p);");

        var switchTo = SourceText.Body(vw, "public void SwitchTo(Workspace next, string? cause = null)");
        Assert.Contains("if (_compactEmpty) ExitCompactEmpty();", switchTo);

        var exit = SourceText.Body(vw, "void ExitCompactEmpty()");
        RestoreListedTests.InOrder(exit,
            "if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;",
            "_compactEmpty = false;",
            "MinWidth = PlacementRules.DefaultMinWidthDip;",
            "MinHeight = PlacementRules.DefaultMinHeightDip;",
            "if (Placement is { } saved)",
            "ApplyPlacement(saved);",
            "CenterOnMonitor(PlacementRules.DefaultWidthDip, PlacementRules.DefaultHeightDip);");
    }

    [Fact]
    public void WebView2_office_protocol_cancels_all_schemes_before_validation_and_supports_recent_user_input()
    {
        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var showWeb = SourceText.Body(vw, "async Task ShowWeb(WebTab tab)");

        var newWin = showWeb[showWeb.IndexOf("core.NewWindowRequested +=", StringComparison.Ordinal)..showWeb.IndexOf("core.NavigationStarting +=", StringComparison.Ordinal)];
        RestoreListedTests.InOrder(newWin,
            "else if (SafeLinks.IsOfficeProtocolScheme(a.Uri))",
            "if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))",
            "else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))",
            "tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);",
            "Office protocol new window ignored (not user-initiated");

        var navStart = showWeb[showWeb.IndexOf("core.NavigationStarting +=", StringComparison.Ordinal)..showWeb.IndexOf("core.FrameNavigationStarting +=", StringComparison.Ordinal)];
        RestoreListedTests.InOrder(navStart,
            "if (SafeLinks.IsOfficeProtocolScheme(a.Uri))",
            "a.Cancel = true;",
            "if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))",
            "else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))",
            "tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);",
            "Office protocol navigation cancelled (not user-initiated");

        var frameNav = showWeb[showWeb.IndexOf("core.FrameNavigationStarting +=", StringComparison.Ordinal)..showWeb.IndexOf("core.LaunchingExternalUriScheme +=", StringComparison.Ordinal)];
        RestoreListedTests.InOrder(frameNav,
            "if (SafeLinks.IsOfficeProtocolScheme(a.Uri))",
            "a.Cancel = true;",
            "if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))",
            "else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))",
            "tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);",
            "Office protocol iframe navigation cancelled (not user-initiated");

        var extScheme = showWeb[showWeb.IndexOf("core.LaunchingExternalUriScheme +=", StringComparison.Ordinal)..showWeb.IndexOf("core.ProcessFailed +=", StringComparison.Ordinal)];
        RestoreListedTests.InOrder(extScheme,
            "if (SafeLinks.IsOfficeProtocolScheme(a.Uri))",
            "a.Cancel = true;",
            "if (!SafeLinks.IsOfficeProtocolUrl(a.Uri))",
            "else if (a.IsUserInitiated || (SafeLinks.IsSharePointUrl(core.Source) && tab.HostWindow?.IsRecentUserInput(1500) == true))",
            "tab.HostWindow?.LaunchOfficeProtocol(a.Uri, tab);",
            "Office protocol external scheme launch cancelled (not user-initiated");

        var recent = SourceText.Body(vw, "internal bool IsRecentUserInput(int maxAgeMs = 1500)");
        Assert.Contains("if (!((IViewHost)this).IsShown || _hwnd == IntPtr.Zero || Native.GetForegroundWindow() != _hwnd) return false;", recent);
        Assert.Contains("Native.LastInputAt()", recent);

        var launch = SourceText.Body(vw, "void LaunchOfficeProtocol(string uri, WebTab tab)");
        Assert.Contains("OfficeProtocolCooldownMs = 2000;", vw);
        Assert.Contains("_officeLaunchAt.GetOrCreateValue(tab)", launch);
        Assert.Contains("now - stamp.At < OfficeProtocolCooldownMs", launch);
        Assert.Contains("Office protocol launch rate-limited", launch);
    }

    [Fact]
    public void ReattachAfterCancelledLogoff_restores_floating_overlay()
    {
        var reattach = SourceText.Body(SourceText.Read("ViewManager.cs"), "void ReattachAfterCancelledLogoff()");
        RestoreListedTests.InOrder(reattach,
            "ApplyTaskPipe();",
            "SyncOverlay();");
    }
}
