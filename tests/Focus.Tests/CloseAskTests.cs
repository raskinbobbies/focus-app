using Xunit;
using static FocusApp.CloseEnd;

// Just enough stand-ins to compile the app's CloseAsk.cs, with a fake reader and sender. The real ones
// (CloseAsk.Calls.cs) are never compiled here: a second Calls or WM_CLOSE wouldn't build, so renaming the fake Calls alone
// still can't bring them in. So this can't read or post to a real window.
namespace FocusApp
{
    sealed class FakeSaved
    {
        public uint Pid = 50;
        public long ProcessStart = 7, Host = 2;
    }

    sealed class WindowTab
    {
        public IntPtr Hwnd = 1;
        public string Process = "";
        public FakeSaved Saved = new();
        public bool Given, Released; // Released alone never counts: the real GivenBack covers it, and more
        public bool GivenBack => CloseAsk.Called("given back?", () => Given);
    }

    static partial class CloseAsk
    {
        const uint WM_CLOSE = 0; // a guard only: CloseAsk.Calls.cs defines its own, so the two can't build together
        internal static readonly List<string> Log = [];
        internal static (string Call, Action Act)? During;
        internal static Func<IntPtr, Func<bool>, Task<bool>> ExcelClose = (_, _) => Task.FromResult(false);

        internal static T Called<T>(string call, Func<T> answer)
        {
            Log.Add(call);
            if (During is { } d && d.Call == call) d.Act();
            return answer();
        }

        // Every window has the same pid and start time, as two windows of one app do: only the log shows a wrong handle.
        static readonly CloseCalls Calls = new(h => Called($"pid {h}", () => 50u),
            (pid, held, age) => Called($"name {pid} {held} {age}", () => ZSeen.Fine),
            pid => Called($"start {pid}", () => 7L), h => Log.Add($"post {h}"),
            (h, mayClose) => Called($"excel {h}", () => ExcelClose(h, mayClose)));
    }
}

namespace Focus.Tests
{
    using FocusApp;

    /// The app's real CloseAsk.cs and CloseRule. WindowTab and the calls are fakes, so this doesn't prove the real ones.
    public class CloseAskTests
    {
        const string Checks = "given back?,in view?,pid 1,name 50 50 0,pid 1,start 50,name 50 50 0,pid 1,given back?,in view?";
        readonly WindowTab _tab = new();
        bool _inView = true;

        public CloseAskTests() // xunit runs a class's tests one at a time, so they can share the log
        {
            CloseAsk.Log.Clear();
            CloseAsk.During = null;
            CloseAsk.ExcelClose = (_, _) => Task.FromResult(false);
        }

        static string Log => string.Join(",", CloseAsk.Log);

        bool InView() => CloseAsk.Called("in view?", () => _inView);
        CloseEnd Run() => CloseAsk.Run(_tab, InView, () => CloseAsk.Log.Add("mark"));

        /// Runs it, then checks it only: both must refuse at the same read, with no mark or post.
        void Refused(CloseEnd end, string reads)
        {
            foreach (var close in new[] { Run, () => CloseAsk.Check(_tab, InView) })
            {
                CloseAsk.Log.Clear();
                Assert.Equal(end, close());
                Assert.Equal(reads, Log);
            }
        }

        [Fact]
        public void ItChecksThenMarksThenAsksTheTabsOwnWindow()
        {
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,post 1", Log);
        }

        [Fact]
        public void WithNoMarkAsForParkItStillAsks()
        {
            Assert.Equal(Asked, CloseAsk.Run(_tab, InView));
            Assert.Equal(Checks + ",post 1", Log);
        }

        [Fact]
        public void CheckNeverMarksOrAsks()
        {
            Assert.Equal(Ready, CloseAsk.Check(_tab, InView));
            Assert.Equal(Checks, Log);
        }

        [Fact]
        public void EveryReadUsesTheTabsOwnHandleAndSavedPid()
        {
            (_tab.Hwnd, _tab.Saved.Pid) = (9, 60);
            Refused(OtherPid, "given back?,in view?,pid 9");
        }

        [Fact]
        public void ItComparesTheSavedStartTime()
        {
            _tab.Saved.ProcessStart = 8;
            Refused(OtherStart, "given back?,in view?,pid 1,name 50 50 0,pid 1,start 50");
        }

        [Fact]
        public void ItReadsTheTabsOwnGivenBackNotReleased()
        {
            _tab.Given = true;
            Refused(GivenBack, "given back?");
        }

        [Fact]
        public void GivenBackIsReadAgainAtTheEnd()
        {
            CloseAsk.During = ("start 50", () => _tab.Given = true);
            Assert.Equal(GivenBack, Run());
            Assert.Equal(Checks[..Checks.LastIndexOf(",in view?")], Log);
        }

        [Fact]
        public void ATabNotInItsViewIsRefused()
        {
            _inView = false;
            Refused(NotInView, "given back?,in view?");
        }

        [Theory]
        [InlineData("EXCEL")]
        [InlineData("excel")]
        public void ExcelTabTriesSingleWorkbookCloseFirstAndSkipsWmCloseWhenHandled(string process)
        {
            _tab.Process = process;
            CloseAsk.ExcelClose = (_, _) => Task.FromResult(true);
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1", Log);
        }

        [Fact]
        public void ExcelTabFallsBackToWmCloseWhenSingleWorkbookCloseReturnsFalse()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = (_, _) => Task.FromResult(false);
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1,post 1", Log);
        }

        [Fact]
        public void ExcelTabFallsBackToWmCloseWhenSingleWorkbookCloseFaults()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = (_, _) => Task.FromException<bool>(new InvalidOperationException("com error"));
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1,post 1", Log);
        }

        [Fact]
        public void ExcelTabFallsBackToWmCloseWhenSingleWorkbookCloseThrowsSynchronously()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = (_, _) => throw new InvalidOperationException("sync error");
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1,post 1", Log);
        }

        [Theory]
        [InlineData("notepad")]
        [InlineData("WINWORD")]
        [InlineData("")]
        public void NonExcelTabNeverInvokesExcelCloseAndUsesWmClose(string process)
        {
            _tab.Process = process;
            CloseAsk.ExcelClose = (_, _) => Task.FromResult(true);
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,post 1", Log);
        }

        [Fact]
        public void RefusedExcelTabNeverInvokesExcelCloseOrWmClose()
        {
            _tab.Process = "EXCEL";
            _tab.Given = true;
            CloseAsk.ExcelClose = (_, _) => Task.FromResult(true);
            Refused(GivenBack, "given back?");
        }

        [Fact]
        public void CheckOnExcelTabNeverInvokesExcelCloseOrWmClose()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = (_, _) => Task.FromResult(true);
            Assert.Equal(Ready, CloseAsk.Check(_tab, InView));
            Assert.Equal(Checks, Log);
        }

        [Fact]
        public async Task AsyncExcelCloseDoesNotPostWhenHandled()
        {
            _tab.Process = "EXCEL";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CloseAsk.ExcelClose = (_, _) => tcs.Task;
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1", Log);
            tcs.SetResult(true);
            await Task.Delay(50);
            Assert.Equal(Checks + ",mark,excel 1", Log);
        }

        [Fact]
        public async Task AsyncExcelCloseFallsBackToWmCloseAfterRecheckAndRefreshesMarkWhenUnhandled()
        {
            _tab.Process = "EXCEL";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CloseAsk.ExcelClose = (_, _) => tcs.Task;
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1", Log);

            // Wait for the fallback Post to happen after tcs returns false; mark is refreshed before Post.
            tcs.SetResult(false);
            var deadline = Environment.TickCount64 + 2000;
            while (!CloseAsk.Log.Contains("post 1") && Environment.TickCount64 < deadline)
                await Task.Delay(10);
            Assert.Equal(Checks + ",mark,excel 1," + Checks + ",mark,post 1", Log);
        }

        [Fact]
        public async Task AsyncExcelCloseSkipsFallbackWmCloseIfTabWasGivenBackMeanwhile()
        {
            _tab.Process = "EXCEL";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CloseAsk.ExcelClose = (_, _) => tcs.Task;
            Assert.Equal(Asked, Run());
            _tab.Given = true;
            tcs.SetResult(false);
            var deadline = Environment.TickCount64 + 2000;
            while (CloseAsk.Log.Count == Checks.Split(',').Length + 2 && Environment.TickCount64 < deadline)
                await Task.Delay(10);
            await Task.Delay(30);
            Assert.Equal(Checks + ",mark,excel 1,given back?", Log);
        }

        [Fact]
        public void ExcelCloseReceivesMayStillCloseCallbackThatRevalidatesState()
        {
            _tab.Process = "EXCEL";
            Func<bool>? captured = null;
            CloseAsk.ExcelClose = (_, mayClose) => { captured = mayClose; return Task.FromResult(true); };
            Assert.Equal(Asked, Run());
            Assert.NotNull(captured);
            Assert.True(captured!());
            _inView = false;
            Assert.False(captured());
            _inView = true;
            _tab.Given = true;
            Assert.False(captured());
        }

        [Fact]
        public void ExcelCloseClaim_ComClaimsFirst_TimeoutSeesComClaimed()
        {
            var claim = new ExcelCloseClaim();
            Assert.Equal(ExcelCloseClaim.Queued, claim.State);
            Assert.True(claim.TryStart());
            Assert.Equal(ExcelCloseClaim.Running, claim.State);
            Assert.True(claim.TryClaimComClose());
            Assert.Equal(ExcelCloseClaim.ComClaimed, claim.State);
            Assert.True(claim.ComOwned);

            Assert.Equal(ExcelTimeoutOutcome.ComClaimed, claim.TryTimeout());
            Assert.Equal(ExcelCloseClaim.ComClaimed, claim.State);
        }

        [Fact]
        public void ExcelCloseClaim_TimeoutClaimsFirstAfterStart_ReturnsRunningTimeoutAndAbortsComClose()
        {
            var claim = new ExcelCloseClaim();
            Assert.True(claim.TryStart());

            Assert.Equal(ExcelTimeoutOutcome.RunningTimeout, claim.TryTimeout());
            Assert.Equal(ExcelCloseClaim.TimedOut, claim.State);

            // Delayed COM callback must abort without calling Close().
            Assert.False(claim.TryClaimComClose());
            Assert.False(claim.ComOwned);
        }

        [Fact]
        public void ExcelCloseClaim_QueuedTimeoutBeforeStart_ReturnsQueuedTimeoutAndAbortsLateCom()
        {
            var claim = new ExcelCloseClaim();

            // Timeout while queued behind another call (0 -> 3): not hung, no WM_CLOSE fallback.
            Assert.Equal(ExcelTimeoutOutcome.QueuedTimeout, claim.TryTimeout());
            Assert.Equal(ExcelCloseClaim.TimedOut, claim.State);

            // Queued COM callback waking up later aborts before touching Office or calling Close().
            Assert.False(claim.TryStart());
            Assert.False(claim.TryClaimComClose());
            Assert.False(claim.ComOwned);
        }

        [Fact]
        public void ExcelCloseClaim_CannotClaimComCloseWhileStillQueued()
        {
            var claim = new ExcelCloseClaim();
            Assert.False(claim.TryClaimComClose());
            Assert.Equal(ExcelCloseClaim.Queued, claim.State);
        }

        [Fact]
        public async Task ExcelCloseClaim_ConcurrentStartVsTimeoutRaceIsSingleWinner()
        {
            for (var i = 0; i < 200; i++)
            {
                var claim = new ExcelCloseClaim();
                using var go = new ManualResetEventSlim(false);
                var startTask = Task.Run(() => { go.Wait(); return claim.TryStart(); });
                var timeoutTask = Task.Run(() => { go.Wait(); return claim.TryTimeout(); });
                go.Set();
                var started = await startTask;
                var outcome = await timeoutTask;
                if (started)
                    Assert.Equal(ExcelTimeoutOutcome.RunningTimeout, outcome);
                else
                    Assert.Equal(ExcelTimeoutOutcome.QueuedTimeout, outcome);
                Assert.Equal(ExcelCloseClaim.TimedOut, claim.State);
            }
        }

        [Fact]
        public async Task ExcelCloseClaim_ConcurrentComCloseVsTimeoutRaceIsSingleWinner()
        {
            for (var i = 0; i < 200; i++)
            {
                var claim = new ExcelCloseClaim();
                Assert.True(claim.TryStart());
                using var go = new ManualResetEventSlim(false);
                var comTask = Task.Run(() => { go.Wait(); return claim.TryClaimComClose(); });
                var timeoutTask = Task.Run(() => { go.Wait(); return claim.TryTimeout(); });
                go.Set();
                var comWon = await comTask;
                var outcome = await timeoutTask;
                if (comWon)
                {
                    Assert.Equal(ExcelTimeoutOutcome.ComClaimed, outcome);
                    Assert.Equal(ExcelCloseClaim.ComClaimed, claim.State);
                }
                else
                {
                    Assert.Equal(ExcelTimeoutOutcome.RunningTimeout, outcome);
                    Assert.Equal(ExcelCloseClaim.TimedOut, claim.State);
                }
            }
        }

        [Theory]
        [InlineData(false, "Book1.xlsx", true)]
        [InlineData(false, "Budget.xlsm", true)]
        [InlineData(false, null, true)]
        [InlineData(true, "Solver.xlam", false)]
        [InlineData(true, "Book1.xlsx", false)]
        [InlineData(false, "PERSONAL.XLSB", false)]
        [InlineData(false, "personal.xls", false)]
        [InlineData(false, "Personal.xlsm", false)]
        public void IsRealExcelWorkbook_SkipsAddinsAndPersonalMacroWorkbooks(bool isAddin, string? name, bool expected) =>
            Assert.Equal(expected, CloseRule.IsRealExcelWorkbook(isAddin, name));

        [Fact]
        public void OfficeDocs_TryCloseWorkbook_CountsRealWorkbooksAndNeverFallsBackOnTimeoutOrCooldown()
        {
            var code = SourceText.Read("OfficeDocs.cs");
            var asyncBody = SourceText.Body(code, "public static async Task<bool> TryCloseWorkbookAsync(IntPtr hwnd, Func<bool> mayStillClose)");
            Assert.Contains("if (!Hang.MayAsk(pid, Environment.TickCount64))", asyncBody);
            Assert.Contains("Excel on hang cooldown; skipping window-close fallback", asyncBody);
            Assert.Contains("var claim = new ExcelCloseClaim();", asyncBody);
            Assert.Contains("if (!claim.TryStart()) { tcs.TrySetResult(true); return; }", asyncBody);
            Assert.Contains("var outcome = claim.TryTimeout();", asyncBody);
            Assert.Contains("var hung = outcome == ExcelTimeoutOutcome.RunningTimeout;", asyncBody);
            Assert.Contains("return true;", asyncBody);

            var releaseHelper = SourceText.Body(code, "static void ReleaseCom(ref object? o)");
            Assert.Contains("Marshal.ReleaseComObject(", releaseHelper);
            Assert.DoesNotContain("FinalReleaseComObject", releaseHelper);

            var comBody = SourceText.Body(code, "static bool TryCloseWorkbookOnCom(IntPtr hwnd, uint pid, Func<bool> mayStillClose, ExcelCloseClaim claim)");
            var firstCheck = comBody.IndexOf("if (!mayStillClose()) return true;", StringComparison.Ordinal);
            var isWindow = comBody.IndexOf("Native.IsWindow(hwnd)", StringComparison.Ordinal);
            var secondCheck = comBody.LastIndexOf("if (!mayStillClose()) return true;", StringComparison.Ordinal);
            var claimCall = comBody.IndexOf("if (!claim.TryClaimComClose()) return true;", StringComparison.Ordinal);
            var notifyCall = comBody.IndexOf("MultiWorkbookClosing?.Invoke(pid, hwnd);", StringComparison.Ordinal);
            var releaseWorkbooks = comBody.IndexOf("ReleaseCom(ref workbooksObj);", StringComparison.Ordinal);
            var releaseApp = comBody.IndexOf("ReleaseCom(ref appObj);", StringComparison.Ordinal);
            var releaseWin = comBody.IndexOf("ReleaseCom(ref win);", StringComparison.Ordinal);
            var releaseWbBeforeCheck = comBody.IndexOf("ReleaseCom(ref wbObj);", releaseApp, StringComparison.Ordinal);
            var wbCloseCall = comBody.IndexOf("((dynamic)wbObj!).Close();", StringComparison.Ordinal);
            var winCloseCall = comBody.IndexOf("((dynamic)win!).Close();", StringComparison.Ordinal);

            Assert.True(firstCheck > 0 && firstCheck < isWindow, "must revalidate before accessing Office");
            Assert.True(releaseWorkbooks > 0 && releaseWorkbooks < secondCheck,
                "must release workbooksObj before final mayStillClose() and TryClaimComClose()");
            Assert.True(releaseApp > 0 && releaseApp < secondCheck,
                "must release appObj before final mayStillClose() and TryClaimComClose()");
            Assert.True(releaseWin > releaseApp && releaseWin < secondCheck,
                "must release OBJID_NATIVEOM win proxy before final mayStillClose() and TryClaimComClose()");
            Assert.True(releaseWbBeforeCheck > releaseApp && releaseWbBeforeCheck < secondCheck,
                "must release wbObj before final mayStillClose() and TryClaimComClose()");
            Assert.True(secondCheck > firstCheck && secondCheck < claimCall && claimCall < notifyCall && notifyCall < wbCloseCall && wbCloseCall < winCloseCall,
                "must revalidate, atomically claim, notify multi-workbook close, and immediately invoke Close() with no intervening ReleaseCom");
            var betweenClaimAndClose = comBody[claimCall..wbCloseCall];
            Assert.DoesNotContain("ReleaseCom(", betweenClaimAndClose);
            Assert.Contains("app.Workbooks", comBody);
            Assert.Contains("wb.IsAddin", comBody);
            Assert.Contains("CloseRule.IsRealExcelWorkbook(isAddin, name)", comBody);
            Assert.Contains("if (realCount <= 1) return false;", comBody);
            Assert.Contains("wbObj = w.Parent;", comBody);
            Assert.Contains("if (wbObj != null && !ReferenceEquals(wbObj, appObj))", comBody);
            Assert.Contains("wbWindowsObj = wb.Windows;", comBody);
            Assert.Contains("if (wbWindowsCount > 1) closeWindowDirectly = true;", comBody);
            Assert.Contains("inspecting workbook parent failed", comBody);
            Assert.Contains("ReleaseCom(ref itemObj);", comBody);
            Assert.DoesNotContain("FinalRelease", comBody);
            Assert.DoesNotContain("w.Close()", comBody);
            Assert.DoesNotContain("app.Windows", comBody);
            Assert.DoesNotContain(".Visible", comBody);

            var withDocBody = SourceText.Body(code, "static T? WithDoc<T>(IntPtr hwnd, string process, Func<dynamic, T> f)");
            Assert.Contains("ReleaseCom(ref doc);", withDocBody);
            Assert.Contains("ReleaseCom(ref win);", withDocBody);
            Assert.DoesNotContain("FinalRelease", withDocBody);
        }
    }
}
