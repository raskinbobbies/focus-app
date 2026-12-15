namespace FocusApp;

/// When the email panel hides by itself (Decision 1, changed 2026-11-27, owner): once nothing has held it
/// open for 2 s. The pointer on the panel, a menu opened from it, a mouse button pressed in it and still
/// down (a drag), or keyboard focus brought in with F6 hold it; "Keep email panel open" turns it off.
/// Only the panel itself counts as its area, not the button that opened it.
public static class MailAutoHide
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(2);
    /// How often to look again while something other than a known pointer-over holds it open.
    public static readonly TimeSpan Recheck = TimeSpan.FromMilliseconds(500);

    /// Something holds the panel open right now: the countdown starts again from here.
    public static bool Holds(bool pointerIn, bool menuOpen, bool pressed, bool keyboard) =>
        pointerIn || menuOpen || pressed || keyboard;

    /// outFor: how long nothing has held it open.
    public static bool ShouldHide(bool pinned, bool pointerIn, bool menuOpen, bool pressed, bool keyboard, TimeSpan outFor) =>
        !pinned && !Holds(pointerIn, menuOpen, pressed, keyboard) && outFor >= Delay;

    /// "Keep email panel open" was just turned on or off while the panel is shown (or not). On: the countdown
    /// stops, wherever it got to. Off: a fresh countdown starts, as if the pointer had just left it (the
    /// pointer is on the settings page; a tick that finds it on the panel stops it). Hidden: nothing to do.
    public static PinChange OnPinChanged(bool pinned, bool shown) =>
        !shown ? PinChange.Nothing : pinned ? PinChange.StopCountdown : PinChange.StartCountdown;

    /// When to look next: null to stop looking (pinned), Recheck while something holds it, else the rest of the delay.
    public static TimeSpan? NextCheck(bool pinned, bool held, TimeSpan outFor)
    {
        if (pinned) return null;
        if (held) return Recheck;
        var rest = Delay - outFor;
        return rest > TimeSpan.FromMilliseconds(10) ? rest : TimeSpan.FromMilliseconds(10);
    }
}

public enum PinChange { Nothing, StopCountdown, StartCountdown }
