using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;
using static FocusApp.CloseEnd;

namespace Focus.Tests;

/// The checks before Focus asks a window to close. Names use the real list, rule (ZRules.Seen) and cache, as
/// HandsOff.LookPid does. Each test compares every call Run made, so nothing may run after a refusal.
public class CloseRuleTests
{
    const uint Mine = 50, Other = 60;
    const long Start = 7;
    const string Pid1 = "given back?,in view?,pid", Name1 = Pid1 + ",name", Pid2 = Name1 + ",pid", Start1 = Pid2 + ",start",
        Name2 = Start1 + ",name", Pid3 = Name2 + ",pid", Given2 = Pid3 + ",given back?", View2 = Given2 + ",in view?",
        Asks = View2 + ",mark,post";

    HandsOffList _list = new(["game.exe"]);
    string?[] _names = ["notepad.exe"];
    uint _saved = Mine;
    uint[] _pids = [Mine];
    long _savedStart = Start, _start = Start;
    bool[] _givenBack = [false], _inView = [true];
    int _throwAt = -1;
    readonly List<string> _calls = [];
    readonly Dictionary<IntPtr, long> _closing = [];
    readonly ExeNameCache _cache;
    string? _nameNow;

    // The clock never moves, so only a lookup that takes no old name (age 0) makes a new snapshot.
    public CloseRuleTests() => _cache = new(() => _nameNow is { } n ? new Dictionary<uint, string> { [Mine] = n, [Other] = n } : [], () => 1000);

    void Called(string call)
    {
        _calls.Add(call);
        if (_calls.Count - 1 == _throwAt) throw new InvalidOperationException(call);
    }

    /// The next answer. The last one repeats, so a removed check fails on what Run did, not on a missing answer.
    T Next<T>(string call, T[] answers)
    {
        var i = _calls.Count(c => c == call);
        Called(call);
        return answers[Math.Min(i, answers.Length - 1)];
    }

    ZSeen? Look(uint pid, uint heldPid, long maxAgeMs)
    {
        _nameNow = Next("name", _names);
        return !_list.Any ? ZSeen.Fine : pid == 0 ? null : ZRules.Seen(_list, _cache.Of(pid, maxAgeMs), pid, heldPid);
    }

    /// As Native.GetProcessStartTime: a listed process isn't opened.
    long ReadStart(uint pid)
    {
        Called("start");
        Assert.Equal(_saved, pid);
        return _list.Matches(_nameNow) ? 0 : _start;
    }

    CloseReads Reads() => new(() => Next("given back?", _givenBack), () => Next("in view?", _inView), _saved, _savedStart,
        () => Next("pid", _pids), Look, ReadStart);

    CloseEnd Run() => CloseRule.Run(Reads(), () => { _calls.Add("mark"); _closing[1] = 2000; }, () => _calls.Add("post"));

    void Check(CloseEnd end, string calls)
    {
        Assert.Equal((end, calls), (Run(), string.Join(",", _calls)));
        Assert.Equal(end == Asked, _closing.ContainsKey(1));
    }

    [Fact]
    public void TheWindowItAttachedIsAskedToClose() => Check(Asked, Asks);

    [Fact]
    public void TheChecksAloneMakeTheSameReadsAndNeverPost()
    {
        Assert.Equal(Ready, CloseRule.Check(Reads()));
        Assert.Equal(View2, string.Join(",", _calls));
    }

    // Given back, or released (WindowTab.GivenBack is both).
    [Theory]
    [InlineData(0, "given back?")]
    [InlineData(1, Given2)]
    public void AWindowGivenBackAtEitherCheckIsRefused(int at, string calls)
    {
        _givenBack = [.. Enumerable.Repeat(false, at), true];
        Check(GivenBack, calls);
    }

    [Theory]
    [InlineData(0, "given back?,in view?")]
    [InlineData(1, View2)]
    public void AWindowThatHasLeftItsViewAtEitherCheckIsRefused(int at, string calls)
    {
        _inView = [.. Enumerable.Repeat(true, at), false];
        Check(NotInView, calls);
    }

    [Theory]
    [InlineData(0, Pid1)]
    [InlineData(1, Pid2)]
    [InlineData(2, Pid3)]
    public void AnotherPidOrNoneAtEachReadIsRefused(int at, string calls)
    {
        uint[] mine = [.. Enumerable.Repeat(Mine, at)];
        _pids = [.. mine, Other, Mine]; // a later read would pass
        Check(OtherPid, calls);
        _calls.Clear();
        _pids = [.. mine, 0, Mine];
        Check(NoPid, calls);
    }

    [Theory]
    [InlineData(Mine, OtherPid)]
    [InlineData(0u, NoPid)] // the two zeros would be equal
    public void NoSavedPidIsRefusedEvenWithAnEmptyList(uint pid, CloseEnd end)
    {
        (_saved, _pids, _list) = (0, [pid], new([]));
        Check(end, Pid1);
    }

    [Theory]
    [InlineData("game.exe", Listed)]
    [InlineData("GAME.EXE", Listed)]
    [InlineData(null, UnknownName)] // a held window with its saved pid: HeldUnknown
    [InlineData("", UnknownName)]
    public void AListedOrUnknownNameAtEitherLookIsRefusedAndNeverOpened(string? name, CloseEnd end)
    {
        _names = [name, "notepad.exe"];
        Check(end, Name1);
        _calls.Clear();
        _names = ["notepad.exe", name];
        Check(end, Name2);
    }

    [Fact]
    public void HeldUnknownIsWhatThoseUnknownNamesAre()
    {
        _names = [null];
        Assert.Equal(ZSeen.HeldUnknown, Look(Mine, Mine, 0));
    }

    [Theory]
    [InlineData(ZSeen.Unknown)]
    [InlineData(ZSeen.HeldUnknown)]
    [InlineData(null)]
    public void OnlyFinePasses(ZSeen? seen) =>
        Assert.Equal(UnknownName, CloseRule.Run(Reads() with { Look = (_, _, _) => seen },
            () => _calls.Add("mark"), () => _calls.Add("post")));

    [Fact]
    public void AnOldNameIsNeverUsed()
    {
        _nameNow = "notepad.exe";
        _cache.Of(Mine); // just cached, then a game reuses the pid
        _names = ["game.exe"];
        Check(Listed, Name1);
    }

    [Fact]
    public void EachLookTakesANewSnapshot()
    {
        Check(Asked, Asks);
        Assert.Equal(2, _cache.Snapshots);
    }

    [Theory]
    [InlineData(Start, Start, true)]
    [InlineData(0, 0, true)] // never readable: as before
    [InlineData(Start, 8, false)]
    [InlineData(Start, 0, false)]
    [InlineData(0, Start, false)]
    public void TheStartTimeMustMatchAndOneMissingIsRefused(long saved, long now, bool asked)
    {
        (_savedStart, _start) = (saved, now);
        Check(asked ? Asked : OtherStart, asked ? Asks : Start1);
    }

    [Fact]
    public void AnAppListedJustBeforeItsStartTimeIsReadIsRefused()
    {
        _pids = [Mine];
        var reads = Reads();
        var pids = 0;
        Assert.Equal(OtherStart, CloseRule.Run(reads with { Pid = () => { if (++pids == 2) _list.Add("notepad.exe"); return Mine; } },
            () => _calls.Add("mark"), () => _calls.Add("post")));
        Assert.Equal("start", _calls[^1]);
    }

    [Fact]
    public void AnEmptyListStillNeedsEveryOtherCheck()
    {
        (_list, _names) = (new([]), [null]);
        Check(Asked, Asks);
        _calls.Clear();
        _closing.Clear();
        _start = 8;
        Check(OtherStart, Start1);
        _calls.Clear();
        _pids = [Mine, Mine, Other];
        _start = Start;
        Check(OtherPid, Pid3);
    }

    [Fact]
    public void AThrowAtAnyReadIsARefusal()
    {
        var reads = View2.Split(',');
        for (_throwAt = 0; _throwAt < reads.Length; _throwAt++)
        {
            _calls.Clear();
            Check(Threw, string.Join(",", reads[..(_throwAt + 1)]));
        }
    }

    [Fact]
    public void ARefusalKeepsAnEarlierClosesEntryAsItIs()
    {
        _closing[1] = 1000;
        _pids = [Other];
        Assert.Equal(OtherPid, Run());
        Assert.Equal(1000, Assert.Single(_closing).Value);
    }

    // ── What the owner is told ──

    const string LeaveIt = " Leave its tab and Focus open, and tell me. Don't give it back, close its view or quit Focus.",
        Unsure = "Focus can't confirm that Notes is the same window, so it didn't ask it to close." + LeaveIt,
        OnTheList = "Game is on the Hands off list, so Focus didn't ask it to close.";

    static readonly RefusedClose Notes = new("Notes", OtherPid, false), Game = new("Game", Listed, true);

    [Theory]
    [InlineData(GivenBack)]
    [InlineData(NotInView)]
    [InlineData(NoPid)]
    [InlineData(OtherPid)]
    [InlineData(UnknownName)]
    [InlineData(OtherStart)]
    [InlineData(Threw)]
    [InlineData(Listed)] // only another app, with the same pid, can be listed when the saved name isn't
    public void AnUnconfirmedWindowIsNeverOfferedX(CloseEnd end) =>
        Assert.Equal(Unsure, CloseRule.Message([Notes with { End = end }]));

    [Fact]
    public void AListedNameAloneDoesntConfirmIt() =>
        Assert.Equal(Unsure, CloseRule.Message([Notes with { AppListed = true }]));

    // Even with both names listed, its start time isn't read.
    [Fact]
    public void AListedAppIsNeverOfferedXEither() => Assert.Equal(OnTheList + LeaveIt, CloseRule.Message([Game]));

    [Theory]
    [InlineData("")]
    [InlineData("?")]
    public void AMissingNameIsThisAppAndNeverListed(string app) => Assert.Equal(Unsure.Replace("Notes", "this app"),
        CloseRule.Message([new(app, Listed, CloseRule.AppListed(new(["*", app + ".exe"]), app))]));

    [Fact]
    public void OneMessageCoversEveryRefusal()
    {
        const string many = "Focus didn't ask 3 windows to close. Leave their tabs and Focus open, and tell me.";
        Assert.Null(CloseRule.Message([]));
        Assert.Equal(many, CloseRule.Message([Notes, Notes, Notes]));
        Assert.Equal($"{many} {OnTheList}", CloseRule.Message([Notes, Game, Game with { App = "Second" }]));
        Assert.Equal($"{many} {OnTheList}", CloseRule.Message([Game, Notes, Notes]));
    }

    [Fact]
    public void AMessageFitsInABalloonWithItsClickText()
    {
        var name = new string('x', 200);
        foreach (var r in new[] { Notes, Game })
            foreach (var n in new[] { 1, 50 })
                Assert.InRange(CloseRule.Message([.. Enumerable.Repeat(r with { App = name }, n)])!.Length + " Click to dismiss this.".Length, 1, 255);
    }

    [Theory]
    [InlineData("game", true)] // WindowTab.Process has no ".exe"
    [InlineData("anti.aes", true)]
    [InlineData("notepad", false)]
    [InlineData("?", false)] // its name couldn't be read when it was attached
    public void TheSavedNameIsCheckedWithAndWithoutItsExe(string app, bool listed) =>
        Assert.Equal(listed, CloseRule.AppListed(new(["game.exe", "anti.aes"]), app));

    [Fact]
    public void EachRefusalHasItsOwnLogLine()
    {
        var ends = Enum.GetValues<CloseEnd>().Except([Ready, Asked]).ToList();
        Assert.Equal(ends.Count, ends.Select(CloseRule.LogLine).Distinct().Count());
        Assert.EndsWith(": its process couldn't be found", CloseRule.LogLine(NoPid));
        Assert.EndsWith(": its process isn't the one it was added with", CloseRule.LogLine(OtherPid));
    }

    // ── The calling code, read as text: these tests can't build it ──

    static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");

    static Dictionary<string, string> Source()
    {
        var src = Src();
        var skip = new[] { "bin", "obj" };
        return Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !skip.Contains(Path.GetRelativePath(src, f).Split(Path.DirectorySeparatorChar)[0]))
            .ToDictionary(f => Path.GetRelativePath(src, f), f => File.ReadAllText(f).ReplaceLineEndings("\n"));
    }

    /// A warning sign, not proof: a close sent another way would get past this.
    [Fact]
    public void OnlyCloseAskCanSendAClose()
    {
        var sendApis = new Regex(@"\bPostMessage[AW]?\b|\bSendMessage[AW]?\b|SendMessageCallback|SendNotifyMessage"
            + @"|SendMessageTimeout[AW]?\([^,]+,\s*(0x0*10|16)\b|EndTask|CloseMainWindow|\.Kill\(");
        var closeMsgs = new Regex(@"WM_CLOSE|SC_CLOSE|0xF060");
        var src = Source();
        Assert.Equal(["CloseAsk.Calls.cs"], src.Where(f => sendApis.IsMatch(f.Value)).Select(f => f.Key));
        // ViewWindow.xaml.cs, TaskbarRules.cs, TaskbarTabs.cs, and TaskbarTabsRule.cs only observe/handle incoming closes
        // on Focus's own ViewWindow or taskbar tab proxy windows (never send).
        Assert.Equal(["CloseAsk.Calls.cs", "TaskbarRules.cs", "TaskbarTabs.cs", "TaskbarTabsRule.cs", "ViewWindow.xaml.cs"],
            src.Where(f => closeMsgs.IsMatch(f.Value)).Select(f => f.Key).Order(StringComparer.Ordinal));
        Assert.Equal(1, Regex.Count(src["CloseAsk.Calls.cs"], @"WM_CLOSE, IntPtr\.Zero"));
        Assert.Equal(2, Regex.Count(src["CloseAsk.Calls.cs"], @"PostMessage\(")); // the import, and Calls
        Assert.Equal(["CloseAsk.Calls.cs", "CloseAsk.cs"], // no more parts of it that the checks here would miss
            src.Where(f => Regex.IsMatch(f.Value, @"\bclass CloseAsk\b")).Select(f => f.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CloseAskUsesTheGatedStartTime()
    {
        var (ask, calls) = (Source()["CloseAsk.cs"], Source()["CloseAsk.Calls.cs"]);
        Assert.Contains("CloseTarget Target(WindowTab w) => new(w.Hwnd, w.Saved.Pid, w.Saved.ProcessStart, () => w.GivenBack, w.Process);", ask);
        Assert.Contains("CloseCalls Calls = new(Native.GetPid, HandsOff.LookPid, Native.GetProcessStartTime,", calls);
        Assert.Contains("h => PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero), OfficeDocs.TryCloseWorkbookAsync);", calls);
        Assert.Contains("=>\n        CloseRule.Run(Target(w), inView, () => mark?.Invoke(), Calls);", ask);
        Assert.Contains("=> CloseRule.Check(Target(w), inView, Calls);", ask);
        Assert.DoesNotContain("StartTimeToUndo", ask + calls);
    }

    /// CloseAskTests runs CloseAsk.cs, so every real call must stay out of it, and out of the tests.
    [Fact]
    public void TheTestsNeverCompileCloseAsksRealCalls()
    {
        Assert.DoesNotMatch(@"DllImport|LibraryImport|\bNative\.|\bHandsOff\.", Source()["CloseAsk.cs"]);
        var project = File.ReadAllText(Path.Combine(Src(), "..", "..", "tests", "Focus.Tests", "Focus.Tests.csproj"));
        // Either slash, any case. And no wildcard but Browser's, which could pull CloseAsk.Calls.cs in by another name.
        Assert.Equal(["CloseAsk.cs"], Regex.Matches(project, @"Include=""[^""]*[\\/](CloseAsk[^""]*)""", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value));
        Assert.Equal([@"..\..\src\Focus\Browser\*.cs"], Regex.Matches(project, @"Include=""([^""]*\*[^""]*)""").Select(m => m.Groups[1].Value));
    }

    /// The whole of the red ✕'s code outside RedX, so nothing is added around it. A warning sign, not proof.
    [Fact]
    public void TheRedXLeavesEveryStepToRedX()
    {
        var src = Source();
        Assert.Contains("    void CloseWindow(WindowTab w) => _views.CloseWindow(w, () => Select(w, cause: \"its window is closing\"));\n",
            src["ViewWindow.xaml.cs"]);
        Assert.Contains("""
                public void CloseWindow(WindowTab w, Action show) =>
                    RedX.Close(Held, w, w.Hwnd, w.Process, new(
                        inView => CloseAsk.Check(w, inView), show, (inView, mark) => CloseAsk.Run(w, inView, () => { mark(); ClearCrossClaimForClose(w); }),
                        () => Environment.TickCount64, Store.Log,
                        app => CloseRule.AppListed(Settings.Current.HandsOffApps, app), () => _tray));

                RedXState<Workspace, TabBase> Held => new(Views, v => v.Tabs, _closing, () => Quitting, () => WindowGuard.Releasing);

                bool Holds(Workspace? ws, WindowTab w) => Held.Holds(ws, w);
            """.ReplaceLineEndings("\n"), src["ViewManager.cs"]);
        Assert.Equal(["ViewWindow.xaml.cs"], src.Where(f => f.Value.Contains("_views.CloseWindow(")).Select(f => f.Key));
        Assert.Contains("        list.CloseRequested += CloseWindow;\n", src["ViewWindow.xaml.cs"]); // WireList: every tab list, pane strips too
        Assert.Equal(1, src.Sum(f => Regex.Count(f.Value, @"CloseRequested \+=")));
        Assert.Equal(["ViewManager.cs"], src.Where(f => f.Value.Contains("RedX.Close(")).Select(f => f.Key));
        Assert.Equal(1, Regex.Count(src["ViewManager.cs"], @"_closing\[|RedX\.Close\(")); // RedX alone marks
    }

    /// RedX tells the owner through IBalloons. A warning sign, not proof: nothing here runs Tray or clicks a balloon.
    [Fact]
    public void TheRedXsBalloonIsTheTraysOwnHint()
    {
        var src = Source();
        Assert.Equal(["RedX.cs 2", "Tray.cs 1"], // RedX has the interface and its use, and only Tray implements it
            src.Where(f => f.Value.Contains("IBalloons")).Select(f => $"{f.Key} {Regex.Count(f.Value, "IBalloons")}").Order(StringComparer.Ordinal));
        Assert.Contains("public sealed class Tray : IBalloons, IDisposable\n", src["Tray.cs"]);
        Assert.Contains("\n    Tray? _tray;\n", src["ViewManager.cs"]);
        Assert.Contains("""
                public void Hint(string text)
                {
                    _balloonAction = null;
                    _balloonPrompts = false;
                    if (!_disposed) _icon.ShowBalloonTip(5000, "Focus", text, Forms.ToolTipIcon.Info);
                }
            """.ReplaceLineEndings("\n"), src["Tray.cs"]);
    }
}
