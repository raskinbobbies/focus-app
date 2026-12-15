using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Restore's matching and candidate filtering, moved out of ViewManager: the same results from the same calls in
/// the same order, but for the age rule (ItPicksAsMainDidExceptForAge) and the Hands off checks (RestoreHandsOffTests).
public class RestoreRulesTests
{
    internal const string Exe = @"C:\Apps\app.exe";
    internal const long Quit = 1_000, SelfStart = 5_000_000_000, Sec = 10_000_000;
    static readonly HashSet<IntPtr> None = new();

    internal sealed class Win
    {
        public uint Pid; public string? Exe = RestoreRulesTests.Exe; public string Name = "app", Title = "Doc - App", Class = "C";
        public long Start = SelfStart; public long? Made;
        public bool Skip, Visible = true, Cloaked, Join = true, Known = true;
    }

    internal sealed class Ask : IRestoreAsk
    {
        public WindowAges? Ages; // answers the last two instead, if set
        public ScanNames? Names; // answers SeenFirst and SeenNow instead, if set
        public readonly Dictionary<IntPtr, Win> W = new();
        public readonly Dictionary<uint, ZSeen?> First = new(), Now = new(); // by pid; Fine if not there
        public readonly List<string> Asked = new();
        public Action<string>? After; // runs after each call is logged and answered: the world changes between calls
        public Win Add(int h, uint pid = 0) => W[h] = new Win { Pid = pid == 0 ? (uint)h * 10 : pid };
        T Log<T>(string what, Func<T> get)
        {
            Asked.Add(what);
            var answer = get();
            After?.Invoke(what);
            return answer;
        }
        T Ok<T>(string what, IntPtr h, Func<Win, T> get, T gone = default!) =>
            Log($"{what} {h}", () => W.TryGetValue(h, out var w) ? get(w) : gone); // a closed window's
        public uint Pid(IntPtr h) => Ok("pid", h, w => w.Pid);
        public bool Skip(IntPtr h, uint pid) => Ok($"skip {pid}", h, w => w.Skip);
        public ZSeen? SeenFirst(uint pid) => Log($"seen1 {pid}", () => Names?.SeenFirst(pid) ?? First.GetValueOrDefault(pid, ZSeen.Fine));
        public ZSeen? SeenNow(uint pid) => Log($"seen2 {pid}", () => Names?.SeenNow(pid) ?? Now.GetValueOrDefault(pid, ZSeen.Fine));
        public readonly Dictionary<uint, string?> Proc = new(); // the process list's names by pid; else its window's exe's
        public string? ProcessName(uint pid) => Log($"pname {pid}", () => Names != null ? Names.Name(pid, p => Proc.GetValueOrDefault(p))
            : Proc.TryGetValue(pid, out var n) ? n : W.Values.FirstOrDefault(w => w.Pid == pid)?.Exe is { } e ? Path.GetFileName(e) : null);
        public bool Visible(IntPtr h) => Ok("visible", h, w => w.Visible);
        public string Class(IntPtr h) => Ok("class", h, w => w.Class, "");
        public bool Cloaked(IntPtr h) => Ok("cloaked", h, w => w.Cloaked);
        public string? Exe(IntPtr h) => Ok("exe", h, w => w.Exe);
        public string Name(IntPtr h) => Ok("name", h, w => w.Name, "");
        public bool CanJoin(IntPtr h, uint pid, string name) => Ok($"join {pid} {name}", h, w => w.Join);
        public string Title(IntPtr h) => Ok("title", h, w => w.Title, "");
        public long Start(uint pid) => Ok("start", W.First(x => x.Value.Pid == pid).Key, w => w.Start);
        public bool Known(IntPtr h) => Ok("known", h, w => Ages?.Known(h) ?? w.Known);
        public long? MadeAt(IntPtr h) => Ok("made", h, w => Ages != null ? Ages.MadeAt(h) : w.Made);
    }

    internal static RestoreTab Tab(long? hwnd = null, uint? pid = null, long? start = SelfStart, string title = "Doc - App", bool byTitle = true) =>
        new("C", Exe, title, hwnd, pid, start, () => byTitle);

    static (RestoreScan Scan, List<AppCandidate> List) Scan(Ask ask, params RestoreTab[] wanted)
    {
        var scan = new RestoreScan(ask, Quit, SelfStart);
        return (scan, scan.Candidates(ask.W.Keys.ToList(), wanted));
    }

    internal static long? Pick(Ask ask, AppMatch pass, int waiting, RestoreTab tab, Started? started = null)
    {
        var (scan, list) = Scan(ask, tab);
        return scan.Pick(tab, pass, list, None, () => waiting, started)?.Hwnd;
    }

    // Each window's whole list of calls when everything passes. Only its pid, Focus's own lists and the process list
    // come before its Hands off check; the check runs again before its exe, its CanJoin and its title.
    static readonly string[] All =
        ["pid 1", "skip 10 1", "seen1 10", "visible 1", "class 1", "cloaked 1", "pid 1", "seen2 10", "exe 1",
         "pid 1", "seen2 10", "name 1", "join 10 app 1", "pid 1", "seen2 10", "title 1"];

    [Theory]
    [InlineData("gone", 0)] [InlineData("skip", 1)] [InlineData("listed", 2)] [InlineData("unnamed", 2)] [InlineData("visible", 3)]
    [InlineData("class", 4)] [InlineData("console", 4)] [InlineData("cloaked", 5)] [InlineData("listed before exe", 7)]
    [InlineData("unnamed before exe", 7)] [InlineData("reused before exe", 7)] [InlineData("gone before exe", 6)]
    [InlineData("exe", 8)] [InlineData("no exe", 8)] [InlineData("listed before join", 10)] [InlineData("reused before join", 10)]
    [InlineData("join", 12)] [InlineData("listed before title", 14)] [InlineData("reused before title", 14)] [InlineData("title", 15)]
    public void AWindowIsAskedOneThingAtATimeUntilOneLeavesItOut(string why, int last)
    {
        var ask = new Ask();
        var w = ask.Add(1);
        var at = why.Split(" before ") is [var what, var step] ? (what, step switch { "exe" => "cloaked 1", "join" => "exe 1", _ => "join 10 app 1" }) : default;
        ask.After = a =>
        {
            if (a != at.Item2) return;
            if (at.what == "listed") ask.Now[10] = ZSeen.Listed;
            else if (at.what == "unnamed") ask.Now[10] = ZSeen.Unknown;
            else w.Pid = at.what == "gone" ? 0u : 11u; // its handle is another process's window now, or no window's
        };
        switch (why)
        {
            case "gone": w.Pid = 0; break;
            case "skip": w.Skip = true; break; // Focus's own pid, held, in a tab or kept for a move
            case "listed": ask.First[10] = ZSeen.Listed; break;
            case "unnamed": ask.First[10] = ZSeen.Unknown; break;
            case "visible": w.Visible = false; break;
            case "class": w.Class = "c"; break;
            case "console": w.Class = "ConsoleWindowClass"; break; // wanted or not
            case "cloaked": w.Cloaked = true; break;
            case "exe": w.Exe = @"D:\Other\app.exe"; break; // the same name, another path
            case "no exe": w.Exe = null; break; // couldn't be read
            case "join": w.Join = false; break;
        }
        var (scan, list) = Scan(ask, Tab(hwnd: w.Exe == null ? 1 : 2), Tab() with { Class = "ConsoleWindowClass" });
        var expected = All.Take(last + 1).ToArray();
        if (why.StartsWith("reused")) expected[last] = "seen2 11"; // checked as the process it is now
        Assert.Equal(expected, ask.Asked);
        Assert.Equal(why == "title" ? [new AppCandidate(1, "Doc - App", 10, Exe, "C")] : new AppCandidate[0], list);
        Assert.Equal(why.StartsWith("unnamed") ? [1] : new IntPtr[0], scan.Unnamed.Keys);
    }

    [Fact]
    public void TheExeAndNameAreReadOncePerProcessAndEachWindowIsFinishedBeforeTheNext()
    {
        var ask = new Ask();
        ask.Add(1, 10).Exe = Exe.ToUpperInvariant();
        ask.Add(2, 10).Title = "";
        ask.Add(3, 30).Exe = null;
        ask.Add(4, 30); // its process's exe couldn't be read: not tried again
        ask.Add(5, 50).Exe = @"D:\Other\app.exe"; // a saved handle, whatever its exe
        ask.Add(6, 50);
        ask.Add(7, 70).Skip = true; // in a tab: before its exe is read
        ask.Add(8, 70);
        ask.Add(9, 10).Skip = true; // held
        ask.W[10] = new Win { Pid = 0 }; // gone since the list was made: asked nothing more
        var list = Scan(ask, Tab(hwnd: 5), Tab() with { Exe = null, Hwnd = null }).List;
        Assert.Equal([1, 2, 5, 8], list.Select(c => (int)c.Hwnd));
        Assert.Equal((Exe.ToUpperInvariant(), ""), (list[1].Exe, list[1].Title));
        static string Start(int p) => $"pid #,skip {p} #,seen1 {p},visible #,class #,cloaked #";
        static string Full(int p) => Start(p) + $",pid #,seen2 {p},exe #,pid #,seen2 {p},name #,join {p} app #,pid #,seen2 {p},title #";
        string[] asked =
        [
            Full(10),
            Start(10) + ",pid #,seen2 10,join 10 app #,pid #,seen2 10,title #",
            Start(30) + ",pid #,seen2 30,exe #",
            Start(30),
            Full(50),
            Start(50),
            "pid #,skip 70 #",
            Full(70),
            "pid #,skip 10 #",
            "pid #",
        ];
        Assert.Equal(asked.SelectMany((a, i) => a.Replace("#", $"{i + 1}").Split(',')), ask.Asked);
    }

    [Theory]
    [InlineData(1, 1, true)] // windows with the title, tabs waiting for it
    [InlineData(2, 2, true)] // duplicate tabs
    [InlineData(2, 1, false)] // which one is the view's?
    [InlineData(0, 1, false)]
    public void ATitleMatchNeedsNoMoreWindowsThanTabs(int windows, int waiting, bool picks)
    {
        var ask = new Ask();
        for (var i = 1; i <= windows; i++) ask.Add(i);
        ask.Add(8).Title = "Other - App";
        Assert.Equal(picks ? 1 : null, Pick(ask, AppMatch.Title, waiting, Tab()));
        Assert.Null(Pick(ask, AppMatch.Title, waiting, Tab(byTitle: false)));
        if (windows > 0) Assert.Equal(windows, Pick(ask, AppMatch.Same, 0, Tab(windows, (uint)windows * 10, title: "Renamed")));
    }

    // Whether a title is a generic one can need the app's exe file read, so it's asked only where main did.
    [Fact]
    public void OnlyTheTitlePassAsksAboutTheTitleAndThenCountsTheTabs()
    {
        foreach (var byTitle in new[] { true, false })
            foreach (var (windows, pass) in Enum.GetValues<AppMatch>().SelectMany(p => new[] { (0, p), (1, p) }))
            {
                var (ask, asked) = (new Ask(), new List<string>());
                if (windows > 0) ask.Add(1);
                var tab = Tab(1, 10) with { ByTitle = () => { asked.Add("title"); return byTitle; } };
                var (scan, list) = Scan(ask, tab);
                scan.Pick(tab, pass, list, None, () => { asked.Add("count"); return 1; }, new Started(None, 10));
                Assert.Equal(pass != AppMatch.Title ? [] : byTitle ? ["title", "count"] : new[] { "title" }, asked);
            }
    }

    [Fact]
    public void StartKeepsTheFirstNewWindowItSaw()
    {
        var ask = new Ask();
        ask.Add(1).Made = 50; // open before Start
        ask.Add(2).Title = "Loading";
        ask.W[2].Made = 100;
        var started = new Started(new HashSet<IntPtr> { 1 }, 30);
        Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab()));
        Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), started)); // its title hasn't the saved one's ending
        Assert.Equal(2, started.First);
        ask.Add(3).Made = 60; // an earlier one, or one with no time, is too late to change that
        ask.Add(4);
        Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), started));
        ask.W[2].Title = "New - App";
        ask.W[2].Made = null;
        Assert.Equal(2, Pick(ask, AppMatch.NewWindow, 0, Tab(), started));
    }

    // K: known, U: unknown, X: known but not an app's restored window (its process started before the last quit).
    [Theory]
    [InlineData("K", 1, 1)] [InlineData("U", 1, null)] [InlineData("U", 5, null)] [InlineData("UU", 2, null)] [InlineData("XU", 2, null)]
    [InlineData("UK", 2, 2)] [InlineData("KU", 2, 1)] [InlineData("XUK", 3, 3)] // passed over, not the end of the search
    [InlineData("UK", 1, null)] [InlineData("KU", 1, null)] [InlineData("KUU", 2, null)] // it still counts: it may be yours
    public void AnUnknownWindowCantMatchByTitleButStillCounts(string windows, int waiting, int? picks)
    {
        var ask = new Ask();
        for (var i = 1; i <= windows.Length; i++)
        {
            var w = ask.Add(i);
            (w.Known, w.Start, w.Made) = (windows[i - 1] != 'U', windows[i - 1] == 'X' ? Quit : SelfStart, i % 2 == 0 ? SelfStart : null);
        }
        ask.Add(8).Title = "Other - App"; // neither another title's window
        ask.W[8].Known = false;
        Assert.Equal((picks, false), ((int?)Pick(ask, AppMatch.Title, waiting, Tab()), ask.Asked.Any(a => ask.W.Any(w => !w.Value.Known && a == $"start {w.Key}"))));
    }

    [Fact]
    public void DuplicateTabsTakeTheKnownWindowsInOrder()
    {
        var ask = new Ask();
        for (var i = 1; i <= 3; i++) ask.Add(i).Known = i != 2;
        var (scan, list) = Scan(ask, Tab());
        var taken = new HashSet<IntPtr>();
        foreach (var next in new int?[] { 1, 3, null })
        {
            var c = scan.Pick(Tab(), AppMatch.Title, list, taken, () => 3 - taken.Count);
            Assert.Equal(next, (int?)c?.Hwnd);
            if (c != null) taken.Add(c.Hwnd);
        }
    }

    [Theory]
    [InlineData(null, 0, true)] [InlineData(null, 180 * Sec, true)] [InlineData(null, 180 * Sec + 1, false)]
    [InlineData(null, -180 * Sec, true)] [InlineData(null, -180 * Sec - 1, false)]
    [InlineData(0L, 0, true)] [InlineData(60 * Sec, 0, true)] [InlineData(60 * Sec + 1, 0, false)]
    [InlineData(-1L, 0, false)] [InlineData(-60 * Sec, 0, false)] [InlineData(-SelfStart, 0, false)] // before its process started: never as if it had no time
    [InlineData(0L, 180 * Sec + 1, true)] // timed: however long after Focus its process started
    [InlineData(null, Quit - SelfStart, false)] [InlineData(0L, Quit - SelfStart, false)] [InlineData(0L, Quit - SelfStart + 1, true)]
    [InlineData(0L, -SelfStart, false)] // its process's start couldn't be read
    public void AKnownWindowsTimesMustFit(long? madeAfterStart, long startAfterFocus, bool picks)
    {
        var ask = new Ask();
        var w = ask.Add(1);
        w.Start = SelfStart + startAfterFocus;
        w.Made = w.Start + madeAfterStart;
        Assert.Equal(picks ? 1 : null, Pick(ask, AppMatch.Title, 1, Tab()));
        w.Known = false; // a time doesn't make it known
        ask.Asked.Clear();
        Assert.Null(Pick(ask, AppMatch.Title, 1, Tab()));
        Assert.Equal(["title 1", "known 1"], ask.Asked[^2..]); // and its process isn't opened for its start
    }

    [Theory]
    [InlineData(true, null)] [InlineData(false, null)] [InlineData(false, 0L)] [InlineData(false, long.MaxValue)]
    public void TheSameWindowMatchesWhateverItsAge(bool known, long? made)
    {
        var ask = new Ask();
        var w = ask.Add(1);
        (w.Known, w.Made) = (known, made);
        Assert.Equal(1, Pick(ask, AppMatch.Same, 0, Tab(1, 10)));
        Assert.DoesNotContain(ask.Asked, a => a.StartsWith("known") || a.StartsWith("made"));
    }

    // Each new window's time, in list order: 0 is none. Window 1 was open before Start.
    [Theory]
    [InlineData("", null)] [InlineData("0", null)] [InlineData("0 0", null)] [InlineData("5 0", null)] [InlineData("0 5", null)]
    [InlineData("5", 2)] [InlineData("7 5", 3)] [InlineData("5 7 6", 2)] [InlineData("5 4 5", 3)]
    [InlineData("5 5", 3)] [InlineData("5 9 5", 2)] // ties: the process Start ran (30), then list order
    public void StartPicksItsFirstWindowOnlyOnceEachNewOneHasATime(string times, int? first)
    {
        foreach (var known in new[] { true, false }) // which doesn't matter
        {
            var ask = new Ask();
            ask.Add(1); // open before Start, with no time
            foreach (var t in times.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse))
                (ask.Add(ask.W.Count + 1).Known, ask.W[ask.W.Count].Made) = (known, t == 0 ? null : t);
            // Neither is the tab's app's, so neither holds it up.
            ask.Add(8).Class = "D";
            ask.Add(9).Exe = @"D:\app.exe";
            var started = new Started(new HashSet<IntPtr> { 1 }, 30);
            var tab = Tab();
            var (scan, list) = Scan(ask, tab, tab with { Class = "D" }, tab with { Exe = @"D:\app.exe" });
            Assert.Equal(ask.W.Count, list.Count);
            Assert.Equal(first, (int?)scan.Pick(tab, AppMatch.NewWindow, list, None, () => 0, started)?.Hwnd);
            Assert.Equal((first ?? 0, list.Count), ((int)started.First, ask.Asked.Count(a => a.StartsWith("title") || a.StartsWith("start"))));
        }
    }

    [Fact]
    public void StartWaitsForALateTimeAndTakesNothingIfItNeverComes()
    {
        var ask = new Ask();
        ask.Add(1).Made = 50; // open before Start
        ask.Add(2).Made = 70;
        ask.Add(3); // it has no time
        Started started = new(new HashSet<IntPtr> { 1 }, 20), late = new(started.Before, 20);
        for (var poll = 0; poll < 67; poll++) // all 20 s, 300 ms apart
        {
            ask.W[3].Visible = poll % 2 == 0; // it still holds Start up after it has gone, or while it's hidden
            Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), started));
            Assert.Equal(0, started.First);
        }
        Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), late));
        // Still open at the next Start, which lists it as open before: it doesn't hold that one up.
        ask.Add(4).Made = 90;
        Assert.Equal(4, Pick(ask, AppMatch.NewWindow, 0, Tab(), new Started(new HashSet<IntPtr> { 1, 2, 3 }, 40)));
        ask.W.Remove(4);
        ask.W[3].Made = 60; ask.W[3].Visible = false; // its time came late, while it was hidden: still the first
        Assert.Null(Pick(ask, AppMatch.NewWindow, 0, Tab(), started)); ask.W[3].Visible = true; Assert.Equal(3, Pick(ask, AppMatch.NewWindow, 0, Tab(), started));
    }

    [Theory]
    [InlineData("Page - Brave", " - Brave")] [InlineData("A - B — C", " — C")] [InlineData("A — B - C", " - C")] [InlineData("A - B", " - B")]
    [InlineData(" - Brave", null)] [InlineData("Page - ", null)] [InlineData("Brave", null)] [InlineData("", null)] [InlineData(null, null)]
    public void TheEndingIsFromTheLastDash(string? title, string? ending) => Assert.Equal(ending, RestoreScan.Ending(title));

    [Fact]
    public void ItPicksAsMainDidExceptForAge()
    {
        var rnd = new Random(1);
        var (hits, differ) = (new int[3], new int[3]);
        for (var n = 0; n < 20_000; n++)
        {
            var ask = new Ask();
            for (var h = 1; h <= rnd.Next(1, 5); h++)
            {
                var w = ask.Add(h, (uint)rnd.Next(1, 4) * 10);
                var same = ask.W.Values.First(o => o.Pid == w.Pid);
                (w.Exe, w.Start) = same != w ? (same.Exe, same.Start)
                    : (rnd.Next(4) == 0 ? @"D:\app.exe" : Exe.ToUpperInvariant(), new[] { 0, Quit, Quit + 1, SelfStart, SelfStart + 180 * Sec, SelfStart + 180 * Sec + 1, SelfStart - 180 * Sec, SelfStart - 180 * Sec - 1 }[rnd.Next(8)]);
                (w.Title, w.Class) = (new[] { "Doc - App", "Two - App", "Two", "doc - app" }[rnd.Next(4)], new[] { "C", "C", "C", "D", "c" }[rnd.Next(5)]);
                w.Made = rnd.Next(3) == 0 ? null : w.Start + new[] { -1, 0, 60 * Sec - 1, 60 * Sec, 60 * Sec + 1 }[rnd.Next(5)];
                w.Known = rnd.Next(4) != 0;
            }
            var tab = Tab(rnd.Next(1, 5), (uint)rnd.Next(1, 4) * 10, new[] { SelfStart, 0, (long?)null }[n % 10 == 1 ? 1 : n % 10 == 2 ? 2 : 0], n % 4 == 3 ? "Two" : "Doc - App", n % 7 != 0);
            long? quit = n % 5 == 0 ? null : Quit;
            var self = n % 11 == 0 ? 0 : SelfStart;
            var scan = new RestoreScan(ask, quit, self);
            var list = scan.Candidates(ask.W.Keys.ToList(), [tab, tab with { Class = "D" }, tab with { Class = "c" }, tab with { Exe = @"D:\app.exe" }]);
            var taken = list.Where(_ => rnd.Next(4) == 0).Select(c => c.Hwnd).ToHashSet();
            var (waiting, before, pid, first) = (rnd.Next(1, 3), new HashSet<IntPtr> { rnd.Next(1, 5) }, (uint)rnd.Next(1, 4) * 10, rnd.Next(3) == 0 ? rnd.Next(1, 5) : 0);
            foreach (var pass in Enum.GetValues<AppMatch>())
            {
                Started a = new(before, pid) { First = first }, b = new(before, pid) { First = first };
                // The only differences from main. The title pass passes over a window that's unknown, or timed before
                // its process started, but still counts it: main's rules get it as taken, and one tab fewer for it.
                // Start has no first window while a new one has no time.
                bool Ours(AppCandidate c) => c.Class == tab.Class && string.Equals(c.Exe, Exe, StringComparison.OrdinalIgnoreCase);
                var over = list.Where(c => pass == AppMatch.Title && !taken.Contains(c.Hwnd) && Ours(c) && c.Title == tab.Title
                    && (!ask.W[c.Hwnd].Known || ask.W[c.Hwnd].Made < ask.W[c.Hwnd].Start)).Select(c => c.Hwnd).ToList();
                var waits = pass == AppMatch.NewWindow && first == 0
                    && list.Any(c => !before.Contains(c.Hwnd) && Ours(c) && ask.W[c.Hwnd].Made == null);
                ask.Asked.Clear();
                var main = waits ? null
                    : MainPick(ask, tab, pass, list, taken.Concat(over).ToHashSet(), waiting - over.Count, quit, self, a);
                var asked = ask.Asked.ToList();
                ask.Asked.Clear();
                Assert.Equal(main, scan.Pick(tab, pass, list, taken, () => waiting, b));
                Assert.Equal(a.First, b.First);
                if (over.Count == 0 && !waits)
                {
                    // Exactly main's rules on main's input, and its calls, but for Focus's own note.
                    Assert.Equal(string.Join(",", asked), string.Join(",", ask.Asked.Where(x => !x.StartsWith("known") && !x.StartsWith("pid ") && !x.StartsWith("seen"))));
                    if (main != null) hits[(int)pass]++;
                }
                else if (MainPick(ask, tab, pass, list, taken, waiting, quit, self, new(before, pid)) != main) differ[(int)pass]++;
            }
        }
        Assert.All(hits, n => Assert.True(n > 100));
        Assert.True(differ is [0, > 100, > 100], string.Join(",", differ));
    }

    /// Adapted from main's Pick and IsSessionWindow before they moved (31dda98). Its Ending is an exact copy.
    static AppCandidate? MainPick(Ask ask, RestoreTab s, AppMatch pass, List<AppCandidate> candidates, HashSet<IntPtr> taken,
        int waiting, long? lastQuit, long selfStart, Started started)
    {
        bool SameExe(AppCandidate c) => s.Exe != null && string.Equals(c.Exe, s.Exe, StringComparison.OrdinalIgnoreCase);
        bool IsSessionWindow(AppCandidate c)
        {
            if (lastQuit is not { } quit) return false;
            var start = ask.Start(c.Pid);
            if (start == 0 || start <= quit) return false;
            if (ask.MadeAt(c.Hwnd) is { } made) return made - start <= 60 * Sec;
            return selfStart != 0 && Math.Abs(start - selfStart) <= 180 * Sec;
        }
        static string? Ending(string? title)
        {
            if (string.IsNullOrEmpty(title)) return null;
            var i = Math.Max(title.LastIndexOf(" - ", StringComparison.Ordinal), title.LastIndexOf(" — ", StringComparison.Ordinal));
            return i > 0 && title.Length - i > 3 ? title[i..] : null;
        }
        var free = candidates.Where(c => !taken.Contains(c.Hwnd) && c.Class == s.Class);
        switch (pass)
        {
            case AppMatch.Same:
                return free.FirstOrDefault(c => s.Hwnd == c.Hwnd.ToInt64() && s.Pid == c.Pid && s.Start is { } start
                    && start != 0 && ask.Start(c.Pid) == start);
            case AppMatch.Title:
                if (!s.ByTitle()) return null;
                var same = free.Where(c => SameExe(c) && c.Title == s.Title).ToList();
                return same.Count > 0 && same.Count <= waiting ? same.FirstOrDefault(IsSessionWindow) : null;
            default:
                if (started.First == IntPtr.Zero)
                {
                    if (candidates.Where(c => !started.Before.Contains(c.Hwnd) && c.Class == s.Class && SameExe(c))
                            .OrderBy(c => ask.MadeAt(c.Hwnd) is { } t ? t : long.MaxValue)
                            .ThenBy(c => c.Pid == started.Pid ? 0 : 1).FirstOrDefault() is not { } first) return null;
                    started.First = first.Hwnd;
                }
                return free.FirstOrDefault(c => c.Hwnd == started.First && Ending(s.Title) is { } e && Ending(c.Title) == e);
        }
    }
}
