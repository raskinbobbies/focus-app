using FocusApp;
using Xunit;
using static Focus.Tests.RestoreRulesTests;
using static FocusApp.EventRules;

namespace Focus.Tests;

/// What each window event does to what Focus knows. Event handles one as ViewManager.HandleWinEvent does, in its
/// order and with the real EventRules.Decide. ViewManager's own calls aren't covered.
public class WindowAgesTests
{
    readonly WindowAges _ages = new();
    readonly HashSet<string> _classes = ["C"], _exes = new([Exe], StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, ZSeen?> _seen = new(); // Fine if it isn't here
    readonly HashSet<int> _children = [], _childStyle = [];
    readonly List<string> _asked = [];
    string _class = "C";
    string? _exe = Exe;
    bool _timing = true;
    long _now = SelfStart + 1;

    void Event(uint evt, int h)
    {
        _ages.Arrived(evt, h);
        var go = Decide(evt, h, closing: false, (_, _) =>
        {
            if (evt == Create) Assert.Equal((false, null), State(h)); // forgotten before its name is looked up
            return _seen.TryGetValue(h, out var s) ? s : ZSeen.Fine;
        }, w => Asked("child window", (int)w, _children.Contains((int)w)));
        _ages.Decided(evt, h, go);
        if (go == EventGo.Destroyed) _ages.Forget(h);
        if (go == EventGo.Ask && evt == Create)
            _ages.Created(h, _timing, _classes, _exes, w =>
            {
                Assert.Equal((true, null), State(h)); // known before anything else is asked
                return Asked("style", (int)w, _childStyle.Contains((int)w));
            }, w => Asked("class", (int)w, _class), w => Asked("exe", (int)w, _exe), () => _now);
    }

    T Asked<T>(string what, int h, T answer)
    {
        _asked.Add($"{what} {h}");
        return answer;
    }

    (bool Known, long? Made) State(int h) => (_ages.Known(h), _ages.MadeAt(h));

    /// Focus starts with these windows open.
    void Start(params int[] open)
    {
        _ages.Hooked(true);
        _ages.ListOpen(() => open.Select(h => (IntPtr)h));
    }

    /// Whether the window takes its tab by title, its process having started then.
    bool Matches(int h, long start = SelfStart)
    {
        var ask = new Ask { Ages = _ages };
        ask.Add(h).Start = start;
        return Pick(ask, AppMatch.Title, 1, Tab()) == h;
    }

    void MayNotBeAsked(int h, string why)
    {
        if (why == "child") _children.Add(h);
        else _seen[h] = why switch { "unnamed" => ZSeen.Unknown, "listed" => ZSeen.Listed, _ => null };
    }

    [Theory]
    [InlineData(null)] [InlineData("unnamed")] [InlineData("listed")] [InlineData("gone")] [InlineData("child")]
    public void AWindowGoesByItsOwnCreateEventEvenIfItsHandleWasAnothers(string? skipped)
    {
        Start(1, 4);
        Event(Create, 2); // neither 1 nor 2 has its destroy event; 3 is a new handle
        foreach (var h in new[] { 1, 2, 3 })
        {
            if (skipped != null) MayNotBeAsked(h, skipped);
            _asked.Clear();
            _now++;
            Event(Create, h);
            Assert.Equal(skipped == null ? (true, _now) : (false, (long?)null), State(h));
            if (skipped != null) Assert.Equal(skipped == "child" ? [$"child window {h}"] : [], _asked);
            // Its name can be read by now, or it has become a top-level window: too late.
            _seen.Remove(h);
            _children.Remove(h);
            foreach (var evt in new[] { Show, Foreground, MoveSizeEnd, CaptureStart }) Event(evt, h);
            Assert.Equal((skipped == null, true), (Matches(h), Matches(4)));
        }
    }

    [Fact]
    public void ADestroyForgetsAWindowAndAReusedHandleGetsANewTime()
    {
        Start(1, 2);
        Event(Create, 3);
        Event(Destroy, 1);
        Event(Destroy, 3);
        Assert.Equal(((false, null), (true, null), (false, null)), (State(1), State(2), State(3)));
        Event(Show, 1); // still open after its destroy event
        Assert.False(Matches(1));
        Event(Create, 3);
        _now += 5;
        Event(Create, 3);
        Assert.Equal((true, _now), State(3));
        // The time is replaced even without the event that first forgets the old one.
        _ages.Created(3, true, _classes, _exes, _ => false, _ => "C", _ => Exe, () => _now + 7);
        Assert.Equal((true, _now + 7), State(3));
    }

    // A window's destroy event and the next one's create event with its handle were both missed: the gap left.
    [Fact]
    public void MissingBothEventsLeavesAReusedHandleLookingKnown()
    {
        Start(1);
        MayNotBeAsked(1, "unnamed");
        Event(Show, 1);
        Assert.True(Matches(1));
    }

    // What happens between the hooks going in and the list is in events handled after the list.
    [Theory]
    [InlineData("opened", true, "create", true)] [InlineData("opened, unnamed", true, "create", false)]
    [InlineData("opened, event missed", true, "", true)] // the gap left
    [InlineData("closed before the list", false, "destroy", false)] [InlineData("closed after it", true, "destroy", false)]
    [InlineData("opened and closed", false, "create destroy", false)] [InlineData("handle reused", true, "destroy create", true)]
    [InlineData("handle reused, unnamed", true, "destroy create", false)]
    [InlineData("handle reused, destroy missed, unnamed", true, "create", false)]
    public void EventsBetweenTheHooksAndTheListAreHandledAfterIt(string what, bool listed, string events, bool known)
    {
        _ages.Hooked(true);
        if (what.EndsWith("unnamed")) MayNotBeAsked(1, "unnamed");
        _ages.ListOpen(() => listed ? [1, 2] : new IntPtr[] { 2 });
        foreach (var e in events.Split(' ', StringSplitOptions.RemoveEmptyEntries)) Event(e == "create" ? Create : Destroy, 1);
        Assert.Equal((known, true), (State(1).Known, State(2).Known));
    }

    [Fact]
    public void WithoutTheHookNothingIsKnownOrListed()
    {
        _timing = false;
        _ages.Hooked(false);
        _ages.ListOpen(() => throw new InvalidOperationException("listed"));
        Event(Create, 1);
        Assert.False(_ages.Known(1));
        // Installed after a cancelled logoff: new windows are known, but there's still no list.
        _ages.Hooked(true);
        _ages.ListOpen(() => throw new InvalidOperationException("listed"));
        Event(Create, 2);
        Assert.Equal((false, true), (_ages.Known(1), _ages.Known(2)));
        _ages.Hooked(false);
        Assert.False(_ages.Known(2));
    }

    [Fact]
    public void ACancelledLogoffForgetsEverythingAndNothingIsListedAgain()
    {
        _ages.Hooked(true);
        Event(Create, 1);
        _ages.Missed();
        Assert.Equal((false, null), State(1));
        _ages.Hooked(true);
        _ages.ListOpen(() => throw new InvalidOperationException("listed"));
        Event(Show, 1);
        Event(Create, 2);
        Assert.Equal(((false, null), (true, _now)), (State(1), State(2)));

        var other = new WindowAgesTests();
        other.Start(1);
        other._ages.ListOpen(() => throw new InvalidOperationException("listed"));
        Assert.True(other.Matches(1));
        other._ages.Missed();
        Assert.False(other.Matches(1));
    }

    // Nothing is timed after a hidden start (before or after its first open), with no greyed tabs at start, or once
    // the watch ends. Windows opened before or since then match as before, by their process's start.
    [Theory]
    [InlineData(0, true)] [InlineData(180 * Sec, true)] [InlineData(180 * Sec + 1, false)]
    public void WhileNothingIsTimedWindowsStayKnownAndCanMatch(long afterFocus, bool matches)
    {
        Start(1);
        Event(Create, 2);
        Assert.Equal((true, _now), State(2));
        _ages.ForgetTimes(); // the watch or Start ended
        _timing = false;
        _asked.Clear();
        Event(Create, 3);
        MayNotBeAsked(4, "unnamed");
        Event(Create, 4);
        Assert.Equal(["child window 3"], _asked); // nothing more is asked
        foreach (var h in new[] { 1, 2, 3 })
        {
            Assert.Equal((true, null), State(h));
            Assert.Equal(matches, Matches(h, SelfStart + afterFocus));
        }
        Assert.False(Matches(4, SelfStart + afterFocus));
    }

    [Theory]
    [InlineData("style", true)] [InlineData("class", true)] [InlineData("exe", true)]
    [InlineData("no exe", false)] // it may be a tab's app's
    public void OnlyAWindowATabCouldWantIsTimed(string not, bool known)
    {
        Start();
        if (not == "style") _childStyle.Add(1);
        (_class, _exe) = (not == "class" ? "c" : "C", not == "exe" ? @"D:\app.exe" : not == "no exe" ? null : Exe);
        Event(Create, 1);
        Assert.Equal((known, null), State(1));
        string[] all = ["child window 1", "style 1", "class 1", "exe 1"];
        Assert.Equal(all.TakeWhile(a => a != $"{not} 1").Append(not == "no exe" ? null : $"{not} 1").OfType<string>(), _asked);
        Assert.Equal(known, Matches(1));
    }

    [Fact]
    public void AtTheKnownLimitOnlyTheNewWindowIsKnown()
    {
        const int max = 10_000;
        Start(Enumerable.Range(1, max - 2).ToArray());
        Event(Create, max - 1);
        _timing = false;
        Event(Create, max); // it's full now
        Assert.Equal(((true, null), (true, _now)), (State(1), State(max - 1)));
        Event(Create, 1); // a reused handle isn't a new entry
        _ages.Decided(Create, 1, EventGo.Ask); // nor one that's still there
        MayNotBeAsked(max + 1, "unnamed"); // nor is a window that isn't added
        Event(Create, max + 1);
        Assert.True(_ages.Known(2));
        Event(Create, max + 2);
        Assert.Equal(1, Enumerable.Range(1, max + 2).Count(h => _ages.Known(h)));
        Assert.Equal((true, null), State(max + 2));
        Assert.Equal((false, _now), State(max - 1)); // Start needs its time, but that doesn't make it known
        Assert.False(Matches(max - 1));
        Event(Create, max - 1);
    }

    [Fact]
    public void AtTheTimesLimitEveryTimedWindowIsForgottenButNotTheNewOne()
    {
        const int timed = 1_001;
        Start(5000);
        for (var h = 1; h <= timed; h++) Event(Create, h);
        Event(Create, 7); // a reused handle isn't a new entry
        _class = "c";
        Event(Create, 6000); // nor is a window that isn't timed
        _class = "C";
        Assert.All(Enumerable.Range(1, timed), h => Assert.Equal((true, _now), State(h)));
        Event(Create, 7000);
        Assert.All(Enumerable.Range(1, timed), h => Assert.Equal((false, null), State(h)));
        Assert.Equal(((true, _now), (true, null), (true, null)), (State(7000), State(5000), State(6000)));
        Assert.Equal((false, true), (Matches(1), Matches(5000))); // not by its process's start alone
    }

    [Fact]
    public void AClockSetBackNeverMatchesAWindowByItsProcessAlone()
    {
        Start();
        Event(Create, 1);
        Assert.True(Matches(1, _now));
        Assert.False(Matches(1, _now + 1)); // its process seems to have started after it was made
        _now = SelfStart - 60 * Sec;
        Event(Create, 2);
        Assert.Equal((true, _now), State(2));
        Assert.False(Matches(2));
    }
}
