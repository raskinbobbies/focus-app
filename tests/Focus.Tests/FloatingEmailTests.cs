using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Floating email popups: Outlook emails open as floating popups within the Focus view by default
/// (both Task-launched and non-Task-launched), with 1-click hide/expose toggle and intact ownership invariants.
public class FloatingEmailTests
{
    [Fact]
    public void AddWindowNow_defaults_emails_to_floating_popups_without_overwriting_ActiveTab()
    {
        var body = SourceText.Body(SourceText.Read("ViewManager.cs"), "void AddWindowNow(");
        var floatSet = body.IndexOf("if (PopOutRule.ShouldFloatByDefault(tab.IsEmail, tab.Saved.ViaHelper)) tab.PoppedOut = true;", StringComparison.Ordinal);
        var quietBranch = body.IndexOf("if (quiet)", StringComparison.Ordinal);
        var activeGuard = body.IndexOf("if (!tab.PoppedOut) target.ActiveTab = tab;", StringComparison.Ordinal);
        var showAdded = body.IndexOf("to.ShowAdded(target, tab, cause);", StringComparison.Ordinal);

        Assert.True(floatSet > 0, "AddWindowNow must default emails to PoppedOut via PopOutRule.ShouldFloatByDefault");
        Assert.True(quietBranch > floatSet, "PoppedOut must be set before quiet handling");
        Assert.Contains("if (host.CurrentView == target && host.IsShown) tab.PopHidden = true;", body);
        Assert.Contains("HideWindow(tab);", body);
        Assert.True(activeGuard > quietBranch && showAdded > activeGuard,
            "Non-quiet AddWindowNow must not overwrite target.ActiveTab for popped-out emails before ShowAdded");
    }

    [Fact]
    public void ShowAdded_places_popped_out_emails_without_touching_active_tab()
    {
        var body = SourceText.Body(SourceText.Read("ViewWindow.xaml.cs"), "void IViewHost.ShowAdded(");
        var poppedBlock = body.IndexOf("if (tab.PoppedOut)", StringComparison.Ordinal);
        var select = body.IndexOf("Select(tab, cause: cause);", StringComparison.Ordinal);

        Assert.True(poppedBlock > 0 && poppedBlock < select, "ShowAdded must handle popped-out tabs before Select");
        var poppedSlice = body[poppedBlock..select];
        Assert.Contains("tab.PopHidden = false;", poppedSlice);
        Assert.DoesNotContain("Emails.Shown", poppedSlice);
        Assert.Contains("PlacePopped(tab, ContentRect());", poppedSlice);
        Assert.Contains("ShowPopped(tab, front: true);", poppedSlice);
        Assert.Contains("UpdateEmpty();", poppedSlice);
        Assert.Contains("return;", poppedSlice);
        Assert.DoesNotContain("_active =", poppedSlice);
    }

    [Fact]
    public void TogglePoppedVisible_hides_and_exposes_popped_out_windows()
    {
        var pop = SourceText.Read("ViewWindow.PopOut.cs");

        var hide = SourceText.Body(pop, "void HidePoppedPopup(WindowTab t)");
        var remember = hide.IndexOf("t.RememberPop();", StringComparison.Ordinal);
        var setHidden = hide.IndexOf("t.PopHidden = true;", StringComparison.Ordinal);
        var hideCall = hide.IndexOf("HidePopped(t);", StringComparison.Ordinal);
        Assert.True(remember > 0 && setHidden > remember && hideCall > setHidden,
            "HidePoppedPopup must RememberPop, set PopHidden = true, then HidePopped");

        var expose = SourceText.Body(pop, "void ExposePoppedPopup(WindowTab t)");
        var placeFlag = expose.IndexOf("var place = t.PopHidden || !t.PopShown;", StringComparison.Ordinal);
        var clearHidden = expose.IndexOf("t.PopHidden = false;", StringComparison.Ordinal);
        var showCall = expose.IndexOf("ShowPopped(t, front: true, place: place);", StringComparison.Ordinal);
        Assert.True(placeFlag > 0 && clearHidden > placeFlag && showCall > clearHidden,
            "ExposePoppedPopup must compute place before clearing PopHidden, then ShowPopped(t, front: true, place: place)");

        Assert.Contains("static bool IsPopupVisible(WindowTab t) =>", pop);
        Assert.Contains("!t.PopHidden && t.PopShown && Native.IsWindow(t.Hwnd) && Native.IsWindowVisible(t.Hwnd) && !Native.IsIconic(t.Hwnd);", pop);

        var toggle = SourceText.Body(pop, "void TogglePoppedVisible(WindowTab t)");
        Assert.Contains("if (IsPopupVisible(t)) HidePoppedPopup(t);", toggle);
        Assert.Contains("else ExposePoppedPopup(t);", toggle);

        var popIn = SourceText.Body(pop, "void PopIn(WindowTab t)");
        Assert.Contains("t.PopHidden = false;", popIn);
    }

    [Fact]
    public void View_switch_restore_and_ShowAll_end_respect_PopHidden()
    {
        var pop = SourceText.Read("ViewWindow.PopOut.cs");
        var showAll = SourceText.Body(pop, "void ShowPoppedWindows(bool place = false)");
        Assert.Contains("t.PoppedOut && !t.PopHidden", showAll);
        Assert.Contains("ShowPopped(t, front: false, place: place);", showAll);
        Assert.Contains("Native.IsIconic(t.Hwnd)", showAll);

        var afterShowAll = SourceText.Body(pop, "public void ShowPoppedAfterShowAll()");
        Assert.Contains("PopOutRule.ShouldShowPopped(t.PoppedOut, t.PopShown, t.PopHidden)", afterShowAll);

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var resume = SourceText.Body(vw, "void Resume()");
        Assert.Contains("else if (v == _ws && t.PoppedOut && t.PopHidden) HidePopped(t);", resume);

        var reattached = SourceText.Body(vw, "void IViewHost.Reattached(");
        Assert.Contains("ShowPoppedWindows(place: true);", reattached);

        var onScreen = SourceText.Read("ViewManager.GettingAround.cs");
        Assert.Contains("t.PoppedOut && !t.PopHidden", onScreen);

        var tabLog = SourceText.Read("ViewWindow.TabLog.cs");
        Assert.Contains("t.PoppedOut && !t.PopHidden && v == ws", tabLog);
    }

    [Fact]
    public void ShowFound_and_ShowTab_expose_a_hidden_popped_out_email_instead_of_hiding_it()
    {
        var showFound = SourceText.Body(SourceText.Read("ViewManager.Outlook.cs"), "void ShowFound(");
        Assert.Contains("h.ShowTab(f.Ws, f.Tab, \"its email was opened\")", showFound);

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var showTab = SourceText.Body(vw, "void IViewHost.ShowTab(");
        Assert.Contains("if (tab is WindowTab { PoppedOut: true } popped)", showTab);
        Assert.DoesNotContain("Emails.Shown", showTab);
        Assert.Contains("ExposePoppedPopup(popped);", showTab);
        Assert.DoesNotContain("TogglePoppedVisible", showTab);
        Assert.DoesNotContain("HidePoppedPopup", showTab);

        var activate = SourceText.Body(vw, "void Activate(TabBase tab)");
        Assert.Contains("ExposePoppedPopup(popped);", activate);
    }

    [Fact]
    public void TabBar_excludes_emails_and_EmailStrip_renders_compact_icon_only_email_tabs_with_toggle_and_menu()
    {
        var tabBar = SourceText.Read("TabBar.xaml.cs");
        Assert.Contains("protected override bool Accepts(TabBase tab) => !tab.IsEmail && (_inPane?.Invoke(tab) ?? tab.Area == Area);", tabBar);

        var listBase = SourceText.Read("TabListBase.cs");
        Assert.Contains("list.SelectedItem is TabBase t && !DeferClickOnly(t)", listBase);
        Assert.Contains("else if (DeferClickOnly(tab)) { e.Handled = true; item.Focus(); }", listBase);
        Assert.Contains("key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && (tab.IsClosed || DeferClickOnly(tab))", listBase);
        Assert.Contains("if (!e.IsRepeat) Clicked?.Invoke(tab);", listBase);
        Assert.Contains("list.Items.Contains(tab) && !DeferClickOnly(tab)", listBase);

        var emailStrip = SourceText.Read("ViewWindow.EmailStrip.cs");
        Assert.Contains("EmailTabs.ItemsSource = _emailTabs;", emailStrip);
        Assert.Contains("EmailTabs.PreviewMouseWheel += EmailTabs_PreviewMouseWheel;", emailStrip);
        Assert.Contains("ScrollToHorizontalOffset", emailStrip);
        Assert.Contains("Closed += (_, _) => WatchEmailTabs(null);", emailStrip);
        Assert.Contains("if (_emailWatched != null) _emailWatched.Tabs.CollectionChanged -= EmailTabsCollectionChanged;", emailStrip);
        Assert.Contains("if (ws != null) ws.Tabs.CollectionChanged += EmailTabsCollectionChanged;", emailStrip);
        Assert.Contains("var want = _ws?.Tabs.Where(t => t.IsEmail).ToList() ?? [];", emailStrip);
        Assert.Contains("EmailStrip.Visibility = _emailTabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;", emailStrip);
        Assert.Contains("if (tab is WindowTab { PoppedOut: true } popped)", emailStrip);
        Assert.Contains("TogglePoppedVisible(popped);", emailStrip);
        Assert.Contains("if (tab is ClosedTab c) _views.Reopen(ws, c);", emailStrip);
        Assert.Contains("TabMenu(tab, EmailTabs);", emailStrip);

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("InitEmailStrip();", vw);
        Assert.Contains("WatchEmailTabs(next);", SourceText.Body(vw, "public void SwitchTo("));
        Assert.Contains("WatchEmailTabs(null);", SourceText.Body(vw, "public void Unbind("));
        Assert.Contains("if (t.IsEmail) Activate(t);", SourceText.Body(vw, "void Select("));
        Assert.Contains("SyncEmailSelection();", SourceText.Body(vw, "void Activate("));
        // Ctrl+Tab reaches docked (!PoppedOut) email tabs via Ordered().
        Assert.Contains(".Concat(_emailTabs.Where(t => !IsPopped(t)))", vw);

        var xaml = SourceText.Read("ViewWindow.xaml");
        Assert.Contains("x:Key=\"EmailTabTemplate\"", xaml);
        Assert.Contains("x:Key=\"EmailTabItemStyle\"", xaml);
        Assert.Contains("x:Name=\"EmailStrip\"", xaml);
        Assert.Contains("x:Name=\"EmailTabs\"", xaml);
        Assert.Contains("x:Name=\"EmailTabs\" MaxWidth=\"180\"", xaml);
        Assert.Contains("Setter Property=\"ToolTip\" Value=\"{Binding Tip}\"", xaml);
        Assert.Contains("Setter Property=\"AutomationProperties.Name\" Value=\"{Binding Title}\"", xaml);
        // EmailTabTemplate is icon-only (no Title text block inside the compact tab).
        var tplStart = xaml.IndexOf("x:Key=\"EmailTabTemplate\"", StringComparison.Ordinal);
        var tplEnd = xaml.IndexOf("</DataTemplate>", tplStart, StringComparison.Ordinal);
        var tpl = xaml[tplStart..tplEnd];
        Assert.DoesNotContain("{Binding Title}", tpl);
        Assert.Contains("{Binding Icon}", tpl);
        Assert.Contains("{Binding FallbackGlyph}", tpl);
        Assert.Contains("&#xE8A7;", tpl);
        Assert.Contains("{Binding PoppedOut}", tpl);
        Assert.Contains("{Binding PopHidden}", tpl);
        Assert.Contains("{Binding IsClosed}", tpl);

        // Emails still default to floating popups (non-admin).
        Assert.True(PopOutRule.ShouldFloatByDefault(isEmail: true, admin: false));
        Assert.False(PopOutRule.ShouldFloatByDefault(isEmail: true, admin: true));
        Assert.False(PopOutRule.ShouldFloatByDefault(isEmail: false, admin: false));
    }

    [Fact]
    public void TabMenu_offers_hide_or_show_popup_above_dock_in_view_for_emails_and_apps()
    {
        var menu = SourceText.Body(SourceText.Read("ViewWindow.xaml.cs"), "void TabMenu(");
        Assert.Contains("if (tabs.Count == 1 && tab is WindowTab app)", menu);
        var vis = menu.IndexOf("Header = IsPopupVisible(app) ? \"Hide popup\" : \"Show popup\"", StringComparison.Ordinal);
        var dock = menu.IndexOf("Header = app.PoppedOut ? \"Dock in view\" : \"Float as popup\"", StringComparison.Ordinal);
        Assert.True(vis > 0 && dock > vis, "Hide/Show popup must appear right above Dock in view");
        Assert.Contains("TogglePoppedVisible(app);", menu);
    }

    [Fact]
    public void ReplaceClosed_in_OpenTaskMailAsync_and_JoinAt_clears_shown_ClosedTab_via_TabGone_and_keeps_popup_in_front()
    {
        var taskMail = SourceText.Body(SourceText.Read("ViewManager.Outlook.cs"), "async Task OpenTaskMailAsync(");
        Assert.Contains("if (known.Tab.PoppedOut && HostOf(ws) is { } host && host.CurrentView == ws && ShownRules.HostShows(host, ws, replaceClosed))", taskMail);
        Assert.Contains("host.TabGone(ws, replaceClosed);", taskMail);
        Assert.Contains("if (!quiet) host.ShowPopped(known.Tab, front: true);", taskMail);
        Assert.Contains("var clearedClosed = found.Tab.PoppedOut && HostOf(ws) is { } host && host.CurrentView == ws && ShownRules.HostShows(host, ws, replaceClosed);", taskMail);
        Assert.Contains("if (clearedClosed) HostOf(ws)!.TabGone(ws, replaceClosed);", taskMail);
        Assert.Contains("if (clearedClosed && !quiet) HostOf(ws)?.ShowPopped(found.Tab, front: true);", taskMail);

        var joinAt = SourceText.Body(SourceText.Read("ViewManager.Restore.cs"), "void JoinAt(");
        Assert.Contains("var clearClosed = f.Tab.PoppedOut && host != null && host.CurrentView == ws && ShownRules.HostShows(host, ws, tab);", joinAt);
        Assert.Contains("if (clearClosed) host!.TabGone(ws, tab);", joinAt);
        Assert.Contains("if (clearClosed && !quiet) host!.ShowPopped(f.Tab, front: true);", joinAt);
    }

    [Fact]
    public void Models_and_AppXaml_expose_PopHidden_and_dim_hidden_popups()
    {
        var models = SourceText.Read("Models.cs");
        Assert.Contains("bool _popHidden;", models);
        Assert.Contains("public override bool PopHidden", models);
        Assert.Contains("OnChanged(); OnChanged(nameof(Tip));", models);

        var xaml = SourceText.Read("App.xaml");
        Assert.Contains("Binding=\"{Binding PopHidden}\" Value=\"True\"", xaml);
        Assert.Contains("Value=\"0.6\"", xaml);
    }

    [Fact]
    public void Quiet_popped_out_email_places_cleanly_on_first_show()
    {
        var showPopped = SourceText.Body(SourceText.Read("ViewWindow.PopOut.cs"), "void ShowPopped(WindowTab t");
        var nullRect = showPopped.IndexOf("if (t.PopRect == null)", StringComparison.Ordinal);
        var place = showPopped.IndexOf("PlacePopped(t, ContentRect(), activate: front);", StringComparison.Ordinal);
        Assert.True(nullRect > 0 && place > nullRect,
            "ShowPopped must place a quiet-joined popup that has no PopRect yet instead of showing it unplaced");
    }

    [Fact]
    public void GiveBack_CloseView_and_Quit_never_skip_PopHidden_windows()
    {
        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var closeTab = SourceText.Body(vw, "void CloseTab(");
        Assert.DoesNotContain("PopHidden", closeTab);
        var closeAll = SourceText.Body(vw, "public void CloseAllTabs(");
        Assert.DoesNotContain("PopHidden", closeAll);

        var vm = SourceText.Read("ViewManager.cs");
        var releaseAll = SourceText.Body(vm, "public void ReleaseAll(");
        Assert.DoesNotContain("PopHidden", releaseAll);
    }
}
