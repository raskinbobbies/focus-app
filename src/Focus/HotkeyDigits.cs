namespace FocusApp;

/// Which Ctrl+Alt hotkeys (Hotkeys: the digits, Space, G) change when the installed keyboard layouts do. Ctrl+Alt is
/// AltGr on many layouts: a key whose AltGr combination types a character in any installed layout is
/// given up (taking it would stop every app from typing it), and one that no longer types anything is
/// taken. Pure, unit-tested.
public static class HotkeyDigits
{
    /// taken: the digits registered or waiting for another app to let them go; types(d): AltGr+d types
    /// something in an installed layout.
    public static (List<uint> GiveUp, List<uint> Take) Plan(IReadOnlySet<uint> taken, Func<uint, bool> types) =>
        Plan(Enumerable.Range(0, 10).Select(d => (uint)d), taken, types);

    /// The same for any keys (Hotkeys passes virtual keys), in the order given.
    public static (List<uint> GiveUp, List<uint> Take) Plan(IEnumerable<uint> keys, IReadOnlySet<uint> taken, Func<uint, bool> types)
    {
        var giveUp = new List<uint>();
        var take = new List<uint>();
        foreach (var k in keys)
        {
            var typesChar = types(k);
            if (typesChar && taken.Contains(k)) giveUp.Add(k);
            else if (!typesChar && !taken.Contains(k)) take.Add(k);
        }
        return (giveUp, take);
    }

    const uint VK_SPACE = 0x20;

    /// What AltGr+vk types in a layout (Hotkeys.AltGrTypes, null for nothing) keeps Focus off Ctrl+Alt+vk: any
    /// character, except a plain space for Space (layouts without AltGr give Ctrl+Alt+Space a plain space, which
    /// no one types that way). A no-break or thin space (Canadian Multilingual, Neo2, BÉPO) counts (sweep3 finding 4).
    public static bool Blocks(uint vk, string? typed) => typed != null && !(vk == VK_SPACE && typed == " ");
}

/// When Focus's global hotkeys are given up (owner, 2026-12-07): every one of them does nothing while a Hands off
/// or unknown app (as for Alt+Q, OverviewKeys.MayOpen) or a full-screen game is in front, so its keys reach it.
/// There is no escape key. A window a view holds (a tab, a popped-out app: Brave playing a video full screen) is
/// never taken for a game; a Hands off one still is. Pure, unit-tested.
public static class HotkeyGate
{
    /// held: fg is a window a view holds, by Focus's own records (pid included). fullScreen is asked only about a
    /// window Focus may ask about and doesn't hold: never a Hands off or unknown one, nor its own.
    public static bool Quiet(bool noWindow, bool own, bool held, ZSeen? seen, Func<bool> fullScreen) =>
        !OverviewKeys.MayOpen(noWindow, own, seen) || !noWindow && !own && !held && fullScreen();

    /// What a log line says the keys were given up for.
    public static string Why(bool noWindow, bool own, ZSeen? seen) =>
        OverviewKeys.MayOpen(noWindow, own, seen) ? "a full-screen app is in front" : "a Hands off app, or one whose name can't be read, is in front";
}
