namespace FocusHelper;

/// Focus's Hands off list (its Decision 18): apps Focus leaves alone (games and their anti-cheat), as exe names
/// ("MapleStory.exe", "EasyAntiCheat*.exe"). Focus sends it with every StripSetup, so the helper has it before
/// its strip can show. For a listed app the helper follows no drag (no strip, no drop), adopts nothing and runs
/// no window op but the give-backs. The check opens no process: exe names come from a Toolhelp32 snapshot
/// (Ops.HandsOffPid, Native.ExeName). Pure, so tests/Focus.Tests compiles it to check it matches Focus's rules.
static class HandsOff
{
    static volatile string[] _list = [];
    static volatile bool _received;

    public static void Set(string[] names) { _list = names; _received = true; }

    /// Focus has sent its list (a StripSetup with targets), even an empty one. Until then the helper runs no op on
    /// a held window but the give-backs (Ops.Find): a window Reclaim took back may belong to a listed app.
    public static bool Received => _received;

    /// For an op on a window the helper holds: Why, or (no list yet) that there is none to check it against.
    public static string? WhyHeld(string? exe) => _received ? Why(exe) : "no Hands off list yet";

    /// Whether the give-backs' still-the-same check (Ops.StillSame) may open a held window's process to read its
    /// start time. Never for a listed app, nor with no list yet (FocusHelper-9): Reclaim's read is the one open.
    public static bool OpenAtGiveBack(string? exe) => WhyHeld(exe) == null;

    public static bool Any => _list.Length > 0;

    /// Why the helper leaves an app alone, from its exe name as the process list gave it (null: unreadable), or
    /// null if it doesn't. A name that can't be read counts as listed while the list isn't empty (fail safe).
    public static string? Why(string? exe) =>
        !Any ? null : exe == null ? "exe name unreadable, treated as hands off" : Matches(exe) ? "on the Hands off list" : null;

    /// Whether an exe file name, as the process list gives it, is on the list.
    public static bool Matches(string? exe)
    {
        if (string.IsNullOrEmpty(exe)) return false;
        foreach (var entry in _list) if (Glob(entry, exe)) return true;
        return false;
    }

    /// Case-blind match where "*" stands for any run of characters: Focus's HandsOffList.Glob.
    public static bool Glob(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] != '*' && char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
