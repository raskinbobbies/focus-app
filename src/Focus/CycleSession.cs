namespace FocusApp;

/// The quick switcher's open/step/commit/close state (pure, unit-tested): when Alt can be read, when an
/// unreadable Alt counts as a tap, and when a switcher that hasn't closed counts as stuck. QuickSwitcher
/// feeds it events and does what it says. Alt's state and the clock are injected for the tests.
/// It is either a cycle (Alt+` held: letting go of Alt switches) or the search (Searching: Alt's release
/// means nothing). A cycle turns into the search when something is typed (StartSearch), never back.
public sealed class CycleSession
{
    public enum Tick { Wait, Released, TapFallback, StaleFallback }

    /// Alt unreadable this long since the last press (and no foreground): switch as a tap.
    public const int UnknownMs = 1000;
    /// A switcher inside Pick longer than this counts as stuck.
    public const int StuckMs = 500;
    /// Alt unconfirmed (AltStale) this long since the last press, with no key-up seen, once the list is
    /// showing: switch as a tap.
    public const int StaleMs = 1500;
    /// The same before the list has shown: nothing proves Alt is held beyond the first press, so a quick
    /// tap over an elevated window switches after a short pause. A second press shows the list (and so
    /// moves to StaleMs); a reading of down ends AltStale.
    public const int QuickStaleMs = 350;

    readonly Func<bool> _altDown;
    readonly Func<long> _now;
    long _unknownSince, _closingSince;

    public CycleSession(bool altUnknown, Func<bool> altDown, Func<long> now, bool altStale = false,
        bool search = false)
    {
        Searching = search;
        AltUnknown = altUnknown;
        AltStale = altUnknown || altStale;
        _altDown = altDown;
        _now = now;
        OpenedAt = _unknownSince = now();
    }

    /// Opened over an elevated window: Windows reads Alt as up until the switcher has the foreground
    /// (UIPI), so Alt isn't read before then.
    public bool AltUnknown { get; private set; }
    /// Alt reads up, but it went down while an elevated window had the keyboard, so Windows never told
    /// Focus (ViewCyclePress.AltAt.Unconfirmed): an up means nothing. Opened over an elevated window
    /// counts too. A reading of down ends it; the hook's key-up, or StaleLimitMs after the last press,
    /// ends the cycle.
    public bool AltStale { get; private set; }
    public long OpenedAt { get; }
    /// Closing (a pick, Esc, a click outside) or closed.
    public bool Closing { get; private set; }
    public bool Closed { get; private set; }
    /// Running the picked row: a WM_HOTKEY handled in a nested message pump lands here.
    public bool InPick { get; private set; }
    /// The list has been shown (RevealMs with Alt held, or a second press).
    public bool Shown { get; private set; }
    public long Age => _now() - OpenedAt;
    /// The search: opened as one (Ctrl+Alt+Space), or a cycle in which something was typed.
    public bool Searching { get; private set; }
    /// Searching, and Alt hasn't been let go since the cycle: keys still come as Alt+key, without text.
    public bool AltHeld { get; private set; }
    /// An Alt+` press moves this switcher's highlight. Once Alt was let go in the search, a press starts a
    /// new cycle instead.
    public bool Stepping => !Searching || AltHeld;

    /// The hook's Alt release waits behind keys already in the queue, but at most this long.
    public const int ReleaseLimitMs = 250;
    int _release; // the number of the last release the hook reported
    uint _releasedAt;

    /// The hook reported Alt let go, and that isn't handled yet.
    public bool ReleasePending { get; private set; }

    /// The hook saw Alt let go at time (Windows' message clock): a number to handle that release by
    /// (TakeRelease). Null when closing, or when an earlier one still waits: that one ends the hold.
    public int? ReleaseSeen(uint time)
    {
        if (Closing || ReleasePending) return null;
        ReleasePending = true;
        _releasedAt = time;
        return ++_release;
    }

    /// Release number n's turn came, or its limit: true to handle it now. False when it was handled
    /// already, so a late limit never ends a later hold.
    public bool TakeRelease(int n) => n == _release && TakeRelease();

    /// A hotkey pressed at time is about to run: true when a waiting release came first and must be
    /// handled before it. A release after the press keeps waiting: the press belongs to that hold. Same
    /// time (the clock ticks every 16 ms): nobody lets go and presses again that fast, so the press was first.
    public bool TakeReleaseBefore(uint time) => unchecked((int)(time - _releasedAt)) > 0 && TakeRelease();

    /// The hook's Esc is about to run (it and the release come from the hook in order): true when a
    /// waiting release must be handled before it.
    public bool TakeRelease()
    {
        var waiting = ReleasePending && !Closing;
        ReleasePending = false;
        return waiting;
    }

    /// The hook stays only while Alt is held from the cycle: for its release, and so that Esc isn't
    /// Windows' Alt+Esc. Never while closing, or once Alt was let go in the search.
    public bool KeepsHook => !Closing && Stepping;

    /// A character or Space typed in the cycle: true when it is now the search, so Alt's release no longer
    /// switches. active: the switcher has the foreground; withAlt: Windows sent the key as Alt+key. Not
    /// while Alt can't be read, or reads up and that can't be trusted: the key may belong to a tap that
    /// ended over the elevated window. A trusted up is fine: Alt was let go after this key, and its key-up
    /// is still on its way. space: the key was Space (SpaceHeld).
    public bool StartSearch(bool active, bool withAlt, bool space = false)
    {
        if (Closing || Searching || !active || !withAlt || AltUnknown) return false;
        if (!ReadAlt() && AltStale) return false;
        SpaceHeld = space;
        return Searching = AltHeld = true;
    }

    /// The Space that started the search is still down, so Space types nothing, even after Alt is let go.
    /// Only its own key-up (SpaceUp) ends that. Not a key-down that isn't a repeat: WPF forgets the last key
    /// on any key-up (Alt's, `'s), so the held Space's next repeat looks like a new press.
    public bool SpaceHeld { get; private set; }
    public void SpaceUp() => SpaceHeld = false;

    /// Alt was let go (the hook, the key-up message or a trusted reading): true when that ends the cycle.
    /// In the search it only ends AltHeld. Either way a release that was waiting is handled.
    public bool AltUp()
    {
        ReleasePending = false;
        AltHeld = false;
        return !Closing && !Searching;
    }

    /// The reveal timer may show the list: Alt can be read, and a reading of down can be trusted to
    /// mean held. While AltStale only a second press (Step) shows it, so a quick tap never flashes it.
    public bool RevealOnTimer => !AltUnknown && !AltStale;

    public void MarkShown() => Shown = true;

    /// How long after the last press an unconfirmed Alt counts as a tap (OnTick).
    public int StaleLimitMs => Shown ? StaleMs : QuickStaleMs;

    /// Alt can be read and is up, and that can be trusted: the tap is over.
    public bool ReadsLetGo => !AltUnknown && !ReadAlt() && !AltStale;

    bool ReadAlt()
    {
        var down = _altDown();
        if (down) AltStale = false; // Windows has passed Focus an Alt event: the reading is live
        return down;
    }

    /// The switcher got the foreground: Alt can be read from here. Null when that changes nothing
    /// (Alt was readable already, or it is closing); otherwise whether Alt is held (false: a tap). An up
    /// while AltStale counts as held: the press itself said Alt was down.
    public bool? Activated()
    {
        if (!AltUnknown || Closing) return null;
        AltUnknown = false;
        return ReadAlt() || AltStale;
    }

    /// Another Alt+` press: Alt is down (the press says so), so the "never got the foreground" clock
    /// starts again. False when closing (the press does nothing).
    public bool Step()
    {
        if (Closing) return false;
        _unknownSince = _now();
        return true;
    }

    /// The AltCheckMs tick. While Alt can't be read, wait for the foreground; UnknownMs without it since
    /// the last press counts as a tap (the hook can't see the key-up either, so nothing else would end it).
    /// While AltStale, only a reading of down is believed; StaleLimitMs since the last press with neither
    /// counts as a tap (Alt was let go while the elevated window still had the keyboard). In the search it
    /// never ends anything; it only notices a key-up the window missed (AltHeld).
    public Tick OnTick()
    {
        if (Closing) return Tick.Wait;
        if (Searching)
        {
            if (AltHeld && !ReadAlt()) AltHeld = false;
            return Tick.Wait;
        }
        if (AltUnknown)
        {
            if (_now() - _unknownSince < UnknownMs) return Tick.Wait;
            AltUnknown = false;
            return Tick.TapFallback;
        }
        if (ReadAlt()) return Tick.Wait;
        if (!AltStale) return Tick.Released;
        if (_now() - _unknownSince < StaleLimitMs) return Tick.Wait;
        AltStale = false;
        return Tick.StaleFallback;
    }

    /// Starts closing; false if it already was.
    public bool BeginClose()
    {
        if (Closing) return false;
        Closing = true;
        _closingSince = _now();
        return true;
    }

    /// Starts running the picked row; false if already closing.
    public bool BeginPick()
    {
        if (!BeginClose()) return false;
        InPick = true;
        return true;
    }

    public void EndPick() => InPick = false;

    public void MarkClosed() { Closing = true; Closed = true; InPick = false; }

    /// Closing but still referenced, so it would swallow every later press. Not while it runs a pick
    /// (a hotkey in a nested message pump), unless that pick has taken StuckMs.
    public bool Stuck => Closing && (!InPick || _now() - _closingSince >= StuckMs);
}
