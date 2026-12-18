using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Pane strips (fractal PR 4a): the WPF wiring needs WPF, so its source is checked for the rules it uses.
public class PaneStripWiringTests
{
    // ── The wiring (needs WPF: its source is checked) ──

    [Fact]
    public void ViewWindow_OnePaneIsTodaysView()
    {
        var code = Read("ViewWindow.xaml.cs");
        var areas = Body(code, "void UpdateAreas()");
        Assert.Contains("var split = _strips.Count > 0;", areas);
        Assert.Contains("_top.Visibility = _top.IsEmpty || split ? Visibility.Collapsed : Visibility.Visible;", areas);
        Assert.Contains("BottomRow.Visibility = _bottom.IsEmpty || split ? Visibility.Collapsed : Visibility.Visible;", areas);
        Assert.Contains("var left = !_left.IsEmpty && !split;", areas);
        var strips = Read("ViewWindow.PaneStrips.cs");
        var build = Body(strips, "void BuildPanes(bool place = true)");
        Assert.Contains("HashSet<Guid> panes = _ws != null && ShownLayout() is Split s ?", build);
        Assert.Contains("if (panes.Count == 0 && _strips.Count == 0) return;", build);
        Assert.Contains("if (panes.Count == 0) SetContentMargin(default);", build);
        Assert.Contains("BuildPanes(place: false);", Body(code, "public void SwitchTo("));
        Assert.Contains("BuildPanes();", Body(code, "public void Unbind()"));
        // The view menu offers a split only with the setting on, in a one-pane view.
        Assert.Contains("if (!Settings.Current.SplitPanes || ws.Layout is not Pane one) return false;", Read("ViewWindow.PaneStrips.cs"));
        Assert.Contains("if (_ws is not { } ws || !Settings.Current.SplitPanes) return;", Body(strips, "void SplitPane("));
    }

    [Fact]
    public void ViewWindow_FocusedPaneRules()
    {
        var code = Read("ViewWindow.xaml.cs");
        var activate = Body(code, "void Activate(TabBase tab)");
        Assert.Contains("if (_ws is { } here && ShownLayout() is Split split\n            && ShownRules.PaneOf(split, tab.PaneId) != ShownRules.PaneOf(split, here.FocusedPane))\n"
            + "        {\n            FocusPane(tab.PaneId, tab);\n            return;\n        }", activate);
        Assert.Contains("SyncPaneStrips();", activate);
        var strips = Read("ViewWindow.PaneStrips.cs");
        var focus = Body(strips, "void FocusPane(");
        Assert.Contains("var (focused, next) = PaneRules.Focus(layout, ws.FocusedPane, _active, ws.PaneShown, pane);", focus);
        Assert.Contains("ws.FocusedPane = focused;", focus);
        Assert.Contains("foreach (var w in before.OfType<WindowTab>().Where(w => !w.PoppedOut && !ShownHere(w))) HideWindow(w);", focus);
        Assert.Contains("var bar = new TabBar(TabArea.Top, t => ShownRules.PaneOf(ShownLayout(), t.PaneId) == id);", strips);
        Assert.Contains("WireList(bar);", Body(strips, "PaneStrip NewStrip("));
        Assert.Contains("if (_syncingStrips) return;\n            Activate(t);", Body(Read("ViewWindow.xaml.cs"), "void WireList("));
        Assert.Contains("body.MouseLeftButtonDown += (_, _) => FocusPane(id);", strips);
        Assert.Contains("var shown = id == focus ? _active : ws.PaneShown.GetValueOrDefault(id);", Body(strips, "void SyncPaneStrips()"));
        Assert.Contains("PanePlacement.Bodies(ShownLayout(), tl.X, tl.Y, br.X, br.Y, VisualTreeHelper.GetDpi(this).DpiScaleX, StripPx(), PaneFloors());",
            Read("ViewWindow.Panes.cs"));
    }

    [Fact]
    public void ViewWindow_MenuAndCloseUseTheRules()
    {
        var strips = Read("ViewWindow.PaneStrips.cs");
        var paneMenu = Body(strips, "void PaneMenu(");
        Assert.Contains("var (right, down, close) = PaneRules.Menu(layout, id, s.Frame.ActualWidth, s.Frame.ActualHeight);", paneMenu);
        RestoreListedTests.InOrder(paneMenu,
            "MenuRow(\"New web tab\", true, () => { FocusPane(id); NewWebTab(); })",
            "MenuRow(\"Add open window…\", true, () =>",
            "FocusPane(id);",
            "ShowWindowPicker(at)",
            "MenuRow(\"Focus this pane\"",
            "MenuRow(\"Split right\", right",
            "MenuRow(\"Split down\", down",
            "MenuRow(\"Close pane\", close, () => ClosePane(id))");
        var close = Body(strips, "void ClosePane(");
        Assert.Contains("PaneRules.Close(layout, ws.FocusedPane, _active, ws.PaneShown, pane, tabs, (t, p) => t.PaneId = p)", close);
        Assert.Contains("ws.Layout = done.Layout;", close);
        Assert.Contains("ws.FocusedPane = done.Focused;", close);
        Assert.Contains("Resume();", close);
    }

    [Fact]
    public void Toggle_LinesUpTheFocusFirst_ThenOnToggle() // review-250b Low 1 and 2
    {
        var body = Body(Read("ViewWindow.Panes.cs"), "void Toggled()");
        var lineUp = body.IndexOf("if (on && _ws is { Layout: Split } split && _active != null) split.FocusedPane = ShownRules.PaneOf(split.Layout, _active.PaneId);", StringComparison.Ordinal);
        var rule = body.IndexOf("var (build, resume) = PaneRules.OnToggle(_ws is { Layout: Split }, _views.ShowingAll);", StringComparison.Ordinal);
        Assert.True(lineUp > 0 && rule > lineUp);
        Assert.Contains("if (build) BuildPanes();", body);
        Assert.Contains("if (resume) Resume();", body);
        Assert.DoesNotContain("Resume();\n", body.Replace("if (resume) Resume();", ""));
        Assert.Contains("void AllChanged() { if (!_views.ShowingAll) BuildPanes(); }", Read("ViewWindow.PaneStrips.cs"));
    }
}
