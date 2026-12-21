using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Event sequences as Focus sees them, fed to NewWindowTracker, then decided by NewWindowRule.
public class NewWindowTrackerTests
{
    const nint T3 = 1, Strip = 2, Taskbar = 3, Explorer = 10, Splash = 11, Word = 12;
    long _now = 1_000_000, _input = 1_000_000;
    readonly NewWindowTracker<string> _t = new();

    void At(long ms) => _now += ms;
    void Click() => _input = _now;
    void Front(nint fg) =>
        _t.Foreground(fg, fg == T3 ? ("Work", "Work", "T3 Code") : null, focusHost: fg == Strip, _now);
    NewWindowRule.Held? Show(nint hwnd, nint fg, bool splash = false) => _t.Shown(hwnd, fg, _now, _input, splash);

    NewWindowRule.Verdict Decide(NewWindowRule.Held? held, bool foreground = true) => NewWindowRule.Decide(
        new("explorer", _now, _input, IsFocus: false, HeldProcess: false, IsForeground: foreground, Refusal: null),
        held, viewShowing: true, showingAll: false);

    [Fact]
    public void A_window_given_back_and_shown_again_never_rejoins()
    {
        Front(T3); Click();
        _t.Created(Explorer, _now); // it joined moments ago...
        At(500); _t.GivenBack(Explorer, _now); // ...and the grey ✕ gave it back
        Front(Strip); // the click on the ✕: Focus's own window, which doesn't break the claim
        Assert.Null(Show(Explorer, Strip)); // ShowAtPlacement shows it again
        Front(Explorer);
        Assert.Null(Show(Explorer, Explorer));
    }

    [Fact]
    public void A_window_made_long_ago_never_joins()
    {
        _t.Created(Explorer, _now); // ignored: no held tab yet
        Front(T3); Click();
        Assert.Null(Show(Explorer, T3));
    }

    [Fact]
    public void Not_joined_after_the_taskbar_took_the_front()
    {
        Front(T3); Click();
        At(300); Front(Taskbar); Click();
        At(300); _t.Created(Explorer, _now);
        Assert.Null(Show(Explorer, Taskbar));
        Assert.False(Decide(_t.Shown(Explorer, Explorer, _now, _input, false)).Join);
    }

    [Fact]
    public void Joins_when_its_foreground_comes_before_its_show()
    {
        Front(T3); Click();
        At(200); _t.Created(Explorer, _now);
        At(100); Front(Explorer); // seems to break the claim
        var held = Show(Explorer, Explorer);
        Assert.NotNull(held);
        Assert.True(Decide(held).Join);
    }

    [Fact]
    public void Not_joined_after_twenty_minutes_in_the_held_tab_with_no_input()
    {
        Front(T3); Click();
        At(20 * 60_000); _t.Created(Explorer, _now); // a Windows Update or OneDrive prompt
        Assert.Null(Show(Explorer, T3));
        Front(Explorer);
        Assert.Null(Show(Explorer, Explorer));
    }

    [Fact]
    public void A_splash_tool_window_carries_the_claim_to_the_document()
    {
        Front(T3); Click(); // open a .docx from T3
        At(800); _t.Created(Splash, _now);
        Assert.Null(Show(Splash, T3, splash: true)); // never a tab itself
        At(50); Front(Splash); // doesn't break the claim
        At(6_000); _t.Created(Word, _now);
        var held = Show(Word, Splash);
        Assert.NotNull(held);
        Front(Word);
        Assert.True(Decide(held).Join);
    }

    [Fact]
    public void A_refused_candidate_in_front_ends_the_chain()
    {
        Front(T3); Click();
        At(200); _t.Created(Explorer, _now);
        Assert.NotNull(Show(Explorer, T3));
        Front(Explorer);
        _t.Refused(Explorer); // e.g. a dialog-like window the filters turned down
        At(1_000); _t.Created(Word, _now);
        Assert.Null(Show(Word, Explorer));
    }

    [Fact]
    public void WebView2_office_launch_claims_slow_excel_even_when_excel_is_held_elsewhere()
    {
        const nint Excel = 20;
        // No WindowTab was ever in front; user clicks ms-excel: inside a built-in WebView2 tab in "Project".
        Click();
        _t.ClaimLaunch("Project", "Project", "SharePoint", _now, officeLaunch: true);
        // Focus's own host window stays in front (focusHost: true) and does not break or lose the claim.
        At(100); _t.Foreground(Strip, null, focusHost: true, _now);
        Assert.True(_t.HasOfficeLaunchClaim(_now));
        // Excel creates its workbook window at +2 s, then downloads from SharePoint for 8 s before showing at +10 s.
        At(1_900); _t.Created(Excel, _now);
        At(8_000);
        Assert.True(_t.IsNew(Excel, _now, _t.MaxCreatedAgeMs(_now, Excel)));
        var held = _t.Shown(Excel, Strip, _now, _input, splash: false, process: "EXCEL");
        Assert.NotNull(held);
        Assert.True(held.Value.OfficeLaunch);
        var verdict = NewWindowRule.Decide(
            new("EXCEL", _now, _input, IsFocus: false, HeldProcess: true, IsForeground: true, Refusal: null),
            held, viewShowing: true, showingAll: false);
        Assert.True(verdict.Join);
        Assert.Contains("Project", verdict.Reason);
    }

    [Fact]
    public void Browser_sharepoint_excel_joins_active_view_when_foreground_comes_before_show()
    {
        const nint Brave = 30, Excel = 31;
        _t.Foreground(Brave, ("Finance", "Finance", "SharePoint - Brave"), focusHost: false, _now, fromBrowser: true);
        Click();
        At(1_500); _t.Created(Excel, _now);
        // 7 s later Excel takes foreground just before its SHOW event arrives.
        At(7_000); _t.Foreground(Excel, null, focusHost: false, _now);
        Assert.True(_t.HasOfficeLaunchClaim(_now, Excel));
        Assert.False(_t.HasOfficeLaunchClaim(_now)); // broken for unrelated windows, still valid for Excel itself
        var held = _t.Shown(Excel, Excel, _now, _input, splash: false, process: "EXCEL");
        Assert.NotNull(held);
        var verdict = NewWindowRule.Decide(
            new("EXCEL", _now, _input, IsFocus: false, HeldProcess: true, IsForeground: true, Refusal: null),
            held, viewShowing: true, showingAll: false);
        Assert.True(verdict.Join);
        Assert.Contains("Finance", verdict.Reason);
    }

    [Fact]
    public void Taskbar_breaks_office_launch_claim_and_non_office_keeps_short_created_window()
    {
        const nint Excel = 40;
        Click();
        _t.ClaimLaunch("Project", "Project", "SharePoint", _now, officeLaunch: true);
        // Non-Office window created 7 s before showing is still rejected (> CreatedWithinMs).
        At(500); _t.Created(Explorer, _now);
        At(7_000);
        Assert.Null(_t.Shown(Explorer, Strip, _now, _input, splash: false, process: "explorer"));

        // Taskbar taking foreground breaks the Office launch claim.
        _t.Foreground(Taskbar, null, focusHost: false, _now);
        Assert.False(_t.HasOfficeLaunchClaim(_now, Excel));
        _t.Created(Excel, _now);
        Assert.Null(_t.Shown(Excel, Excel, _now, _input, splash: false, process: "EXCEL"));
    }

    [Theory]
    [InlineData("Outlook - Quarterly Numbers.msg", "EXCEL")]
    [InlineData("File Explorer - Budgets", "EXCEL")]
    [InlineData("Microsoft Teams", "WINWORD")]
    [InlineData("T3 Code", "POWERPNT")]
    public void Non_browser_held_apps_claim_slow_office_windows_even_when_office_held_elsewhere(string tabTitle, string officeProcess)
    {
        const nint AppTab = 50, OfficeWin = 51;
        _t.Foreground(AppTab, ("ClientA", "ClientA", tabTitle), focusHost: false, _now, fromBrowser: false);
        Click();
        Assert.True(_t.HasOfficeLaunchClaim(_now));

        // Office window created at +2 s and shows 10 s later (total 12 s <= OfficeLaunchGraceMs).
        At(2_000); _t.Created(OfficeWin, _now);
        At(10_000);
        Assert.True(_t.IsNew(OfficeWin, _now, _t.MaxCreatedAgeMs(_now, OfficeWin)));
        var held = _t.Shown(OfficeWin, AppTab, _now, _input, splash: false, process: officeProcess);
        Assert.NotNull(held);
        var verdict = NewWindowRule.Decide(
            new(officeProcess, _now, _input, IsFocus: false, HeldProcess: true, IsForeground: true, Refusal: null),
            held, viewShowing: true, showingAll: false);
        Assert.True(verdict.Join);
        Assert.Contains("ClientA", verdict.Reason);
    }

    [Fact]
    public void Office_splash_startup_dialogs_and_helpers_carry_claim_without_breaking_it()
    {
        const nint OutlookTab = 60, Helper = 61, SplashWin = 62, Dialog = 63, SysDialog = 64, ExcelWin = 65;
        _t.Foreground(OutlookTab, ("Finance", "Finance", "Q4 Forecast - Outlook"), focusHost: false, _now, fromBrowser: false);
        Click();

        // protocolhandler, MsoSplash, NUIDialog, and #32770 take foreground and show before XLMAIN appears.
        At(500); _t.Created(Helper, _now);
        _t.Foreground(Helper, null, focusHost: false, _now, officeTransientOrApp: true);
        Assert.Null(_t.Shown(Helper, Helper, _now, _input, splash: true, process: "protocolhandler", windowClass: "HelperWnd"));
        Assert.True(_t.HasOfficeLaunchClaim(_now));

        At(1_500); _t.Created(SplashWin, _now);
        _t.Foreground(SplashWin, null, focusHost: false, _now, officeTransientOrApp: true);
        Assert.Null(_t.Shown(SplashWin, SplashWin, _now, _input, splash: true, process: "EXCEL", windowClass: "MsoSplash"));
        Assert.True(_t.HasOfficeLaunchClaim(_now));

        At(2_000); _t.Created(Dialog, _now);
        _t.Foreground(Dialog, null, focusHost: false, _now, officeTransientOrApp: true);
        Assert.Null(_t.Shown(Dialog, Dialog, _now, _input, splash: true, process: "EXCEL", windowClass: "NUIDialog"));
        _t.Refused(Dialog, officeTransient: true); // refusing an Office dialog must never poison _broken
        Assert.True(_t.HasOfficeLaunchClaim(_now));

        At(2_000); _t.Foreground(SysDialog, null, focusHost: false, _now, officeTransientOrApp: true);
        Assert.True(_t.HasOfficeLaunchClaim(_now));

        // 5 s later (11 s total), the real Excel workbook window appears and joins "Finance".
        At(1_000); _t.Created(ExcelWin, _now);
        At(4_000); _t.Foreground(ExcelWin, null, focusHost: false, _now, officeTransientOrApp: true);
        var held = _t.Shown(ExcelWin, ExcelWin, _now, _input, splash: false, process: "EXCEL", windowClass: "XLMAIN");
        Assert.NotNull(held);
        var verdict = NewWindowRule.Decide(
            new("EXCEL", _now, _input, IsFocus: false, HeldProcess: true, IsForeground: true, Refusal: null),
            held, viewShowing: true, showingAll: false);
        Assert.True(verdict.Join);
        Assert.Contains("Finance", verdict.Reason);
    }

    [Fact]
    public void Active_office_launch_evidence_requires_explicit_launch_or_unattached_office_chain()
    {
        const nint OutlookTab = 70, SplashWin = 71, ExcelWin = 72;

        // Merely having a held tab in front is NOT active Office launch evidence: clicking a pinned Excel
        // taskbar icon when no document is launching must still wake the hidden Excel view.
        _t.Foreground(OutlookTab, ("Work", "Work", "Inbox - Outlook"), focusHost: false, _now, fromBrowser: false);
        Click();
        Assert.True(_t.HasOfficeLaunchClaim(_now));
        Assert.False(_t.HasExplicitOfficeLaunch(_now));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now));

        // A non-Office cross-process window (Explorer) in the chain is NOT Office launch evidence either.
        At(200); _t.Created(Explorer, _now);
        Assert.NotNull(_t.Shown(Explorer, OutlookTab, _now, _input, splash: false, process: "explorer", windowClass: "CabinetWClass"));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now));

        // Once an Office splash/helper takes foreground or shows, evidence becomes true (unless attached/destroyed/expired).
        At(300); _t.Created(SplashWin, _now);
        _t.Foreground(SplashWin, null, focusHost: false, _now, officeTransientOrApp: true);
        Assert.True(_t.HasActiveOfficeLaunchEvidence(_now));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now, include: h => h != SplashWin)); // excluded if already attached
        _t.Destroyed(SplashWin);
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now));

        // An Office workbook showing via Shown also counts as evidence within OfficeLaunchGraceMs.
        At(300); _t.Created(ExcelWin, _now);
        Assert.NotNull(_t.Shown(ExcelWin, OutlookTab, _now, _input, splash: false, process: "EXCEL", windowClass: "XLMAIN"));
        Assert.True(_t.HasActiveOfficeLaunchEvidence(_now));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now + NewWindowRule.OfficeLaunchGraceMs + 1));

        // Explicit ClaimLaunch(..., officeLaunch: true) provides evidence within OfficeLaunchGraceMs,
        // and clears once a different held tab takes foreground or the grace window expires.
        At(200);
        _t.ClaimLaunch("Work", "Work", "SharePoint", _now, officeLaunch: true);
        Assert.True(_t.HasExplicitOfficeLaunch(_now));
        Assert.True(_t.HasActiveOfficeLaunchEvidence(_now));
        Assert.False(_t.HasExplicitOfficeLaunch(_now + NewWindowRule.OfficeLaunchGraceMs + 1));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now + NewWindowRule.OfficeLaunchGraceMs + 1));

        _t.Foreground(ExcelWin, ("Work", "Work", "Book1.xlsx - Excel"), focusHost: false, _now);
        Assert.False(_t.HasExplicitOfficeLaunch(_now));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now));
    }

    [Fact]
    public void Alt_tabbing_to_existing_unheld_excel_window_breaks_claim()
    {
        const nint ExistingExcel = 80, NewExcel = 81;
        Front(T3); Click();

        // An existing unheld Excel window was not created recently and there is no explicit OfficeLaunch:
        // IsNonBreakingOfficeForeground is false, so Foreground breaks the claim.
        var nonBreaking = NewWindowRule.IsNonBreakingOfficeForeground(
            "EXCEL", "XLMAIN",
            explicitOfficeLaunch: _t.HasExplicitOfficeLaunch(_now),
            createdRecently: _t.IsNew(ExistingExcel, _now, NewWindowRule.OfficeLaunchGraceMs));
        Assert.False(nonBreaking);

        At(500);
        _t.Foreground(ExistingExcel, null, focusHost: false, _now, officeTransientOrApp: nonBreaking);
        Assert.False(_t.HasOfficeLaunchClaim(_now));
        _t.Created(NewExcel, _now);
        Assert.Null(_t.Shown(NewExcel, NewExcel, _now, _input, splash: false, process: "EXCEL", windowClass: "XLMAIN"));
    }

    [Fact]
    public void ClearClaim_resets_held_claim_explicit_office_launch_and_office_chain_while_keeping_given_back()
    {
        const nint SplashWin = 90, ExcelWin = 91, GivenBackWin = 92;

        // Arm a held claim + explicit Office launch + Office splash chain, and record a given-back window.
        Click();
        _t.ClaimLaunch("Finance", "Finance", "SharePoint", _now, officeLaunch: true);
        _t.Created(SplashWin, _now);
        _t.Foreground(SplashWin, null, focusHost: false, _now, officeTransientOrApp: true);
        _t.Created(GivenBackWin, _now);
        _t.GivenBack(GivenBackWin, _now);

        Assert.Equal("Finance", _t.View);
        Assert.True(_t.HasOfficeLaunchClaim(_now));
        Assert.True(_t.HasExplicitOfficeLaunch(_now));
        Assert.True(_t.HasActiveOfficeLaunchEvidence(_now));

        // ClearClaim resets the active claim, explicit Office launch, and Office chain.
        _t.ClearClaim();

        Assert.Null(_t.View);
        Assert.False(_t.HasOfficeLaunchClaim(_now));
        Assert.False(_t.HasExplicitOfficeLaunch(_now));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now));

        // New Office windows cannot join while cleared.
        At(100);
        _t.Created(ExcelWin, _now);
        Assert.Null(_t.Shown(ExcelWin, ExcelWin, _now, _input, splash: false, process: "EXCEL", windowClass: "XLMAIN"));

        // Re-arming on the same view later does not resurrect the old explicit Office launch or chain,
        // and the previously given-back window is still rejected as not new.
        _t.Foreground(T3, ("Finance", "Finance", "SharePoint"), focusHost: false, _now);
        Assert.False(_t.HasExplicitOfficeLaunch(_now));
        Assert.False(_t.HasActiveOfficeLaunchEvidence(_now));
        Assert.False(_t.IsNew(GivenBackWin, _now));
    }

    [Fact]
    public void ViewManager_NewWindows_wires_office_join_improvements()
    {
        var text = SourceText.Read("ViewManager.NewWindows.cs");

        var noteCreated = SourceText.Body(text, "void NoteCreated(IntPtr hwnd)");
        Assert.Contains("_cross.HasOfficeLaunchClaim(now, hwnd)", noteCreated);
        Assert.Contains("PreferCross = claimFront != null", noteCreated);

        var noteForeground = SourceText.Body(text, "void NoteForeground(IntPtr hwnd)");
        Assert.Contains("_cross.HasExplicitOfficeLaunch(now)", noteForeground);
        Assert.Contains("_cross.IsNewSinceClaim(hwnd, now, NewWindowRule.OfficeLaunchGraceMs)", noteForeground);
        Assert.Contains("NewWindowRule.IsNonBreakingOfficeForeground(", noteForeground);

        var heldTabAt = SourceText.Body(text, "? HeldTabAt(");
        Assert.Contains("!((IViewHost)host).IsShown", heldTabAt);

        var noteShownByOther = SourceText.Body(text, "void NoteShownByOther(IntPtr hwnd)");
        RestoreListedTests.InOrder(noteShownByOther,
            "if (RestoreWants(hwnd, process, cls))",
            "_born.Remove(hwnd);",
            "return;");

        var noteShown = SourceText.Body(text, "void NoteShown(IntPtr hwnd)");
        Assert.Contains("b.IsOffice ? NewWindowRule.OfficeLaunchGraceMs : ShowWithinMs", noteShown);
        RestoreListedTests.InOrder(noteShown,
            "if (b.PreferCross && b.Cross == null && !b.Queued)",
            "NoteShownByOther(hwnd);",
            "if (!_born.TryGetValue(hwnd, out var current) || current != b) return;",
            "RestoreWants(hwnd, Native.GetProcessName(hwnd))",
            "_born.Remove(hwnd);");

        var pickView = SourceText.Body(text, "Workspace? PickView(Born b)");
        Assert.Contains("Holds(b.Front, b.Pid) || b.PreferCross", pickView);
        Assert.DoesNotContain("b.IsOffice || HoldsOfficeProcess(b.Pid)", pickView);

        var joinLater = SourceText.Body(text, "async void JoinLater(IntPtr hwnd)");
        Assert.Contains("NewWindowRule.MaxJoinWaitMs(b.IsOffice)", joinLater);
        Assert.Contains("NewWindowRule.NextPollDelayMs(i)", joinLater);
        Assert.Contains("IsForegroundForJoin(hwnd, b)", joinLater);

        var joinCross = SourceText.Body(text, "async Task JoinCross(IntPtr hwnd, Born b)");
        Assert.DoesNotContain("Task.Delay(", joinCross);
        Assert.Contains("IsForegroundForJoin(hwnd, b, process)", joinCross);

        var helper = SourceText.Body(text, "internal bool HasActiveOfficeLaunchForOtherView(Workspace hiddenWs)");
        Assert.Contains("claimView != hiddenWs", helper);
        Assert.Contains("IsShowing(claimView)", helper);
        Assert.Contains("_cross.HasActiveOfficeLaunchEvidence(now, h => !_attached.Contains(h))", helper);
        Assert.Contains("foreach (var (hwnd, b) in _born)", helper);
        Assert.Contains("b.IsOffice", helper);
        Assert.Contains("!_attached.Contains(hwnd)", helper);
        Assert.Contains("NewWindowRule.OfficeLaunchGraceMs", helper);
        Assert.DoesNotContain("_cross.HasOfficeLaunchClaim(", helper);

        // Outside-Excel guard: RecentFrontView / NoteCreated / NoteShown / JoinLater / JoinCross / NoteWebLaunch
        var recentFront = SourceText.Body(text, "Workspace? RecentFrontView(");
        Assert.Contains("NewWindowRule.SameAppFrontAllowed(", recentFront);
        Assert.Contains("if (_frontHost == null)", recentFront);
        Assert.Contains("if (claimFront == null && isOffice && _cross.IsBrokenByOther(hwnd)) return;", noteCreated);
        Assert.Contains("if (_cross.IsBrokenByOther(hwnd))", noteShown);
        Assert.Contains("if (b.IsOffice && _cross.IsBrokenByOther(hwnd)) return;", joinLater);
        Assert.Contains("if (!SameAppDepartureAllows(hwnd, b)) return;", joinLater);
        Assert.Contains("if (b.ClaimGen != _cross.ClaimGeneration || (b.IsOffice && _cross.IsBrokenByOther(hwnd)))", joinCross);
        var noteWeb = SourceText.Body(text, "internal void NoteWebLaunch(");
        Assert.Contains("if (ViewInFront(Native.GetForegroundWindow()) != view) return;", noteWeb);
    }

    [Fact]
    public void SameAppFrontAllowed_rejects_outside_window_even_within_FrontGraceMs()
    {
        const nint DesktopOrExplorer = 0x5555;
        const nint NewExcel = 0x7777;

        // Focus still in front -> allowed.
        Assert.True(NewWindowRule.SameAppFrontAllowed(
            focusInFront: true, leftAt: long.MaxValue, now: 10_000, graceMs: 500,
            leftBy: 0, candidateHwnd: NewExcel));

        // User clicked Desktop / unattached Explorer 150 ms before double-clicking an .xlsx (< 500 ms grace) -> MUST reject!
        Assert.False(NewWindowRule.SameAppFrontAllowed(
            focusInFront: false, leftAt: 10_000, now: 10_150, graceMs: 500,
            leftBy: DesktopOrExplorer, candidateHwnd: NewExcel));

        // Newly created Excel window itself took foreground before EVENT_OBJECT_CREATE arrived (150 ms <= 500 ms) -> allowed!
        Assert.True(NewWindowRule.SameAppFrontAllowed(
            focusInFront: false, leftAt: 10_000, now: 10_150, graceMs: 500,
            leftBy: NewExcel, candidateHwnd: NewExcel));

        // Office splash/helper took foreground before workbook creation (150 ms <= 500 ms) -> allowed!
        Assert.True(NewWindowRule.SameAppFrontAllowed(
            focusInFront: false, leftAt: 10_000, now: 10_150, graceMs: 500,
            leftBy: DesktopOrExplorer, candidateHwnd: NewExcel, leftByOfficeChain: true));

        // Grace expired (> 500 ms) -> rejected even for candidate itself.
        Assert.False(NewWindowRule.SameAppFrontAllowed(
            focusInFront: false, leftAt: 10_000, now: 10_600, graceMs: 500,
            leftBy: NewExcel, candidateHwnd: NewExcel));
    }

    [Fact]
    public void IsBrokenByOther_distinguishes_outside_window_from_candidate_foreground_first()
    {
        const nint Browser = 0x1001, Excel = 0x2002;
        _t.Foreground(Browser, ("Work", "Work", "Edge"), focusHost: false, _now, fromBrowser: true);
        Assert.False(_t.IsBrokenByOther(Excel));

        // Outside Explorer/Desktop takes foreground -> broken by other for Excel.
        At(100);
        _t.Foreground(Taskbar, null, focusHost: false, _now);
        Assert.True(_t.IsBrokenByOther(Excel));
        Assert.False(_t.IsBrokenByOther(Taskbar));
    }

    [Fact]
    public void Excel_created_while_outside_does_not_join_if_user_returns_to_Focus_before_it_shows()
    {
        const nint Browser = 0x1001, OutsideExcel = 0x2002;
        _t.Foreground(Browser, ("Work", "Work", "Edge"), focusHost: false, _now, fromBrowser: true);

        // User clicks Desktop / outside Explorer -> breaks claim.
        At(200);
        _t.Foreground(Taskbar, null, focusHost: false, _now);
        Assert.True(_t.IsBrokenByOther(OutsideExcel));

        // Outside Excel creates its window while user is outside -> Created must NOT record it.
        At(300);
        _t.Created(OutsideExcel, _now);

        // User clicks back into Focus while Excel is still loading -> claim resets, but OutsideExcel is not new!
        At(1_000);
        _t.Foreground(Browser, ("Work", "Work", "Edge"), focusHost: false, _now, fromBrowser: true);
        Click();
        At(2_000);
        Assert.False(_t.IsNew(OutsideExcel, _now, NewWindowRule.OfficeLaunchGraceMs));
        Assert.Null(_t.Shown(OutsideExcel, OutsideExcel, _now, _input, splash: false, process: "EXCEL"));
    }

    [Fact]
    public void Outside_Excel_created_before_returning_to_Focus_fails_IsNewSinceClaim()
    {
        const nint Browser = 0x1001, OutsideExcel = 0x2002;
        _t.Foreground(Browser, ("Work", "Work", "Edge"), focusHost: false, _now, fromBrowser: true);
        // Suppose OutsideExcel was somehow created while unbroken at t=1000, then user left and returned at t=4000.
        At(1_000);
        _t.Created(OutsideExcel, _now);
        At(2_000);
        _t.Foreground(Taskbar, null, focusHost: false, _now);
        At(4_000);
        _t.Foreground(Browser, ("Work", "Work", "Edge"), focusHost: false, _now, fromBrowser: true);

        At(6_000);
        Assert.False(_t.IsNewSinceClaim(OutsideExcel, _now, NewWindowRule.OfficeLaunchGraceMs));
    }

    [Fact]
    public void IsBrokenByOther_is_true_after_Refused_and_GivenBack_clears_chain()
    {
        const nint Browser = 0x1001, ChildWin = 0x3003, NewExcel = 0x4004;
        _t.Foreground(Browser, ("Work", "Work", "Edge"), focusHost: false, _now, fromBrowser: true);
        Click();
        At(100);
        _t.Created(ChildWin, _now);
        _t.Foreground(ChildWin, null, focusHost: false, _now);
        Assert.NotNull(_t.Shown(ChildWin, ChildWin, _now, _input, splash: false, process: "notepad"));

        // Refusing the foreground chain window breaks the claim with _brokenBy = 0; IsBrokenByOther must still be true.
        _t.Refused(ChildWin);
        Assert.True(_t.IsBrokenByOther(NewExcel));

        // Same for GivenBack on a foreground chain window.
        At(500);
        _t.Foreground(Browser, ("Work", "Work", "Edge"), focusHost: false, _now, fromBrowser: true);
        Click();
        At(100);
        _t.Created(ChildWin, _now);
        _t.Foreground(ChildWin, null, focusHost: false, _now);
        Assert.NotNull(_t.Shown(ChildWin, ChildWin, _now, _input, splash: false, process: "explorer"));
        _t.GivenBack(ChildWin, _now);
        Assert.True(_t.IsBrokenByOther(NewExcel));
    }
}
