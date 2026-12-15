using FocusApp;
using Xunit;
using static FocusApp.MoveSeen;

namespace Focus.Tests;

/// Decision 18 for moves and take-backs. The reads are fakes, each logged by its letter: pid, name (Look), start
/// time and owner.
public class MoveCheckTests
{
    const uint Held = 50, Other = 60;

    string _reads = "";
    readonly List<uint> _pids = [];   // what each pid read gives, then Held
    readonly List<ZSeen?> _names = []; // and each look, then Fine
    readonly List<(uint, uint, long)> _looked = [];
    readonly List<uint> _started = [];
    bool _ours = true;

    MoveSeen Check(long saved = 7, long now = 7, uint savedPid = Held)
    {
        (_reads, int pid, int name) = ("", 0, 0);
        return MoveCheck.Check(savedPid, saved,
            () => { _reads += "P"; return pid < _pids.Count ? _pids[pid++] : Held; },
            (p, held, age) => { _reads += "L"; _looked.Add((p, held, age)); return name < _names.Count ? _names[name++] : ZSeen.Fine; },
            p => { _reads += "S"; _started.Add(p); return now; },
            () => { _reads += "O"; return _ours; });
    }

    void Expect(MoveSeen seen, string reads, MoveSeen got) => Assert.Equal((seen, reads), (got, _reads));

    [Theory]
    [InlineData(7, 7, true, Same, "PLPSP")]
    [InlineData(0, 0, false, Same, "PLPSP")] // both missing, as today: its owner isn't asked
    [InlineData(7, 8, true, Unsure, "PLPS")]
    [InlineData(7, 0, true, Same, "PLPSPLPOP")]
    [InlineData(0, 7, true, Same, "PLPSPLPOP")]
    [InlineData(7, 0, false, Unsure, "PLPSPLPO")]
    [InlineData(0, 7, false, Unsure, "PLPSPLPO")]
    public void StartTimes(long saved, long now, bool ours, MoveSeen seen, string reads)
    {
        _ours = ours;
        Expect(seen, reads, Check(saved, now));
    }

    [Fact]
    public void EveryLookUsesTheSavedPidAndANewName()
    {
        Check(saved: 7, now: 0);
        Assert.Equal([(Held, Held, 0L), (Held, Held, 0L)], _looked);
        Assert.Equal([Held], _started);
    }

    [Theory]
    [InlineData(0u, 0u)] // no saved pid
    [InlineData(0u, Other)]
    [InlineData(Held, Other)] // an empty list says Fine, even for the wrong pid
    [InlineData(Held, 0u)] // gone, or so it seems: still only Unsure
    public void ThePidsAreComparedBeforeTheName(uint saved, uint now)
    {
        _pids.Add(now);
        Expect(Unsure, "P", Check(savedPid: saved));
    }

    [Theory]
    [InlineData(1, "PLP")]
    [InlineData(2, "PLPSP")]
    [InlineData(3, "PLPSPLP")]
    [InlineData(4, "PLPSPLPOP")]
    public void APidThatChangesAtAnyStepIsUnsure(int held, string reads)
    {
        foreach (var now in new[] { Other, 0u })
        {
            _pids.Clear();
            _pids.AddRange(Enumerable.Repeat(Held, held).Append(now)); // even if it changes back afterwards
            Expect(Unsure, reads, Check(saved: 7, now: 0));
        }
        _pids.Clear();
        _pids.AddRange([Held, Held, Other]); // the last read when the start times match, too
        Expect(Unsure, "PLPSP", Check());
    }

    [Fact]
    public void OnlyANameThatMayBeAskedGoesOnBothTimes()
    {
        foreach (var (name, seen) in new (ZSeen?, MoveSeen)[] { (ZSeen.Listed, Listed), (ZSeen.Unknown, Unsure), (null, Unsure) })
        {
            _names.Clear();
            _names.Add(name);
            Expect(seen, "PL", Check());
            _names.Insert(0, ZSeen.Fine);
            Expect(seen, "PLPSPL", Check(saved: 7, now: 0)); // changed since the first: its owner isn't asked
        }
        _names.Clear();
        _names.AddRange([ZSeen.HeldUnknown, ZSeen.HeldUnknown]);
        Expect(Same, "PLPSPLPOP", Check(saved: 7, now: 0));
    }

    static readonly string LongName = new('a', 251);

    [Theory]
    [InlineData(Listed, "Game", "Game is on the Hands off list")]
    [InlineData(Listed, "BlackCipher.aes", "BlackCipher.aes is on the Hands off list")] // only .exe is left off a saved name
    [InlineData(Listed, "Notepad", "Focus can't confirm that Notepad is the same window")] // only its pid's name now is listed
    [InlineData(Unsure, "Game", "Focus can't confirm that Game is the same window")]
    [InlineData(Unsure, "Notepad", "Focus can't confirm that Notepad is the same window")]
    [InlineData(Listed, "?", "Focus can't confirm that this app is the same window")]
    [InlineData(Unsure, "?", "Focus can't confirm that this app is the same window")]
    [InlineData(Listed, "", "Focus can't confirm that this app is the same window")]
    [InlineData(Unsure, "", "Focus can't confirm that this app is the same window")]
    public void NoMessageSuggestsGivingItBack(MoveSeen why, string app, string start) =>
        Assert.Equal(start + ", so nothing was moved. Leave its tab and Focus open, and tell me. Don't give it back, close its view or quit Focus.",
            MoveCheck.Message(why, app, new(["game.exe", "BlackCipher.aes", "?.exe", ".exe"])));

    [Fact]
    public void ALongNameIsCutOnlyAfterTheListIsChecked()
    {
        var list = new HandsOffList([LongName + ".exe"]);
        Assert.StartsWith($"{LongName[..29]}… is on the Hands off list,", MoveCheck.Message(Listed, LongName, list));
        Assert.StartsWith($"Focus can't confirm that {LongName[..29]}… is", MoveCheck.Message(Unsure, LongName, list));
        Assert.Contains($" {LongName[..29]}… is", MoveCheck.Message(Unsure, LongName[..31], list));
        Assert.Contains($" {LongName[..30]} is", MoveCheck.Message(Unsure, LongName[..30], list)); // short enough
        foreach (var why in new[] { Listed, Unsure })
            Assert.InRange(MoveCheck.Message(why, LongName, list).Length, 1, 255);
    }

    // MoveReads, built with the fakes below and the real name cache and rules.

    MoveSeen Read(long savedStart = 7) => MoveReads.Check(1, Held, savedStart);

    [Fact]
    public void ANameFromBeforeThePidWasReusedIsntUsed()
    {
        Fakes.Reset("notepad.exe");
        Assert.Equal(ZSeen.Fine, HandsOff.LookPid(Held, Held)); // in the cache now, and not yet too old by default
        Fakes.Name = "game.exe";
        Assert.Equal(ZSeen.Fine, HandsOff.LookPid(Held, Held));
        Assert.Equal((Listed, "P"), (Read(), Fakes.Reads));
    }

    [Fact]
    public void AnAppListedAfterItsNameCheck()
    {
        // Both start times are known, so its owner isn't asked.
        Fakes.Reset("notepad.exe", listAtPidRead: 2);
        Assert.Equal((Same, "PPSP"), (Read(), Fakes.Reads));
        // Only the saved one is missing: the second name check stops it. Read gated, both would look missing.
        Fakes.Reset("notepad.exe", listAtPidRead: 2);
        Assert.Equal((Listed, "PPSP"), (Read(savedStart: 0), Fakes.Reads));
    }

    [Fact]
    public void UnknownNamesAndAnEmptyList()
    {
        Fakes.Reset(null);
        Assert.Equal((Same, "PPSP"), (Read(), Fakes.Reads)); // held, with its saved pid
        Fakes.Reset(null);
        Assert.Equal((Same, "PPSPPOP"), (Read(savedStart: 0), Fakes.Reads));
        foreach (var name in new[] { "notepad.exe", null })
        {
            Fakes.Reset(name);
            (Fakes.List, Fakes.Pid) = (new([]), Other);
            Assert.Equal((Unsure, "P"), (Read(), Fakes.Reads));
        }
    }

    // MoveGate.

    sealed record Win(MoveSeen Seen = Same, bool Released = false, bool GivenBack = false);

    string Run(out (Win Window, MoveSeen Why)? refused, params Win[] windows)
    {
        var log = "";
        refused = MoveGate.Run(windows, w => (w.Released, w.GivenBack), w => { log += "c"; return w.Seen; }, () => log += "M");
        return log;
    }

    [Fact]
    public void EveryWindowIsCheckedThenTheChangeRunsOnce()
    {
        Assert.Equal("cccM", Run(out var refused, new(), new(), new()));
        Assert.Null(refused);
        Assert.Equal("M", Run(out refused)); // no app windows: pages and greyed tabs still move
        Assert.Null(refused);
    }

    [Theory]
    [InlineData(Listed)]
    [InlineData(Unsure)]
    public void OneBadWindowStopsTheWholeMove(MoveSeen why)
    {
        for (var bad = 0; bad < 3; bad++)
        {
            var windows = Enumerable.Range(0, 3).Select(i => new Win(i == bad ? why : Same)).ToArray();
            Assert.Equal(new string('c', bad + 1), Run(out var refused, windows)); // never an M
            Assert.Same(windows[bad], refused!.Value.Window);
            Assert.Equal(why, refused.Value.Why);
        }
    }

    [Fact]
    public void AMoveSkipsWindowsThatRehostDoesntWriteTo()
    {
        Assert.Equal("cM", Run(out var refused, new(Unsure, Released: true, GivenBack: true), new(), new(Unsure, GivenBack: true)));
        Assert.Null(refused);
    }

    /// Each step's letter: held, state, in view, check, owner (its read and write), skipped.
    static (HelperStatus, string) TakeBack(Win w, bool inView = true, HelperStatus reply = HelperStatus.Ok)
    {
        var log = "";
        var status = MoveGate.TakeBack(reply, () => log += "h", () => { log += "s"; return (w.Released, w.GivenBack); },
            () => { log += "v"; return inView; }, () => { log += "c"; return w.Seen; }, () => log += "O", why => log += $"-{why}");
        return (status, log);
    }

    [Fact]
    public void ATakeBackSetsTheOwnerOnlyIfEveryCheckPasses()
    {
        Assert.Equal((HelperStatus.Ok, "hsvcO"), TakeBack(new()));
        // Skipped: still Ok, and always held first, so a listed app can still be given back.
        Assert.Equal((HelperStatus.Ok, "hs-given back"), TakeBack(new(GivenBack: true)));
        Assert.Equal((HelperStatus.Ok, "hs-given back"), TakeBack(new(Released: true)));
        Assert.Equal((HelperStatus.Ok, "hsv-its tab has left the view"), TakeBack(new(), inView: false));
        Assert.Equal((HelperStatus.Ok, "hsvc-Listed"), TakeBack(new(Listed)));
        Assert.Equal((HelperStatus.Ok, "hsvc-Unsure"), TakeBack(new(Unsure)));
    }

    [Fact]
    public void ATakeBackTheHelperRefusedChangesNothing()
    {
        foreach (var s in Enum.GetValues<HelperStatus>().Where(s => s != HelperStatus.Ok))
            Assert.Equal((s, ""), TakeBack(new(), reply: s));
    }
}
