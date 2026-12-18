using FocusApp;
using Xunit;

namespace Focus.Tests;

public class OfficeCrashRuleTests
{
    const long T = 1_000_000;

    [Theory]
    [InlineData(ProcessExitKind.StillRunning, false)]
    [InlineData(ProcessExitKind.StillRunning, true)]
    [InlineData(ProcessExitKind.CleanExit, false)]
    [InlineData(ProcessExitKind.CleanExit, true)]
    [InlineData(ProcessExitKind.Gone, false)]
    public void Non_crash_exits_never_trigger_suppression(ProcessExitKind exit, bool expectedAlive)
    {
        var guard = new OfficeCrashGuard();

        Assert.False(guard.NoteProcessExit("EXCEL", pid: 100, exit, expectedAlive, T));
        Assert.False(guard.IsSuppressed("EXCEL", T));
        Assert.False(guard.IsSuppressed("excel.exe", T));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Abnormal_exit_triggers_30s_suppression_even_for_single_window(bool expectedAlive)
    {
        var guard = new OfficeCrashGuard();

        Assert.True(guard.NoteProcessExit("EXCEL.exe", pid: 200, ProcessExitKind.AbnormalExit, expectedAlive, T + 5_000));
        Assert.True(guard.IsSuppressed("EXCEL", T + 5_000));
        Assert.True(guard.IsSuppressed("excel.exe", T + 5_000 + OfficeCrashRule.SuppressionMs - 1));
        Assert.False(guard.IsSuppressed("EXCEL", T + 5_000 + OfficeCrashRule.SuppressionMs));

        // Other Office apps are unaffected.
        Assert.False(guard.IsSuppressed("WINWORD", T + 5_000));
        Assert.False(guard.IsSuppressed("POWERPNT", T + 5_000));
    }

    [Fact]
    public void Gone_when_expected_alive_triggers_30s_suppression_while_gone_when_not_expected_alive_does_not()
    {
        var guard = new OfficeCrashGuard();

        // Single workbook closed cleanly and exited quickly: expectedAlive == false -> no suppression.
        Assert.False(guard.NoteProcessExit("EXCEL", pid: 300, ProcessExitKind.Gone, expectedAlive: false, T));
        Assert.False(guard.IsSuppressed("EXCEL", T));

        // Process vanished while >1 workbook was open or another attached tab of same PID existed -> suppress 30s.
        Assert.True(guard.NoteProcessExit("EXCEL", pid: 4242, ProcessExitKind.Gone, expectedAlive: true, T + 1_000));
        Assert.True(guard.IsSuppressed("EXCEL", T + 1_000));
        Assert.True(guard.IsSuppressed("EXCEL", T + 1_000 + OfficeCrashRule.SuppressionMs - 1));
        Assert.False(guard.IsSuppressed("EXCEL", T + 1_000 + OfficeCrashRule.SuppressionMs));
    }

    [Theory]
    [InlineData("notepad")]
    [InlineData("notepad.exe")]
    [InlineData("brave")]
    [InlineData("OUTLOOK")]
    [InlineData("explorer")]
    [InlineData("")]
    [InlineData(null)]
    public void Non_office_processes_are_ignored(string? process)
    {
        var guard = new OfficeCrashGuard();

        Assert.False(guard.NoteProcessExit(process, pid: 123, ProcessExitKind.AbnormalExit, expectedAlive: true, T));
        Assert.False(guard.NoteProcessExit(process, pid: 123, ProcessExitKind.Gone, expectedAlive: true, T + 100));
        Assert.False(guard.IsSuppressed(process, T + 100));
    }

    [Fact]
    public void Suppression_expires_and_clears_per_process_or_globally()
    {
        var guard = new OfficeCrashGuard();

        Assert.True(guard.NoteProcessExit("EXCEL", pid: 10, ProcessExitKind.AbnormalExit, expectedAlive: false, T));
        Assert.True(guard.NoteProcessExit("WINWORD.exe", pid: 20, ProcessExitKind.AbnormalExit, expectedAlive: false, T));
        Assert.True(guard.IsSuppressed("EXCEL", T + 1_000));
        Assert.True(guard.IsSuppressed("WINWORD", T + 1_000));

        // Clear one Office process only: WINWORD stays suppressed.
        guard.Clear("excel.exe");
        Assert.False(guard.IsSuppressed("EXCEL", T + 1_000));
        Assert.True(guard.IsSuppressed("WINWORD", T + 1_000));

        // Trigger again, then ClearAll clears everything immediately.
        Assert.True(guard.NoteProcessExit("POWERPNT", pid: 30, ProcessExitKind.Gone, expectedAlive: true, T + 2_000));
        Assert.True(guard.IsSuppressed("POWERPNT", T + 2_000));
        guard.ClearAll();
        Assert.False(guard.IsSuppressed("WINWORD", T + 2_000));
        Assert.False(guard.IsSuppressed("POWERPNT", T + 2_000));

        // Extending an active suppression restarts the 30s timer from the later crash.
        Assert.True(guard.NoteProcessExit("EXCEL", pid: 40, ProcessExitKind.AbnormalExit, expectedAlive: false, T + 10_000));
        Assert.True(guard.NoteProcessExit("EXCEL", pid: 40, ProcessExitKind.Gone, expectedAlive: true, T + 15_000));
        Assert.True(guard.IsSuppressed("EXCEL", T + 10_000 + OfficeCrashRule.SuppressionMs));
        Assert.False(guard.IsSuppressed("EXCEL", T + 15_000 + OfficeCrashRule.SuppressionMs));
    }

    [Theory]
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/book.xlsx", "EXCEL")]
    [InlineData("MS-WORD:ofe|u|https://contoso.sharepoint.com/doc.docx", "WINWORD")]
    [InlineData("ms-powerpoint:ofe|u|https://contoso.sharepoint.com/deck.pptx", "POWERPNT")]
    [InlineData("https://contoso.sharepoint.com/sites/team", null)]
    [InlineData("mailto:user@example.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ProcessForProtocolUri_maps_only_office_protocol_schemes(string? uri, string? expected) =>
        Assert.Equal(expected, OfficeCrashRule.ProcessForProtocolUri(uri));

    [Fact]
    public void Sequential_close_of_two_excel_workbooks_within_5s_does_not_false_suppress()
    {
        var guard = new OfficeCrashGuard();
        var probes = new OfficeCrashProbeTracker();
        var hwndA = new IntPtr(0x1001);
        var hwndB = new IntPtr(0x1002);
        const uint pid = 500;

        // Workbook A closes via COM while >1 workbook is open.
        var epochA = probes.NoteMultiWorkbookClose(pid, hwndA, T);
        Assert.True(probes.HasMultiWorkbookClose(hwndA, pid, T, epochA, T + 20));

        // Workbook A destroys at T+50: consumes hwndA's marker and starts an expectedAlive=true probe.
        Assert.True(probes.ConsumeMultiWorkbookClose(hwndA, pid, T + 50));
        // Background callback from OnOfficeMultiWorkbookClose(pid, hwndA) now skips because hwndA was consumed.
        Assert.False(probes.HasMultiWorkbookClose(hwndA, pid, T, epochA, T + 60));

        var (probeA, supersededA) = probes.StartProbe("EXCEL", pid, expectedAlive: true);
        Assert.Null(supersededA);
        Assert.True(probes.IsProbeCurrent(probeA));

        // Workbook B (the LAST workbook) closes intentionally at T+800 (within 1.5s and within 5s).
        // hwndB has no multi-workbook marker, so expectedAlive is false -> cancels probeA!
        Assert.False(probes.ConsumeMultiWorkbookClose(hwndB, pid, T + 800));
        var cancelled = probes.CancelPid(pid);
        Assert.Equal(probeA, cancelled);
        Assert.False(probes.IsProbeCurrent(probeA));

        // Workbook B's own check sees CleanExit or Gone with expectedAlive=false -> no suppression.
        Assert.False(guard.NoteProcessExit("EXCEL", pid, ProcessExitKind.CleanExit, expectedAlive: false, T + 810));
        Assert.False(guard.NoteProcessExit("EXCEL", pid, ProcessExitKind.Gone, expectedAlive: false, T + 810));
        Assert.False(guard.IsSuppressed("EXCEL", T + 810));

        // Even when probeA's +500ms/+1500ms timer later wakes up, IsProbeCurrent(probeA) is false so it does nothing.
        Assert.False(probes.IsProbeCurrent(probeA));
    }

    [Fact]
    public void Sequential_close_of_two_word_or_excel_tabs_within_1500ms_supersedes_earlier_probe()
    {
        var guard = new OfficeCrashGuard();
        var probes = new OfficeCrashProbeTracker();
        const uint pid = 600;

        // Tab 1 closes intentionally while Tab 2 is still attached & not closing (e.g. Close view and windows).
        var (probe1, _) = probes.StartProbe("WINWORD", pid, expectedAlive: true);
        Assert.True(probes.IsProbeCurrent(probe1));
        Assert.True(probes.HasActiveExpectedAlive(pid));

        // 300ms later, Tab 2 (last tab) closes intentionally -> CancelPid supersedes probe1.
        var cancelled = probes.CancelPid(pid);
        Assert.Equal(probe1, cancelled);
        Assert.False(probes.IsProbeCurrent(probe1));
        Assert.False(probes.HasActiveExpectedAlive(pid));

        // Tab 2 starts its own follow-up with expectedAlive=false (process still shutting down).
        var (probe2, superseded) = probes.StartProbe("WINWORD", pid, expectedAlive: false);
        Assert.Null(superseded);
        Assert.False(probes.IsProbeCurrent(probe1));
        Assert.True(probes.IsProbeCurrent(probe2));

        // Process exits cleanly (code 0) at +500ms: no suppression.
        Assert.False(guard.NoteProcessExit("WINWORD", pid, ProcessExitKind.CleanExit, probe2.ExpectedAlive, T + 800));
        probes.FinishProbe(probe2);
        Assert.False(probes.IsProbeCurrent(probe2));
        Assert.False(guard.IsSuppressed("WINWORD", T + 800));
    }

    [Fact]
    public void Explicit_office_protocol_launch_invalidates_pending_probes_for_that_office_process_only()
    {
        var guard = new OfficeCrashGuard();
        var probes = new OfficeCrashProbeTracker();
        var hwndA = new IntPtr(0x2001);

        // In-flight Excel probe, queued Excel multi-workbook close, and an unrelated in-flight Word probe.
        var excelEpoch = probes.NoteMultiWorkbookClose(700, hwndA, T);
        var (excelProbe, _) = probes.StartProbe("EXCEL", pid: 700, expectedAlive: true);
        var (wordProbe, _) = probes.StartProbe("WINWORD", pid: 701, expectedAlive: true);

        // Prior crash suppression is active for both Excel and Word.
        Assert.True(guard.NoteProcessExit("EXCEL", pid: 700, ProcessExitKind.AbnormalExit, expectedAlive: true, T));
        Assert.True(guard.NoteProcessExit("WINWORD", pid: 701, ProcessExitKind.AbnormalExit, expectedAlive: true, T));

        // User clicks an ms-excel: protocol link -> clears EXCEL suppression AND bumps EXCEL probe epoch.
        guard.Clear("EXCEL");
        var cancelled = probes.CancelProcess("EXCEL");

        Assert.Single(cancelled);
        Assert.Equal(excelProbe, cancelled[0]);
        Assert.False(guard.IsSuppressed("EXCEL", T + 100));
        Assert.False(probes.IsProbeCurrent(excelProbe));
        Assert.False(probes.HasMultiWorkbookClose(hwndA, 700, T, excelEpoch, T + 100));

        // Word suppression and Word's in-flight probe are completely unaffected.
        Assert.True(guard.IsSuppressed("WINWORD", T + 100));
        Assert.True(probes.IsProbeCurrent(wordProbe));
    }

    [Fact]
    public void Retained_handle_single_window_followup_triggers_on_abnormal_exit_but_not_clean_exit()
    {
        var guard = new OfficeCrashGuard();
        var probes = new OfficeCrashProbeTracker();

        // Single-workbook destroy where process is still running at destroy time (e.g. WER teardown):
        // follow-up probe runs with expectedAlive == false.
        var (cleanProbe, _) = probes.StartProbe("EXCEL", pid: 800, expectedAlive: false);
        Assert.True(probes.IsProbeCurrent(cleanProbe));
        Assert.False(guard.NoteProcessExit("EXCEL", 800, ProcessExitKind.CleanExit, cleanProbe.ExpectedAlive, T + 500));
        probes.FinishProbe(cleanProbe);
        Assert.False(guard.IsSuppressed("EXCEL", T + 500));

        // Single-workbook destroy where retained handle reads AbnormalExit (0xC0000005) at +500ms:
        var (crashProbe, _) = probes.StartProbe("EXCEL", pid: 801, expectedAlive: false);
        Assert.True(probes.IsProbeCurrent(crashProbe));
        Assert.True(guard.NoteProcessExit("EXCEL", 801, ProcessExitKind.AbnormalExit, crashProbe.ExpectedAlive, T + 1_500));
        probes.CancelPid(801);
        Assert.False(probes.IsProbeCurrent(crashProbe));
        Assert.True(guard.IsSuppressed("EXCEL", T + 1_500));
    }

    [Fact]
    public void Unintentional_second_tab_destroy_preserves_expected_alive_and_stale_hwnd_marker_clears_on_reclose()
    {
        var probes = new OfficeCrashProbeTracker();
        var hwndA = new IntPtr(0x3001);

        // First tab closed while second tab was open -> probe expecting alive.
        var (probe1, _) = probes.StartProbe("EXCEL", pid: 900, expectedAlive: true);
        Assert.True(probes.HasActiveExpectedAlive(900));

        // Second tab destroys unintentionally (wasClosing=false, so CancelPid was NOT called):
        // HasActiveExpectedAlive stays true so the crash cannot be downgraded to expectedAlive=false.
        var effectiveExpectedAlive = false || probes.HasActiveExpectedAlive(900);
        Assert.True(effectiveExpectedAlive);
        var (probe2, superseded) = probes.StartProbe("EXCEL", pid: 900, effectiveExpectedAlive);
        Assert.Equal(probe1, superseded);
        Assert.False(probes.IsProbeCurrent(probe1));
        Assert.True(probes.IsProbeCurrent(probe2));
        Assert.True(probe2.ExpectedAlive);

        // Cancelled Save prompt followed by fresh close of hwndA clears stale multi-workbook marker.
        var epoch = probes.NoteMultiWorkbookClose(901, hwndA, T);
        probes.ClearMultiWorkbookClose(hwndA);
        Assert.False(probes.HasMultiWorkbookClose(hwndA, 901, T, epoch, T + 100));
        Assert.False(probes.ConsumeMultiWorkbookClose(hwndA, 901, T + 100));

        // Shutdown CancelAll invalidates every remaining probe.
        var allCancelled = probes.CancelAll();
        Assert.Single(allCancelled);
        Assert.Equal(probe2, allCancelled[0]);
        Assert.False(probes.IsProbeCurrent(probe2));
    }

    [Fact]
    public void Native_ViewManager_and_ViewWindow_wire_process_exit_detection_and_scoped_clears()
    {
        var native = SourceText.Read("Native.cs");
        var openWatch = SourceText.Body(native, "public static ProcessExitWatch? OpenProcessExitWatch(uint pid, long expectedStartTime)");
        var gate = openWatch.IndexOf("HandsOff.PidOrUnknown(pid)", StringComparison.Ordinal);
        var open = openWatch.IndexOf("OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid)", StringComparison.Ordinal);
        Assert.True(gate > 0 && gate < open, "OpenProcessExitWatch must gate OpenProcess with HandsOff.PidOrUnknown");
        Assert.DoesNotContain("PROCESS_ALL_ACCESS", openWatch);
        Assert.Contains("GetProcessTimes(h, out var created,", openWatch);
        Assert.Contains("created != expectedStartTime", openWatch);
        Assert.Contains("CloseHandle(h);", openWatch);

        var handleStatus = SourceText.Body(native, "public static ProcessExitKind GetProcessExitStatus(IntPtr handle)");
        Assert.Contains("GetExitCodeProcess(handle, out var code)", handleStatus);
        Assert.Contains("STILL_ACTIVE", handleStatus);

        var watchDispose = SourceText.Body(native, "public void Dispose()");
        Assert.Contains("Interlocked.Exchange(ref _handle, IntPtr.Zero)", watchDispose);
        Assert.Contains("CloseProcessHandle(h)", watchDispose);

        var vm = SourceText.Read("ViewManager.cs");
        Assert.Contains("OfficeDocs.MultiWorkbookClosing += OnOfficeMultiWorkbookClose;", vm);

        var onMulti = SourceText.Body(vm, "void OnOfficeMultiWorkbookClose(uint pid, IntPtr hwnd)");
        RestoreListedTests.InOrder(onMulti,
            "_officeProbes.NoteMultiWorkbookClose(pid, hwnd, at)",
            "_officeProbes.HasMultiWorkbookClose(hwnd, pid, at, epoch, Environment.TickCount64)",
            "CheckOfficeCrash(\"EXCEL\", pid, SavedStartForPid(pid), expectedAlive: true);");

        var hasOther = SourceText.Body(vm, "bool HasOtherAttachedSamePid(uint pid, IntPtr excludeHwnd)");
        Assert.Contains("ParkClosing: false", hasOther);
        Assert.Contains("!_closing.ContainsKey(w.Hwnd)", hasOther);

        var probe = SourceText.Body(vm, "static (ProcessExitKind Exit, Native.ProcessExitWatch? Watch) ProbeOfficeProcessExit(");
        RestoreListedTests.InOrder(probe,
            "if (existingWatch != null)",
            "existingWatch.Probe()",
            "HandsOff.LookPid(pid, pid, 0)",
            "if (seen == ZSeen.Fine)",
            "Native.OpenProcessExitWatch(pid, savedStart)");

        var forget = SourceText.Body(vm, "void ForgetWindow(Workspace ws, WindowTab tab, bool destroyed = false)");
        RestoreListedTests.InOrder(forget,
            "var hadOtherAttachedSamePid = HasOtherAttachedSamePid(tab.Saved.Pid, tab.Hwnd);",
            "if (destroyed)",
            "CheckOfficeCrashForTab(tab, wasClosing, hadOtherAttachedSamePid, now);");

        var checkForTab = SourceText.Body(vm, "void CheckOfficeCrashForTab(WindowTab tab, bool wasClosing, bool hadOtherAttachedSamePid, long now)");
        RestoreListedTests.InOrder(checkForTab,
            "var excelHadMultipleWorkbooks = isExcel && _officeProbes.ConsumeMultiWorkbookClose(tab.Hwnd, pid, now);",
            "var expectedAlive = hadOtherAttachedSamePid || excelHadMultipleWorkbooks;",
            "if (wasClosing && !expectedAlive)",
            "CancelOfficeCrashProbeForPid(pid);",
            "CheckOfficeCrash(proc, pid, tab.Saved.ProcessStart, expectedAlive);");

        Assert.Contains("CheckOfficeCrashForTab(hidden.Tab, wasClosing: true, hadOther, Environment.TickCount64);", vm);

        var checkCrash = SourceText.Body(vm, "void CheckOfficeCrash(string? process, uint pid, long savedStart, bool expectedAlive)");
        RestoreListedTests.InOrder(checkCrash,
            "var active = _officeProbes.ActiveProbe(pid);",
            "ProbeOfficeProcessExit(pid, savedStart, existingWatch);",
            "if (HandleOfficeProcessExit(process, pid, exit, effectiveExpectedAlive))",
            "if (ownsWatch) watch!.Dispose();",
            "CancelOfficeCrashProbeForPid(pid);",
            "if (exit != ProcessExitKind.StillRunning)",
            "var (token, superseded) = _officeProbes.StartProbe(process, pid, effectiveExpectedAlive);",
            "DisposeOfficeWatch(superseded);",
            "FollowUpOfficeCrashAsync(token, savedStart, watch);");

        var handleExit = SourceText.Body(vm, "bool HandleOfficeProcessExit(string? process, uint pid, ProcessExitKind exit, bool expectedAlive)");
        RestoreListedTests.InOrder(handleExit,
            "if (!_officeCrash.NoteProcessExit(process, pid, exit, expectedAlive, now)) return false;",
            "office crash detected",
            "_cross.ClearClaim();",
            "_born.Remove(h);");

        var followUp = SourceText.Body(vm, "async Task FollowUpOfficeCrashAsync(OfficeProbeToken token, long savedStart, Native.ProcessExitWatch? watch)");
        Assert.Contains("new[] { 500, 1000 }", followUp);
        Assert.Contains("if (Quitting || !_officeProbes.IsProbeCurrent(token)) return;", followUp);
        Assert.Contains("ProbeOfficeProcessExit(token.Pid, savedStart, watch)", followUp);
        Assert.Contains("CancelOfficeCrashProbeForPid(token.Pid);", followUp);
        Assert.Contains("watch?.Dispose();", followUp);
        Assert.Contains("_officeProbes.FinishProbe(token);", followUp);

        var clearSuppress = SourceText.Body(vm, "void ClearOfficeCrashSuppression(string officeProcess)");
        RestoreListedTests.InOrder(clearSuppress,
            "_officeCrash.Clear(officeProcess);",
            "_officeProbes.CancelProcess(officeProcess)",
            "DisposeOfficeWatch(token);");

        var releaseAll = SourceText.Body(vm, "public void ReleaseAll(string why)");
        Assert.Contains("DisposeAllOfficeCrashProbes();", releaseAll);

        var clearForClose = SourceText.Body(vm, "void ClearCrossClaimForClose(WindowTab w)");
        Assert.Contains("_officeProbes.ClearMultiWorkbookClose(w.Hwnd);", clearForClose);
        Assert.Contains("ReferenceEquals(_cross.View, closingView)", clearForClose);
        Assert.Contains("ReferenceEquals(_crossOpener, w)", clearForClose);
        Assert.Contains("_cross.ClearClaim();", clearForClose);

        var nw = SourceText.Read("ViewManager.NewWindows.cs");
        Assert.Contains("not joined: Office crash recovery in progress", nw);
        Assert.Contains("_officeCrash.IsSuppressed(", SourceText.Body(nw, "void NoteCreated(IntPtr hwnd)"));
        Assert.Contains("_officeCrash.IsSuppressed(", SourceText.Body(nw, "void NoteShownByOther(IntPtr hwnd)"));
        Assert.Contains("_officeCrash.IsSuppressed(", SourceText.Body(nw, "void NoteShown(IntPtr hwnd)"));
        Assert.Contains("!_officeCrash.IsSuppressed(proc, now)", SourceText.Body(nw, "void NoteForeground(IntPtr hwnd)"));
        var joinLater = SourceText.Body(nw, "async void JoinLater(IntPtr hwnd)");
        Assert.Contains("_officeCrash.IsSuppressed(", joinLater);
        Assert.Contains("StillThere(hwnd, ExeNameCache.MaxAgeMs) ? Native.GetProcessName(hwnd)", joinLater);
        Assert.Contains("_officeCrash.IsSuppressed(", SourceText.Body(nw, "async Task JoinCross(IntPtr hwnd, Born b)"));

        var noteWeb = SourceText.Body(nw, "internal void NoteWebLaunch(Workspace view, TabBase tab, bool officeLaunch, string? officeProcess = null)");
        Assert.Contains("if (officeProcess != null)", noteWeb);
        Assert.Contains("ClearOfficeCrashSuppression(officeProcess);", noteWeb);
        Assert.DoesNotContain("_officeCrash.ClearAll()", noteWeb);

        var vw = SourceText.Read("ViewWindow.xaml.cs");
        var launchProto = SourceText.Body(vw, "void LaunchOfficeProtocol(string uri, WebTab tab)");
        Assert.Contains("_views.NoteWebLaunch(ws, tab, officeLaunch: true, officeProcess: OfficeCrashRule.ProcessForProtocolUri(uri));", launchProto);
        var noteWebVw = SourceText.Body(vw, "void NoteWebLaunch(WebTab tab, bool officeLaunch)");
        Assert.DoesNotContain("officeProcess", noteWebVw);
    }
}
