using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Fractal PR 4b's WPF wiring (dividers, Close pane's Undo) and review-256's unpinned paths: the source is checked for
/// the rules it uses, since the wiring needs WPF.
public class PaneDividerWiringTests
{
    [Fact]
    public void Dividers_UseTheRules_AndOnlyChangeAShownSplit()
    {
        var strips = Read("ViewWindow.PaneStrips.cs");
        var layout = Body(strips, "void LayoutPaneStrips()");
        Assert.Contains("LayoutDividers(DividerRules.Dividers(ShownLayout(), tl.X, tl.Y, br.X, br.Y, dpi, floors), tl, dpi);", layout);
        Assert.Contains("if (_strips.Count == 0) { SetContentMargin(default); LayoutDividers([], default, 1); }", layout);
        var d = Read("ViewWindow.Dividers.cs");
        Assert.Contains("SetLayout(DividerRules.Release(ShownLayout(), g.Tree, g.Divider.Path, HostDip(), Along(g.Divider, e.HorizontalChange, e.VerticalChange), PaneFloors()));", d);
        Assert.Contains("if (drag is { } g && !e.Canceled)", d);
        Assert.Contains("if (e.ClickCount != 2 || t.Tag is not Divider d) return;\n            e.Handled = true;", d);
        Assert.Contains("SetLayout(DividerRules.Reset(ShownLayout(), d.Path, HostDip()));", d);
        // The arrow keys: not during a drag, along the split only, through the same Release and SetLayout.
        Assert.Contains("if (_drag != null || t.Tag is not Divider d\n"
            + "                || DividerRules.KeyDelta(d.Dir, e.Key.ToString(), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) is not { } delta) return;\n"
            + "            e.Handled = true;\n            SetLayout(DividerRules.Release(ShownLayout(), ShownLayout(), d.Path, HostDip(), delta, PaneFloors()));", d);
        Assert.DoesNotContain("Focusable = false", d);
        Assert.Contains("MoveGhost(Along(g.Divider, e.HorizontalChange, e.VerticalChange))", d);
        Assert.Contains("_ghost = new Border { IsHitTestVisible = false, Opacity = 0.7 };", d);
        var set = Body(d, "void SetLayout(SplitNode tree)");
        Assert.Contains("if (_ws is not { } ws || !Settings.Current.SplitPanes || ws.Layout is not Split || Equals(tree, ws.Layout)) return;", set);
        Assert.Contains("_views.Save();", set);
        Assert.Contains("PositionActiveWindow();", set);
    }

    [Fact]
    public void ClosePane_OffersUndo_WhichUsesTheRule()
    {
        var close = Body(Read("ViewWindow.PaneStrips.cs"), "void ClosePane(");
        int rec = close.IndexOf("var undo = PaneUndo.Record(layout, ws.FocusedPane, _active, ws.PaneShown, pane, tabs);"),
            run = close.IndexOf("PaneRules.Close("), offer = close.IndexOf("OfferPaneUndo(ws, undo);");
        Assert.True(rec >= 0 && rec < run && run < offer, "Record before Close, the toast after it");
        var toast = Body(Read("ViewWindow.Dividers.cs"), "void OfferPaneUndo(");
        Assert.Contains("ShowToast(PaneUndo.Closed, \"Undo\", () =>", toast);
        // The toast may have moved to another window: the view's own shown window runs it, else a shown one says why (review-259 Low 2).
        Assert.Contains("var host = _views.Views.Contains(ws) ? _views.HostWindowOf(ws) : null;\n"
            + "            if (host is { IsVisible: true } && host.View == ws) host.UndoPaneClose(ws, closed);\n"
            + "            else _views.ViewWindows.FirstOrDefault(w => w.IsVisible)?.ShowToast(PaneUndo.Away);", toast);
        Assert.DoesNotContain("PaneUndo.Undo(", toast);
        var undo = Body(Read("ViewWindow.Dividers.cs"), "void UndoPaneClose(");
        Assert.Contains("if (ws != _ws || !Settings.Current.SplitPanes) { ShowToast(PaneUndo.Away); return; }", undo);
        Assert.Contains("_syncingStrips = true;", undo);
        Assert.Contains("try { done = PaneUndo.Undo(closed, ws.Layout, ws.FocusedPane, _active, ws.PaneShown, ws.Tabs, t => t.PaneId, (t, p) => t.PaneId = p); }\n"
            + "        finally { _syncingStrips = false; }", undo);
        Assert.Contains("if (done is not { } d) { ShowToast(PaneUndo.Changed); return; }", undo);
        Assert.Contains("if (d.Active == null) ShowNothing();", undo);
        Assert.Contains("ws.FocusedPane = d.Focused;\n        _views.Save();", undo); // review-259 Low 3
        Assert.Contains("Resume();", undo);
        Assert.Contains("Panel.SetZIndex(_ghost, 1);", Body(Read("ViewWindow.Dividers.cs"), "void MoveGhost(")); // review-259 Nit 1
    }

    [Fact]
    public void NoWin32_InThePaneFiles() // review-256 Low 2: model only, so Hands off windows stay untouched
    {
        foreach (var f in new[] { "ViewWindow.PaneStrips.cs", "ViewWindow.Dividers.cs", "DividerRules.cs", "PaneUndo.cs", "ViewWindow.PaneFloors.cs" })
            Assert.DoesNotContain("Native.", Read(f));
    }

    [Fact]
    public void ForegroundToPane_ReadsOnlyTheModel() // review-256 Low 2, and an admin window in an empty pane
    {
        var body = Body(Read("ViewWindow.PaneStrips.cs"), "void ForegroundToPane(IntPtr fg)");
        Assert.Contains("if (_ws is not { } ws || _strips.Count == 0 || fg == IntPtr.Zero) return;", body);
        Assert.Contains("var tab = ws.Tabs.OfType<WindowTab>().FirstOrDefault(t => t.Hwnd == fg && !t.Released && !t.PoppedOut);", body);
        Assert.Contains("if (StripRules.FrontPane<TabBase>(ShownLayout(), ws.FocusedPane, ws.PaneShown, tab, tab?.PaneId ?? Guid.Empty,\n"
            + "            tab?.Saved.ViaHelper == true, _views.InFront(fg)) is { } pane) FocusPane(pane, tab);", body);
        Assert.Contains("_views.ForegroundChanged += Front;", Read("ViewWindow.PaneStrips.cs"));
    }

    [Fact]
    public void SyncPaneStrips_ListsAgainAStaleStrip_BeforeSelecting() // owner, fractal-j: Stremio missing from its strip
    {
        var sync = Body(Read("ViewWindow.PaneStrips.cs"), "void SyncPaneStrips()");
        int heal = sync.IndexOf("s.Bar.RefilterIfStale(ws.Tabs)"), select = sync.IndexOf("s.Bar.Select(");
        Assert.True(heal >= 0 && heal < select, "the strip lists again before its shown tab is looked up in it");
        Assert.Contains("Store.Log(StripRules.StaleNote(id, listed, expected, dropped));", sync);
        Assert.Contains("if (!StripRules.Stale(listed, all, Accepts)) return null;", Read("TabBar.xaml.cs"));
    }

    [Fact]
    public void EveryInPlaceTabChange_SyncsThePaneStrips() // owner, fractal-k: Stremio restored into an unfocused pane, no tab
    {
        var view = Read("ViewWindow.xaml.cs");
        var place = Body(view, "void IViewHost.PlaceShown()");
        int sync = place.IndexOf("SyncPaneStrips();"), lay = place.IndexOf("PositionActiveWindow();");
        Assert.True(sync >= 0 && sync < lay, "a restore into another pane selects that pane's tab in its strip");
        Assert.Contains("void IViewHost.SyncStrips(Workspace ws) { if (ws == _ws) SyncPaneStrips(); }", view);
        // The focused pane's last tab gone: no neighbour to Select, the strip and hint still follow.
        Assert.Contains("Select(Neighbor(ws, idx, tab), remember: false, \"the shown tab went\");\n            SyncPaneStrips();",
            Body(view, "void IViewHost.TabGone("));
        var adopt = Body(Read("ViewManager.RestoreApps.cs"), "bool Adopt(");
        int replace = adopt.IndexOf("ShownRules.Replace(ws, tab, fresh);"), strips = adopt.IndexOf("host.SyncStrips(ws);");
        Assert.True(replace >= 0 && replace < strips, "a replaced tab's strip selects it again");
        Assert.Contains("to.Tabs.Add(closed);\n                if (closed.IsEmail) MoveClosedEmail(closed, from, to);\n"
            + "                ((IViewHost)target).SyncStrips(to);", Read("ViewManager.cs"));
    }

    [Fact]
    public void SyncPaneStrips_ChecksEachStripDrawsItsTabs_WithoutAWindowCall() // candidate 2 of the fractal-k empty band
    {
        var strips = Read("ViewWindow.PaneStrips.cs");
        Assert.Contains("QueueDrawnCheck();", Body(strips, "void SyncPaneStrips()"));
        var check = Body(strips, "void CheckDrawn()");
        Assert.Contains("if (StripRules.Realised(listed, width) is not (var realised, { } reason)) continue;", check);
        Assert.Contains("Store.Log(StripRules.UnrealisedNote(id, listed.Count, realised, reason, StripRules.Realised(again, w).Realised, dropped));", check);
        int limit = check.IndexOf("!_drawnLog.Allow("), on = check.IndexOf("_syncingStrips = true;"), re = check.IndexOf("s.Bar.Relayout();");
        Assert.True(limit >= 0 && limit < on && on < re, "laid out again only as often as logged, and selecting the tab again is no pick");
        Assert.Contains("Dispatcher.BeginInvoke(() => { Guarded(\"pane strip check\", CheckDrawn); }", Body(strips, "void QueueDrawnCheck()"));
        foreach (var call in new[] { "Native.", "Hwnd", "WindowOps.", "PositionActiveWindow" }) Assert.DoesNotContain(call, check);
        Assert.Contains("List.ItemContainerGenerator.ContainerFromItem(t) is FrameworkElement c", Read("TabBar.xaml.cs"));
    }

    [Fact]
    public void SyncPaneStrips_IsNoPick_AndTheFocusedBodyLetsClicksThrough() // review-256 Low 1 and 7
    {
        var sync = Body(Read("ViewWindow.PaneStrips.cs"), "void SyncPaneStrips()");
        int on = sync.IndexOf("_syncingStrips = true;"), select = sync.IndexOf("s.Bar.Select("), off = sync.IndexOf("finally { _syncingStrips = false; }");
        Assert.True(on >= 0 && on < select && select < off, "the strips' Select runs inside the guard");
        Assert.Contains("s.Body.IsHitTestVisible = id != focus;", sync);
        Assert.Contains("AutomationProperties.SetName(s.Bar, StripRules.Name(order.IndexOf(id), \"tabs\", id == focus));", sync);
        Assert.Contains("AutomationProperties.SetName(s.More, StripRules.Name(order.IndexOf(id), \"menu\", id == focus));", sync);
        Assert.Contains("MenuRow(\"Focus this pane\", id != ShownRules.PaneOf(layout, _ws?.FocusedPane ?? Guid.Empty), () => FocusPane(id))",
            Body(Read("ViewWindow.PaneStrips.cs"), "void PaneMenu(")); // keyboard focus for an empty pane
    }

    [Fact]
    public void AClickOnATabShownInAnotherPane_FocusesIt_AndIsNoAnomaly() // review-256 Low 3
    {
        Assert.Contains("TabShowRules.AfterClick(p.Plain, p.Selected, ShownHere(p.Tab), changed,", Body(Read("ViewWindow.TabLog.cs"), "string? CheckClick("));
        Assert.Contains("if (_ws != null && ShownRules.OtherPaneOf(_ws, t) is { } pane) FocusPane(pane);", Body(Read("ViewWindow.xaml.cs"), "void WireList("));
    }

    [Fact]
    public void StripsFollow_ATabLeavingOrChangingPane() // review-256 Low 4 and 5
    {
        Assert.Contains("SyncPaneStrips();", Body(Read("ViewWindow.Panes.cs"), "void FillPane("));
        Assert.Contains("if (ws == _ws) SyncPaneStrips();", Body(Read("ViewWindow.xaml.cs"), "void CloseTab(Workspace ws, TabBase t,"));
        Assert.Contains("public Guid PaneId { get => _pane; set { if (_pane == value) return; _pane = value; OnChanged(); } }", Read("Models.cs"));
        Assert.Contains("if (e.PropertyName != (_inPane != null ? nameof(TabBase.PaneId) : nameof(TabBase.Area)) || sender is not TabBase t || View == null) return;",
            Read("TabBar.xaml.cs"));
    }

    [Fact]
    public void ViewMenu_GreysSplitsByTheRule() // review-256 Low 7
    {
        // The rows live in one method, called by the view options (the right-click menu and the left-click menu's "This view" submenu).
        var rows = Body(Read("ViewWindow.PaneStrips.cs"), "bool AddViewSplitRows(");
        Assert.Contains("var (right, down, _) = PaneRules.Menu(one, one.Id, Host.ActualWidth, Host.ActualHeight);", rows);
        Assert.Contains("menu.Items.Add(MenuRow(\"Split right\", right, () => SplitPane(one.Id, SplitDir.Horizontal)));", rows);
        Assert.Contains("menu.Items.Add(MenuRow(\"Split down\", down, () => SplitPane(one.Id, SplitDir.Vertical)));", rows);
        Assert.Contains("if (!Settings.Current.SplitPanes || ws.Layout is not Pane one) return false;", rows);
        var code = Read("ViewWindow.xaml.cs");
        Assert.Contains("AddViewSplitRows(menu, ws);", Body(code, "void AddViewOptions("));
    }

    [Fact]
    public void TabMenu_OffersSplitWithThisTab()
    {
        var strips = Read("ViewWindow.PaneStrips.cs");
        var items = Body(strips, "void AddSplitWithItems(");
        Assert.Contains("if (!Settings.Current.SplitPanes || tab.IsEmail || moving.Count == 0) return;", items);
        Assert.Contains("PaneRules.SplitWith(layout, pane, w, h, staying)", items);
        Assert.Contains("MenuRow($\"{name} with {what}\", ok,", items);
        var split = Body(strips, "void SplitWithTabs(");
        Assert.Contains("if (_ws != ws || !Settings.Current.SplitPanes) return;", split);
        Assert.Contains("SplitTree.SplitPane(ws.Layout, ShownRules.PaneOf(ws.Layout, pane), dir);", split);
        Assert.Contains("MoveToPane(ws, moving, fresh);", split);
        Assert.Contains("AddSplitWithItems(menu, ws, tab, tabs);", Body(Read("ViewWindow.xaml.cs"), "void TabMenu("));
    }
}
