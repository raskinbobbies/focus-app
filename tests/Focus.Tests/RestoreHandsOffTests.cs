using System.Text.RegularExpressions;
using FocusApp;
using Xunit;
using static Focus.Tests.RestoreRulesTests;

namespace Focus.Tests;

/// Decision 18 in restore's scans: a window whose app is listed or unnamed, that has gone, or whose handle is another
/// process's now, is asked nothing past its pid before its check, and every later call that opens its process or
/// asks it more is checked again. Start's rule 11 (Started.Fresh) stays as it was. The window calls themselves
/// are in RestoreRulesTests.AWindowIsAskedOneThingAtATimeUntilOneLeavesItOut.
public class RestoreHandsOffTests
{
    static RestoreScan New(Ask ask) => new(ask, Quit, SelfStart);
    static readonly HashSet<IntPtr> None = new();

    [Theory]
    [InlineData("fine")] [InlineData("listed")] [InlineData("unnamed")] [InlineData("reused")] [InlineData("gone")]
    public void AProcessStartIsReadOnlyStraightAfterACheck(string why)
    {
        foreach (var pass in new[] { AppMatch.Same, AppMatch.Title })
        {
            var ask = new Ask();
            var w = ask.Add(1);
            var (scan, tab) = (New(ask), Tab(1, 10));
            var list = scan.Candidates(ask.W.Keys.ToList(), [tab]);
            Assert.Single(list);
            switch (why)
            {
                case "listed": ask.Now[10] = ZSeen.Listed; break;
                case "unnamed": ask.Now[10] = ZSeen.Unknown; break;
                case "reused": w.Pid = 11; break;
                case "gone": ask.W.Remove(1); break;
            }
            ask.Asked.Clear();
            Assert.Equal(why == "fine" ? 1 : null, (int?)scan.Pick(tab, pass, list, None, () => 1)?.Hwnd);
            var i = ask.Asked.IndexOf("start 1");
            Assert.Equal(why == "fine", i >= 0);
            if (i >= 0) Assert.Equal(["pid 1", "seen2 10"], ask.Asked[(i - 2)..i]);
        }
    }

    [Fact]
    public void AnUnnamedWindowBlocksATitleMatchButNotTheSameWindow()
    {
        var ask = new Ask();
        ask.Add(1);
        ask.Add(3).Class = "Other"; // not even a candidate: it could still be the right one
        ask.First[30] = ZSeen.Unknown;
        Assert.Null(Pick(ask, AppMatch.Title, 1, Tab()));
        Assert.Equal(1, Pick(ask, AppMatch.Same, 0, Tab(1, 10)));
        Assert.Equal(["pid 3", "skip 30 3", "seen1 30"], ask.Asked.Where(a => a.EndsWith(" 3") || a.EndsWith(" 30")).Distinct());
        ask.First[30] = ZSeen.Unknown; // and it stops the title pass first: no title check (it can read the exe file), no count
        var asked = new List<string>();
        var tab = Tab() with { ByTitle = () => { asked.Add("byTitle"); return true; } };
        var scan = New(ask);
        var list = scan.Candidates(ask.W.Keys.ToList(), [tab]);
        ask.Asked.Clear();
        Assert.Null(scan.Pick(tab, AppMatch.Title, list, None, () => { asked.Add("count"); return 1; }));
        Assert.Empty(asked);
        Assert.Empty(ask.Asked);
        ask.First[30] = ZSeen.Listed; // a listed one doesn't block: no tab that could be its is matched (CanMatch)
        Assert.Equal(1, Pick(ask, AppMatch.Title, 1, Tab()));
    }

    [Theory]
    [InlineData(ZSeen.Listed, 2)] [InlineData(ZSeen.Unknown, null)]
    public void ATitleMatchIsDroppedIfAWindowLosesItsNameMeanwhile(ZSeen now, int? picks)
    {
        var ask = new Ask();
        ask.Add(1);
        ask.Add(2);
        var (scan, tab) = (New(ask), Tab());
        var list = scan.Candidates(ask.W.Keys.ToList(), [tab]);
        ask.Now[10] = now; // window 1's process, checked again before its start is read
        Assert.Equal(picks, (int?)scan.Pick(tab, AppMatch.Title, list, None, () => 2)?.Hwnd);
    }

    // R1 (rule 11): poll N, the app's first window (a splash) is a candidate while another new window is unnamed.
    // It closes before poll N+1. It was still seen first, so Start takes none rather than the second.
    [Fact]
    public void AWindowSeenWhileAnUnnamedOneBlocksStillHoldsStartUp()
    {
        var ask = new Ask();
        ask.Add(1).Made = 100;
        ask.Add(3).Class = "Other";
        ask.First[30] = ZSeen.Unknown;
        var started = new Started(new HashSet<IntPtr>(), 10);
        Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), started));
        Assert.Contains(((IntPtr)1, 10u), started.Fresh);
        ask.W.Remove(1); // closed: its time is forgotten
        ask.First.Remove(30);
        ask.Add(2).Made = 200;
        for (var poll = 0; poll < 3; poll++)
        {
            Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), started));
            Assert.Equal(0, started.First);
        }
    }

    // R2: only a window unnamed in this scan blocks; once it has its name, rule 11 decides as usual.
    [Fact]
    public void AnUnnamedNewWindowBlocksOnlyTheScanItIsUnnamedIn()
    {
        var ask = new Ask();
        ask.Add(2).Made = 200;
        ask.Add(3).Made = 100;
        ask.First[30] = ZSeen.Unknown;
        var started = new Started(new HashSet<IntPtr>(), 30);
        Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), started));
        Assert.Equal(0, started.First);
        ask.First.Remove(30);
        Assert.Equal(3, Pick(ask, AppMatch.NewWindow, 0, Tab(), started)); // named now, and made first
        ask.First[30] = ZSeen.Unknown; // one open before Start can't be the new one, named or not
        Assert.Equal(2, Pick(ask, AppMatch.NewWindow, 0, Tab(), new Started(new HashSet<IntPtr> { 3 }, 20)));
    }

    [Theory]
    [InlineData("fine", "own,pid 1,seen2 10,refused,pid 1,seen2 10", true)]
    [InlineData("own", "own", false)]
    [InlineData("listed", "own,pid 1,seen2 10", false)]
    [InlineData("unnamed", "own,pid 1,seen2 10", false)]
    [InlineData("gone", "own,pid 1", false)]
    [InlineData("reused", "own,pid 1,seen2 11", false)]
    [InlineData("refused", "own,pid 1,seen2 10,refused", false)]
    [InlineData("listed meanwhile", "own,pid 1,seen2 10,refused,pid 1,seen2 10", false)]
    public void AdoptChecksBeforeAndAfterRefusalFor(string why, string calls, bool may)
    {
        var ask = new Ask();
        var w = ask.Add(1);
        switch (why)
        {
            case "listed": ask.Now[10] = ZSeen.Listed; break;
            case "unnamed": ask.Now[10] = ZSeen.Unknown; break;
            case "gone": w.Pid = 0; break;
            case "reused": w.Pid = 11; break;
        }
        Assert.Equal(may, New(ask).MayAdopt(new AppCandidate(1, "Doc - App", 10, Exe, "C"),
            () => { ask.Asked.Add("own"); return why == "own"; },
            _ =>
            {
                ask.Asked.Add("refused");
                if (why == "listed meanwhile") ask.Now[10] = ZSeen.Listed;
                return why == "refused";
            }));
        Assert.Equal(calls.Split(','), ask.Asked);
    }

    [Fact]
    public void AdoptAsksTheWindowNothingBeforeItsCheck()
    {
        var adopt = RestoreListedTests.Body(RestoreListedTests.Read("ViewManager.RestoreApps.cs"), "bool Adopt(");
        var check = adopt.IndexOf("scan.MayAdopt(", StringComparison.Ordinal);
        Assert.True(check > 0);
        Assert.DoesNotContain("Native.", adopt[..check]);
        Assert.DoesNotContain("IsWindow(", adopt);
        Assert.Single(Regex.Matches(adopt, @"RefusalFor\("));
        RestoreListedTests.InOrder(adopt, "scan.MayAdopt(", "RefusalFor(", "Attach(hwnd");
    }

    // ── The scan's names (R4) ──

    static readonly Dictionary<uint, string> Snap = new() { [10] = "app.exe", [20] = "MapleStory.exe" };

    [Fact]
    public void TheScansProcessListIsTakenOnceAfterItsWindowList()
    {
        var log = new List<string>();
        var ask = new Ask
        {
            Names = new(() => new HandsOffList(["MapleStory.exe"]), () => { log.Add("snapshot"); return Snap; }, _ => ZSeen.Fine),
        };
        ask.Add(1);
        ask.Add(2);
        IEnumerable<IntPtr> Windows()
        {
            log.Add("windows");
            foreach (var h in ask.W.Keys.ToList()) yield return h;
        }
        var list = New(ask).Candidates(Windows(), [Tab()]);
        Assert.Equal([1], list.Select(c => (int)c.Hwnd));
        Assert.Equal(["windows", "snapshot"], log);
        Assert.Equal(["pid 2", "skip 20 2", "seen1 20"], ask.Asked.Where(a => a.EndsWith(" 2") || a.Contains(" 20")));
    }

    [Fact]
    public void AnEmptyListNeedsNoProcessList()
    {
        var names = new ScanNames(() => new HandsOffList([]), () => throw new InvalidOperationException(), _ => ZSeen.Fine);
        Assert.Equal(ZSeen.Fine, names.SeenFirst(30));
        Assert.Equal(ZSeen.Fine, names.SeenNow(30));
    }

    [Theory]
    [InlineData(10u, ZSeen.Fine, ZSeen.Fine)]
    [InlineData(10u, ZSeen.Listed, ZSeen.Listed)] // listed by the shared list only
    [InlineData(10u, ZSeen.Unknown, ZSeen.Unknown)]
    [InlineData(20u, ZSeen.Fine, ZSeen.Listed)] // by the scan's only
    [InlineData(30u, ZSeen.Fine, ZSeen.Unknown)] // not in the scan's
    public void ALaterCheckNeedsBothListsToPass(uint pid, ZSeen cache, ZSeen seen)
    {
        var names = new ScanNames(() => new HandsOffList(["MapleStory.exe"]), () => Snap, _ => cache);
        Assert.Equal(seen, names.SeenNow(pid));
    }

    [Fact]
    public void AListEntryAddedMidScanCountsAtTheNextCheck()
    {
        var list = new HandsOffList(["Other.exe"]);
        var ask = new Ask { Names = new(() => list, () => Snap, _ => ZSeen.Fine) };
        ask.Add(1);
        ask.After = a => { if (a == "cloaked 1") list = new HandsOffList(["app.exe"]); };
        Assert.Empty(New(ask).Candidates(ask.W.Keys.ToList(), [Tab()]));
        Assert.Equal("seen2 10", ask.Asked[^1]); // its exe wasn't read
    }

    // ── L1: a new window a greyed tab may wait for ──

    [Theory]
    [InlineData("waits", true, "handsOff,class")]
    [InlineData("other class", false, "handsOff,class")]
    [InlineData("listed or unnamed window", true, "handsOff")] // left alone, and not asked its class
    [InlineData("listed tab", false, "")] // never matched, so never waited for
    [InlineData("not watching", false, "")]
    [InlineData("other app", false, "")]
    [InlineData("opening", true, "")]
    public void RestoreWantsAsksTheClassOnlyAfterTheCheck(string why, bool wants, string calls)
    {
        var log = new List<string>();
        (string, string?, bool, bool) tab = ("app", why == "other class" ? "D" : "C", why == "opening", why == "listed tab");
        var got = RestoreWait.Wants([tab, ("app", null, false, false)], why == "other app" ? "other" : "app",
            watching: why is not ("not watching" or "opening"),
            () => { log.Add("handsOff"); return why == "listed or unnamed window"; },
            () => { log.Add("class"); return "C"; });
        Assert.Equal((wants, calls), (got, string.Join(",", log)));
    }

    // The rules above are tested as parts; this pins how ViewManager wires them to the live list and both caches.
    [Fact]
    public void TheRealScanAndRestoreWantsUseTheLiveChecks()
    {
        var ra = RestoreListedTests.Read("ViewManager.RestoreApps.cs");
        Assert.Matches(@"new\(\(\) => Settings\.Current\.HandsOffApps, HandsOff\.Snapshot,\s*pid => HandsOff\.LookPid\(pid, heldPid: 0, maxAgeMs: ExeNameCache\.MaxAgeMs\)\)", ra);
        Assert.Contains("public ZSeen? SeenFirst(uint pid) => _names.SeenFirst(pid);", ra);
        Assert.Contains("public ZSeen? SeenNow(uint pid) => _names.SeenNow(pid);", ra);
        Assert.Contains("() => HandsOff.WindowOrUnknown(hwnd)", RestoreListedTests.Read("ViewManager.NewWindows.cs"));
    }

    [Fact]
    public void RestoreWantsCallersDontReadTheClassFirst()
    {
        foreach (var f in new[] { "ViewManager.SortRules.cs", "ViewManager.NewWindows.cs" })
            Assert.DoesNotMatch(@"RestoreWants\((?!IntPtr)[^;]*GetClass", RestoreListedTests.Read(f));
    }
}
