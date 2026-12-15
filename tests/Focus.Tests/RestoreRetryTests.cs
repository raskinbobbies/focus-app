using System.Text.RegularExpressions;
using FocusApp;
using Xunit;
using static Focus.Tests.RestoreListedTests;
using static Focus.Tests.RestoreRulesTests;

namespace Focus.Tests;

/// Part B, PR B2: a window made after a scan's list (NewSince) keeps a title match or Start's first choice from being
/// returned, and automatic scans that an unnamed or new window got in the way of are retried a few times (RestoreRetry).
public class RestoreRetryTests
{
    static readonly HashSet<IntPtr> None = new();

    /// A scan whose second window list is logged as "list" (and lets the world change after it, as each call does).
    static RestoreScan New(Ask ask, long? quit = Quit) => new(ask, quit, SelfStart, () =>
    {
        ask.Asked.Add("list");
        var now = ask.W.Keys.ToHashSet();
        ask.After?.Invoke("list");
        return now;
    });

    static Win AddNew(Ask ask, int h = 9) // a window of the same app that isn't a candidate (yet)
    {
        var w = ask.Add(h);
        w.Class = "Other";
        return w;
    }

    /// One scan with window 1 in its list; a new window 9 opens just after call k (-1: never).
    static List<string> Run(AppMatch pass, int k, out long? picked, out Started? started)
    {
        var ask = new Ask();
        var w = ask.Add(1);
        if (pass == AppMatch.NewWindow) w.Made = 100;
        var scan = New(ask);
        ask.After = _ => { if (ask.Asked.Count == k + 1) AddNew(ask); };
        started = pass == AppMatch.NewWindow ? new Started(new HashSet<IntPtr>(), 10) : null;
        var tab = Tab();
        var list = scan.Candidates([1], [tab]);
        picked = scan.Pick(tab, pass, list, None, () => 1, started)?.Hwnd;
        return ask.Asked;
    }

    [Theory]
    [InlineData(AppMatch.Title)] [InlineData(AppMatch.NewWindow)]
    public void ANewWindowOfTheAppBlocksTheMatchIfItOpensBeforeTheSecondList(AppMatch pass)
    {
        var calls = Run(pass, -1, out var picked, out _);
        Assert.Equal(1, picked);
        Assert.Single(calls, "list");
        for (var k = 0; k < calls.Count; k++)
        {
            var asked = Run(pass, k, out var p, out var started);
            var blocked = k < asked.IndexOf("list"); // after it: a gap B lists
            Assert.Equal(blocked ? null : 1, p);
            if (started != null) Assert.Equal(blocked ? 0 : 1, (int)started.First);
            Assert.Equal(blocked ? ["pid 9", "skip 90 9", "pname 90"] : [], asked.Where(a => a.EndsWith(" 9") || a.EndsWith(" 90")));
        }
    }

    [Theory]
    [InlineData("same exe", true)] [InlineData("same exe, other case", true)] [InlineData("unnamed", true)]
    [InlineData("other exe", false)] [InlineData("Focus's own or held", false)] [InlineData("gone", false)]
    [InlineData("in the scan's list", false)]
    public void OnlyANewWindowOfTheAppOrWithNoNameBlocks(string what, bool blocks)
    {
        foreach (var pass in new[] { AppMatch.Title, AppMatch.NewWindow })
        {
            var ask = new Ask();
            ask.Add(1).Made = pass == AppMatch.NewWindow ? 100 : null;
            var w = AddNew(ask);
            var scan = New(ask);
            var started = pass == AppMatch.NewWindow ? new Started(new HashSet<IntPtr>(), 10) : null;
            var list = scan.Candidates(what == "in the scan's list" ? [1, 9] : [1], [Tab()]);
            switch (what)
            {
                case "same exe, other case": ask.Proc[90] = "APP.EXE"; break;
                case "unnamed": ask.Proc[90] = null; break;
                case "other exe": ask.Proc[90] = "other.exe"; break;
                case "Focus's own or held": w.Skip = true; break;
                case "gone": w.Pid = 0; break;
            }
            ask.Asked.Clear();
            Assert.Equal(blocks ? null : 1, scan.Pick(Tab(), pass, list, None, () => 1, started)?.Hwnd);
            Assert.Equal(blocks, scan.BlockedByNew);
            // Its pid, Focus's lists and the process list only: never its class, title, visibility or process.
            Assert.All(ask.Asked.Where(a => a.EndsWith(" 9") || a.EndsWith(" 90")), a => Assert.Matches("^(pid 9|skip 90 9|pname 90)$", a));
        }
    }

    [Fact]
    public void EachTabsMatchListsAgainOnceAndANewWindowBlocksOnlyTheMatchesAfterIt()
    {
        var ask = new Ask();
        ask.Add(1).Title = "A - App";
        ask.Add(2).Title = "B - App";
        var scan = New(ask);
        RestoreTab A = Tab(title: "A - App"), B = Tab(title: "B - App"), C = Tab(title: "C - App");
        var list = scan.Candidates(ask.W.Keys.ToList(), [A, B, C]);
        Assert.Equal(1, scan.Pick(A, AppMatch.Title, list, None, () => 1)?.Hwnd);
        Assert.Null(scan.Pick(C, AppMatch.Title, list, None, () => 1)); // no match: no list
        Assert.Equal(1, scan.Lists);
        AddNew(ask);
        Assert.Null(scan.Pick(B, AppMatch.Title, list, None, () => 1));
        Assert.Equal(2, scan.Lists);
        Assert.True(scan.BlockedByNew);
        Assert.Equal(2, ask.Asked.Count(a => a == "list"));
    }

    // Q3's bound, per scan: one process list and 1 + m window lists (m: matches that would be returned).
    [Fact]
    public void AScanTakesOneProcessListAndOneWindowListPerMatch()
    {
        var snapshots = 0;
        var names = new ScanNames(() => new HandsOffList(["MapleStory.exe"]), () => { snapshots++; return new Dictionary<uint, string> { [10] = "app.exe", [20] = "app.exe" }; }, _ => ZSeen.Fine);
        var ask = new Ask { Names = names };
        ask.Add(1).Title = "A - App";
        ask.Add(2).Title = "B - App";
        var scan = New(ask);
        RestoreTab A = Tab(title: "A - App"), B = Tab(title: "B - App");
        var list = scan.Candidates(ask.W.Keys.ToList(), [A, B]);
        AddNew(ask); // started since the process list: its name comes from the shared one
        ask.Proc[90] = "other.exe";
        Assert.Equal(1, scan.Pick(A, AppMatch.Title, list, None, () => 1)?.Hwnd);
        Assert.Equal(2, scan.Pick(B, AppMatch.Title, list, None, () => 1)?.Hwnd);
        Assert.Equal((1, 1), (snapshots, names.Snapshots));
        Assert.Equal(2, scan.Lists);
        Assert.DoesNotContain(ask.Asked, a => a.StartsWith("exe 9") || a.StartsWith("start") && a.EndsWith(" 9"));
        var cost = new RestoreCost();
        cost.Add(names.Snapshots, 1 + scan.Lists, 0);
        cost.Add(0, 1, System.Diagnostics.Stopwatch.Frequency);
        Assert.Equal("2 scans, 1 process lists, 4 window lists, 1000 ms", cost.ToString());
    }

    // R1's order: a candidate seen while a new window blocks still joins Started.Fresh (rule 11).
    [Fact]
    public void AWindowSeenWhileANewOneBlocksStillHoldsStartUp()
    {
        var ask = new Ask();
        ask.Add(1).Made = 100;
        var started = new Started(new HashSet<IntPtr>(), 10);
        var scan = New(ask);
        var list = scan.Candidates([1], [Tab()]);
        AddNew(ask);
        Assert.Null(scan.Pick(Tab(), AppMatch.NewWindow, list, None, () => 1, started));
        Assert.Equal([((IntPtr)1, 10u)], started.Fresh);
        ask.W.Remove(1); // closed: its time is forgotten
        ask.Add(2).Made = 200;
        var next = New(ask);
        Assert.Null(next.Pick(Tab(), AppMatch.NewWindow, next.Candidates(ask.W.Keys.ToList(), [Tab()]), None, () => 1, started));
        Assert.Equal(0, started.First);
    }

    [Fact]
    public void StartWaitsWhileNewWindowsKeepOpeningAndTakesNoneIfTheyNeverStop()
    {
        var ask = new Ask();
        ask.Add(1).Made = 100;
        var started = new Started(new HashSet<IntPtr>(), 10);
        for (var poll = 0; poll < 67; poll++) // StartWaitMs / ReopenPollMs, rounded up
        {
            var scan = New(ask);
            var list = scan.Candidates(ask.W.Keys.ToList(), [Tab()]);
            AddNew(ask, 100 + poll);
            Assert.Null(scan.Pick(Tab(), AppMatch.NewWindow, list, None, () => 1, started));
            Assert.Equal(1, scan.Lists);
        }
        Assert.Equal(0, started.First);
        var last = New(ask);
        Assert.Equal(1, last.Pick(Tab(), AppMatch.NewWindow, last.Candidates(ask.W.Keys.ToList(), [Tab()]), None, () => 1, started)?.Hwnd);
    }

    // ── Retries (D-e) ──

    static int Series(RestoreRetry r)
    {
        var scans = 0;
        while (r.Due(quitting: false, showingAll: false, waiting: true) == RestoreRetry.Go.Scan)
        {
            scans++;
            r.After(retry: true, useful: true);
        }
        return scans;
    }

    [Fact]
    public void FiveRetriesTwoSecondsApartThenNoMore()
    {
        Assert.Equal((5, 2000), (RestoreRetry.Max, RestoreRetry.GapMs));
        var r = new RestoreRetry();
        Assert.False(r.After(retry: true, useful: true)); // a retry never starts a series
        Assert.True(r.After(retry: false, useful: true));
        Assert.Equal(5, Series(r));
        Assert.False(r.On);
        Assert.Equal(RestoreRetry.Go.Stop, r.Due(false, false, true)); // no sixth
        Assert.True(r.After(retry: false, useful: true)); // a later automatic scan starts a new series
        Assert.Equal(5, Series(r));
    }

    [Fact]
    public void AnotherScanNeitherResetsNorExtendsASeries()
    {
        var r = new RestoreRetry();
        r.After(false, true);
        Assert.Equal(RestoreRetry.Go.Scan, r.Due(false, false, true));
        Assert.True(r.After(retry: true, useful: true));
        Assert.True(r.After(retry: false, useful: true)); // a late scan, a view opening, a Brave move
        Assert.Equal(4, Series(r));
    }

    [Theory]
    [InlineData("nothing to wait for")] [InlineData("retry found nothing")] [InlineData("quitting")] [InlineData("no greyed tab")]
    public void ASeriesStops(string why)
    {
        var r = new RestoreRetry();
        r.After(false, true);
        var go = why switch
        {
            "nothing to wait for" => r.After(false, false) ? RestoreRetry.Go.Scan : RestoreRetry.Go.Stop,
            "retry found nothing" => r.Due(false, false, true) == RestoreRetry.Go.Scan && r.After(true, false) ? RestoreRetry.Go.Scan : RestoreRetry.Go.Stop,
            "quitting" => r.Due(quitting: true, false, true),
            _ => r.Due(false, false, waiting: false),
        };
        Assert.Equal(RestoreRetry.Go.Stop, go);
        Assert.False(r.On);
        Assert.Equal(RestoreRetry.Go.Stop, r.Due(false, false, true));
    }

    [Fact]
    public void ShowAllWindowsUsesARetryUpWithoutAScan()
    {
        var r = new RestoreRetry();
        r.After(false, true);
        for (var i = 0; i < 4; i++) Assert.Equal(RestoreRetry.Go.Wait, r.Due(false, showingAll: true, true));
        Assert.True(r.On);
        Assert.Equal(RestoreRetry.Go.Stop, r.Due(false, showingAll: true, true));
        Assert.False(r.On);
    }

    // D-c: whether a retry may help never reads the tab's app file description (ByTitle can).
    [Fact]
    public void MayMatchLaterNeverAsksByTitle()
    {
        var ask = new Ask();
        ask.Add(1);
        ask.Add(3).Class = "Other";
        ask.First[30] = ZSeen.Unknown;
        var tab = Tab() with { ByTitle = () => throw new InvalidOperationException("ByTitle") };
        var scan = New(ask);
        scan.Candidates(ask.W.Keys.ToList(), [tab]);
        Assert.Null(scan.Pick(tab with { ByTitle = () => true }, AppMatch.Title, [], None, () => 1));
        Assert.True(scan.MayMatchLater(tab, () => true));
        Assert.False(scan.MayMatchLater(tab, () => false));
        Assert.False(scan.MayMatchLater(tab with { Title = "" }, () => true));
        Assert.True(scan.MayMatchLater(Tab(3, 30) with { Title = "" }, () => false)); // its own window, unnamed
        var noQuit = New(ask, quit: null);
        noQuit.Candidates(ask.W.Keys.ToList(), [tab]);
        Assert.False(noQuit.MayMatchLater(tab, () => true)); // same window only
        var clear = New(new Ask());
        Assert.False(clear.MayMatchLater(tab, () => true)); // nothing blocked
    }

    [Fact]
    public void ANewWindowAloneMakesARetryUseful()
    {
        var ask = new Ask();
        ask.Add(1);
        var scan = New(ask);
        var list = scan.Candidates([1], [Tab()]);
        Assert.False(scan.MayMatchLater(Tab(), () => true));
        AddNew(ask);
        Assert.Null(scan.Pick(Tab(), AppMatch.Title, list, None, () => 1));
        Assert.Empty(scan.Unnamed);
        Assert.True(scan.MayMatchLater(Tab(), () => true));
    }

    // ── Times (G9, G10, F8) ──

    [Fact]
    public void NewWindowsAreTimedAndTimesKeptWhileRetrying()
    {
        Assert.False(RestoreRetry.Timing(0, 0, false));
        Assert.True(RestoreRetry.Timing(1, 0, false));
        Assert.True(RestoreRetry.Timing(0, 1, false));
        Assert.True(RestoreRetry.Timing(0, 0, true));
        var r = new RestoreRetry();
        r.After(false, true);
        for (var i = 0; i < RestoreRetry.Max; i++)
        {
            Assert.True(RestoreRetry.Timing(0, 0, r.On)); // also while each retry's scan runs
            r.Due(false, false, true);
            Assert.True(RestoreRetry.Timing(0, 0, r.On));
            r.After(true, true);
        }
        Assert.False(RestoreRetry.Timing(0, 0, r.On));
    }

    // F8: a window made while only a retry is on gets a time, which can decide a title match either way.
    [Theory]
    [InlineData(600, 10, true, false)] // its process started 10 min after Focus: the time lets it match, the 3-minute fallback doesn't
    [InlineData(0, 120, false, true)] // started with Focus, the window 2 min later: the time rules it out, the fallback takes it
    public void AWindowTimedOnlyDuringARetry(int startSec, int madeSec, bool timed, bool untimed)
    {
        foreach (var retrying in new[] { true, false })
        {
            var start = SelfStart + startSec * Sec;
            var ages = new WindowAges();
            ages.Hooked(true);
            ages.Arrived(EventRules.Create, 1);
            ages.Decided(EventRules.Create, 1, EventGo.Ask);
            ages.Created(1, RestoreRetry.Timing(0, 0, retrying), new HashSet<string> { "C" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Exe },
                _ => false, _ => "C", _ => Exe, () => start + madeSec * Sec);
            Assert.Equal(retrying, ages.MadeAt(1) != null);
            var ask = new Ask { Ages = ages };
            ask.Add(1).Start = start;
            Assert.Equal(retrying ? timed : untimed, Pick(ask, AppMatch.Title, 1, Tab()) == 1);
        }
    }

    // ── The calling code, read as text ──

    static string AllSource() =>
        string.Concat(Directory.GetFiles(Src(), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")).Select(Read));

    [Fact]
    public void TheRealScanListsAgainAndCountsItsCost()
    {
        var ra = Read("ViewManager.RestoreApps.cs");
        var adopt = Body(ra, "int AdoptOpenWindows(");
        Assert.Contains("var scan = new RestoreScan(ask, Store.LastQuitAt, _selfStart, TopLevelWindows);", adopt);
        InOrder(adopt, "var at = Stopwatch.GetTimestamp();", "scan.Candidates(TopLevelWindows(), ",
            "cost?.Add(ask.Snapshots, 1 + scan.Lists, Stopwatch.GetTimestamp() - at);", "return adopted;");
        Assert.Contains("public string? ProcessName(uint pid) => _names.Name(pid, p => HandsOff.ExeName(p, maxAgeMs: ExeNameCache.MaxAgeMs));", ra);
        Assert.Contains("public int Snapshots => _names.Snapshots;", ra);
        Assert.Single(Regex.Matches(AllSource(), @"new RestoreScan\("));
    }

    [Fact]
    public void OnlyAnAutomaticScanStartsOrStopsRetriesAndOnlyTheTimerRunsOne()
    {
        var ra = Read("ViewManager.RestoreApps.cs");
        var all = AllSource();
        Assert.Matches(@"if \(which == null\)\s*RetryAfter\(retry, wanted\.Any\(w => w\.Ws\.Tabs\.Contains\(w\.Tab\)\s*&& scan\.MayMatchLater\(ForMatch\(w\.Tab\), \(\) => !IsGenericTitle\(w\.Tab, readAppName: false\)\)\)\);",
            Body(ra, "int AdoptOpenWindows("));
        Assert.Equal(2, Regex.Matches(all, @"\bRetryAfter\(").Count); // itself and that call
        Assert.Equal(2, Regex.Matches(all, @"\bRetry\(\)").Count); // itself and the timer's
        Assert.Contains("(_, _) => Retry(), Application.Current.Dispatcher);", Body(ra, "void RetryAfter("));
        Assert.Single(Regex.Matches(all, @"retry: true"));
        Assert.Contains("case RestoreRetry.Go.Scan: AdoptOpenWindows(retry: true, cost: _retryCost); break;", Body(ra, "void Retry()"));
        Assert.Single(Regex.Matches(all, @"_retry\.After\("));
        Assert.Single(Regex.Matches(all, @"_retry\.Due\("));
        Assert.Contains("_retry.Due(Quitting, ShowingAll, Wanted().Count > 0)", ra);
        Assert.Contains("readAppName && head.Equals(tab.AppName, StringComparison.OrdinalIgnoreCase)", Body(ra, "static bool IsGenericTitle("));
        Assert.Single(Regex.Matches(Body(ra, "static bool IsGenericTitle("), @"\.AppName\b"));
    }

    [Fact]
    public void TimesAreDroppedOnlyOnceNothingTimesNewWindows()
    {
        var ra = Read("ViewManager.RestoreApps.cs");
        Assert.Contains("bool TimingNew => RestoreRetry.Timing(_lateUntil, _startsWaiting, _retry.On);", ra);
        Assert.Contains("void ForgetTimes() { if (!TimingNew) _ages.ForgetTimes(); }", ra);
        Assert.Single(Regex.Matches(AllSource(), @"_ages\.ForgetTimes\(\)"));
        Assert.Equal(3, Regex.Matches(ra, @"(?<![.\w])ForgetTimes\(\);").Count); // the watch's end, the retries' end, Start's end
        InOrder(Body(ra, "void StopWatchingLate()"), "_lateUntil = 0;", "ForgetTimes();");
        InOrder(Body(ra, "void RetriesStopped()"), "_retryTimer?.Stop();", "Store.Log($\"restore retries: {cost}\");", "ForgetTimes();");
        var after = Body(ra, "void RetryAfter(");
        InOrder(after, "var was = _retry.On;", "if (_retry.After(retry, useful))", "RefreshWanted();", "_retryTimer.Start();", "else if (was) RetriesStopped();");
        Assert.Single(Regex.Matches(after, @"RetriesStopped\(\)"));
        Assert.Contains("case RestoreRetry.Go.Stop: RetriesStopped(); break;", Body(ra, "void Retry()"));
        Assert.Equal(3, Regex.Matches(ra, @"RetriesStopped\(\)").Count);
        var reopen = Body(ra, "async void ReopenApp(");
        InOrder(reopen, "var cost = new RestoreCost();", "while (Environment.TickCount64 - since < StartWaitMs", "await Task.Delay(ReopenPollMs);",
            "AdoptOpenWindows(t => t == tab, started, cost: cost);", "}", "Store.Log($\"start wait \\\"{Path.GetFileName(exe)}\\\": {cost}\");",
            "finally", "_startsWaiting--;", "ForgetTimes();");
        Assert.Single(Regex.Matches(reopen, @"ForgetTimes\(\)"));
        Assert.Contains("const int StartWaitMs = 20_000;", ra);
        Assert.Contains("ReopenPollMs = 300;", Read("ViewManager.Restore.cs")); // at most 67 polls per Start
    }
}
