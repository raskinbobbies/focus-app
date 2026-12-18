using FocusApp;
using Xunit;
using static FocusApp.EventRules;

namespace Focus.Tests;

/// Decision 18 for window events. Seen uses the real rule (ZRules.Seen) on made-up pids, names and saved pids, as
/// ViewManager.Seen does. Every window lookup goes through Ask, which fails the test for a window that may not be asked.
public class EventRulesTests
{
    const uint Self = 1, App = 50, GamePid = 60, NoName = 70;

    // Held: in _attached. HeldReused and HeldUnknownReused: still in it, but a game, or an unknown app, has the handle.
    static readonly IntPtr Ordinary = 2, Game = 3, Unknown = 4, Gone = 5, Focus = 6, Child = 7, Held = 8, HeldNoName = 9,
        HeldReused = 10, HeldUnknownReused = 11, HeldListed = 12, HeldConsole = 13, HeldGone = 14;

    static readonly Dictionary<IntPtr, uint> Pids = new()
    {
        [Ordinary] = App, [Game] = GamePid, [Unknown] = NoName, [Focus] = Self, [Child] = App, [Held] = App, [HeldNoName] = NoName,
        [HeldReused] = GamePid, [HeldUnknownReused] = NoName, [HeldListed] = GamePid, [HeldConsole] = App,
    };
    static readonly Dictionary<IntPtr, uint> Saved = new()
    {
        [Held] = App, [HeldNoName] = NoName, [HeldReused] = App, [HeldUnknownReused] = App, [HeldListed] = GamePid,
        [HeldConsole] = 51, // its pid changed while it was open
        [HeldGone] = App,
    };
    static readonly HandsOffList List = new(["game.exe"]);

    long _age;
    readonly List<string> _asked = [];

    static ZSeen? Look(IntPtr h) => Pids.GetValueOrDefault(h) switch
    {
        0 => null,
        Self => ZSeen.Fine,
        var pid => ZRules.Seen(List, pid == GamePid ? "game.exe" : pid == App ? "notepad.exe" : null, pid, Saved.GetValueOrDefault(h)),
    };

    ZSeen? Seen(IntPtr h, long age)
    {
        _age = age;
        _asked.Add("name");
        return Look(h);
    }

    /// Each window lookup.
    bool Ask(IntPtr h, bool answer)
    {
        Assert.True(h == Ordinary || h == Focus || h == Child || h == Held || h == HeldNoName || h == HeldConsole, $"asked window {h}");
        _asked.Add("window");
        return answer;
    }

    EventGo Go(uint evt, IntPtr h, bool closing = true, bool attached = true) => Decide(evt, h, closing, Seen, x => Ask(x, x == Child), attached);

    public static TheoryData<int> MayNotBeAsked =>
        [(int)Game, (int)Unknown, (int)Gone, (int)HeldReused, (int)HeldUnknownReused, (int)HeldListed, (int)HeldGone];
    public static TheoryData<int> MayBeAsked => [(int)Ordinary, (int)Focus, (int)Held, (int)HeldNoName, (int)HeldConsole];

    [Theory]
    [MemberData(nameof(MayNotBeAsked))]
    public void ABlockedWindowIsNeverAskedAnything(int h)
    {
        foreach (var evt in new[] { CaptureStart, MoveSizeStart, Create, Show, Hide, NameChange }) Assert.Equal(EventGo.Skip, Go(evt, h));
        Assert.Equal(EventGo.Front, Go(Foreground, h)); // it's still noted as the one in front
        Assert.Equal(EventGo.DragOver, Go(MoveSizeEnd, h)); // Focus's drag of it ends, so the strip can't stay up
        Assert.Equal(Enumerable.Repeat("name", 8), _asked);
    }

    [Theory]
    [MemberData(nameof(MayBeAsked))]
    public void AnyOtherWindowIsHandledOnceItsNameIsRead(int h)
    {
        foreach (var evt in new[] { Foreground, CaptureStart, MoveSizeStart, MoveSizeEnd, NameChange })
        {
            _asked.Clear();
            Assert.Equal(EventGo.Ask, Go(evt, h));
            Assert.Equal(["name"], _asked);
        }
        foreach (var evt in new[] { Create, Show, Hide })
        {
            _asked.Clear();
            Assert.Equal(EventGo.Ask, Go(evt, h));
            Assert.Equal(["name", "window"], _asked); // the name comes first
        }
    }

    [Theory]
    [MemberData(nameof(MayNotBeAsked))]
    [MemberData(nameof(MayBeAsked))]
    [InlineData(7)] // Child
    public void ADestroyAlwaysClearsTheListsAndAsksNothing(int h)
    {
        Assert.Equal(EventGo.Destroyed, Go(Destroy, h));
        Assert.Equal(EventGo.Destroyed, Go(Destroy, h, closing: false));
        Assert.Empty(_asked);
    }

    [Fact]
    public void AHideNeedsAPendingClose()
    {
        foreach (var h in new[] { Game, Ordinary, Held, Child, HeldReused }) Assert.Equal(EventGo.Skip, Go(Hide, h, closing: false));
        Assert.Empty(_asked);
        foreach (var evt in new[] { Foreground, CaptureStart, MoveSizeStart, MoveSizeEnd, Create, Show, NameChange })
            Assert.Equal(EventGo.Ask, Go(evt, Held, closing: false));
    }

    [Fact]
    public void ANameChangeNeedsAnAttachedWindow_AndChecksHandsOffWhenAttached()
    {
        foreach (var h in new[] { Game, Ordinary, Held, Child, HeldReused, Unknown })
            Assert.Equal(EventGo.Skip, Go(NameChange, h, attached: false));
        Assert.Empty(_asked); // zero lookups for non-attached windows

        Assert.Equal(EventGo.Skip, Go(NameChange, HeldReused, attached: true)); // reused by Hands off game
        Assert.Equal(["name"], _asked);

        _asked.Clear();
        Assert.Equal(EventGo.Ask, Go(NameChange, Held, attached: true));
        Assert.Equal(["name"], _asked);
    }

    [Fact]
    public void AChildWindowsCreateShowAndHideAreDroppedButNotItsMouseCapture()
    {
        foreach (var evt in new[] { Create, Show, Hide }) Assert.Equal(EventGo.Skip, Go(evt, Child));
        Assert.Equal(EventGo.Ask, Go(CaptureStart, Child));
    }

    [Theory]
    [InlineData(Create, ExeNameCache.NewWindowAgeMs)]
    [InlineData(Show, ExeNameCache.NewWindowAgeMs)]
    [InlineData(Hide, ExeNameCache.MaxAgeMs)]
    [InlineData(NameChange, ExeNameCache.MaxAgeMs)]
    [InlineData(Foreground, ExeNameCache.MaxAgeMs)]
    [InlineData(CaptureStart, ExeNameCache.MaxAgeMs)]
    [InlineData(MoveSizeEnd, ExeNameCache.MaxAgeMs)]
    public void OnlyANewWindowNeedsAYoungerName(uint evt, long age)
    {
        Go(evt, Ordinary);
        Assert.Equal(age, _age);
    }

    [Theory]
    [InlineData(8, 0, 0, true)]
    [InlineData(8, -4, 0, false)] // OBJID_CLIENT
    [InlineData(8, -8, 0, false)] // OBJID_CARET
    [InlineData(8, 0, 1, false)] // an accessible child: its event has its top-level window's handle
    [InlineData(0, 0, 0, false)]
    public void OnlyAWindowsOwnEventsCount(int hwnd, int idObject, int idChild, bool counts) =>
        Assert.Equal(counts, OfWindow(hwnd, idObject, idChild));

    [Fact]
    public void AWindowIsCheckedAgainAfterEachWait()
    {
        var h = (IntPtr)20;
        ZSeen? now = ZSeen.Fine;
        var live = true;
        bool Still() => StillThere(h, 123, (x, age) =>
        {
            Assert.Equal(h, x);
            Assert.Equal(123, age);
            return now;
        }, _ => now is ZSeen.Fine or ZSeen.HeldUnknown ? live : throw new InvalidOperationException("asked"));
        Assert.True(Still());
        now = ZSeen.HeldUnknown;
        Assert.True(Still());
        foreach (var blocked in new ZSeen?[] { ZSeen.Listed, ZSeen.Unknown, null })
        {
            now = blocked;
            Assert.False(Still()); // its handle was reused during the wait, or it was listed
        }
        (now, live) = (ZSeen.Fine, false);
        Assert.False(Still());
    }

    [Theory]
    [InlineData(8, RecordGo.Remove)] // Held
    [InlineData(9, RecordGo.Remove)] // HeldNoName
    [InlineData(13, RecordGo.Remove)] // HeldConsole: another pid, but Remove checks whether it's still open
    [InlineData(14, RecordGo.RemoveGone)] // HeldGone
    [InlineData(10, RecordGo.Keep)] // HeldReused: another pid alone doesn't prove it has gone
    [InlineData(11, RecordGo.Keep)] // HeldUnknownReused
    [InlineData(12, RecordGo.Keep)] // HeldListed: maybe still open
    public void ADestroyedWindowsRecordOnlyGoesWithoutAskingIfNoWindowHasItsHandle(int h, RecordGo frameOff)
    {
        Assert.Equal(frameOff, Record(true, () => Look(h)));
        Assert.Equal(RecordGo.Remove, Record(false, () => throw new InvalidOperationException("looked up"))); // asks nothing
    }
}
