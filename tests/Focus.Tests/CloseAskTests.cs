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
        internal static Func<IntPtr, Task<bool>> ExcelClose = _ => Task.FromResult(false);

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
            h => Called($"excel {h}", () => ExcelClose(h)));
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
            CloseAsk.ExcelClose = _ => Task.FromResult(false);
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
            CloseAsk.ExcelClose = _ => Task.FromResult(true);
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1", Log);
        }

        [Fact]
        public void ExcelTabFallsBackToWmCloseWhenSingleWorkbookCloseReturnsFalse()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = _ => Task.FromResult(false);
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1,post 1", Log);
        }

        [Fact]
        public void ExcelTabFallsBackToWmCloseWhenSingleWorkbookCloseFaults()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = _ => Task.FromException<bool>(new InvalidOperationException("com error"));
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1,post 1", Log);
        }

        [Fact]
        public void ExcelTabFallsBackToWmCloseWhenSingleWorkbookCloseThrowsSynchronously()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = _ => throw new InvalidOperationException("sync error");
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
            CloseAsk.ExcelClose = _ => Task.FromResult(true);
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,post 1", Log);
        }

        [Fact]
        public void RefusedExcelTabNeverInvokesExcelCloseOrWmClose()
        {
            _tab.Process = "EXCEL";
            _tab.Given = true;
            CloseAsk.ExcelClose = _ => Task.FromResult(true);
            Refused(GivenBack, "given back?");
        }

        [Fact]
        public void CheckOnExcelTabNeverInvokesExcelCloseOrWmClose()
        {
            _tab.Process = "EXCEL";
            CloseAsk.ExcelClose = _ => Task.FromResult(true);
            Assert.Equal(Ready, CloseAsk.Check(_tab, InView));
            Assert.Equal(Checks, Log);
        }

        [Fact]
        public async Task AsyncExcelCloseDoesNotPostWhenHandled()
        {
            _tab.Process = "EXCEL";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CloseAsk.ExcelClose = _ => tcs.Task;
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1", Log);
            tcs.SetResult(true);
            await Task.Delay(50);
            Assert.Equal(Checks + ",mark,excel 1", Log);
        }

        [Fact]
        public async Task AsyncExcelCloseFallsBackToWmCloseAfterRecheckWhenUnhandled()
        {
            _tab.Process = "EXCEL";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CloseAsk.ExcelClose = _ => tcs.Task;
            Assert.Equal(Asked, Run());
            Assert.Equal(Checks + ",mark,excel 1", Log);

            // Wait for the fallback Post to happen after tcs returns false.
            tcs.SetResult(false);
            var deadline = Environment.TickCount64 + 2000;
            while (!CloseAsk.Log.Contains("post 1") && Environment.TickCount64 < deadline)
                await Task.Delay(10);
            Assert.Equal(Checks + ",mark,excel 1," + Checks + ",post 1", Log);
        }

        [Fact]
        public async Task AsyncExcelCloseSkipsFallbackWmCloseIfTabWasGivenBackMeanwhile()
        {
            _tab.Process = "EXCEL";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CloseAsk.ExcelClose = _ => tcs.Task;
            Assert.Equal(Asked, Run());
            _tab.Given = true;
            tcs.SetResult(false);
            var deadline = Environment.TickCount64 + 2000;
            while (CloseAsk.Log.Count == Checks.Split(',').Length + 2 && Environment.TickCount64 < deadline)
                await Task.Delay(10);
            await Task.Delay(30);
            Assert.Equal(Checks + ",mark,excel 1,given back?", Log);
        }
    }
}
