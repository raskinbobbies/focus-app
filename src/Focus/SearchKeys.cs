namespace FocusApp;

/// Search by keyboard (docs/PLAN.md, Keyboard; changed 2026-11-29, owner): typing while Alt+` is held turns
/// its list into the search (CycleSession.StartSearch). Pure, unit-tested.
public static class SearchKeys
{
    /// What a key pressed with Alt held types into the search box, or null for nothing. n and buffer:
    /// ToUnicodeEx's answer for the key without Alt (below 0: a dead key, which types nothing by itself, and
    /// its accent isn't kept for the next key). Never the cycle key (` moves the highlight), a Ctrl, AltGr
    /// (Ctrl+Alt) or Win combination, or a control character (Esc, Tab, Enter, Backspace).
    public static string? Typed(bool cycleKey, bool ctrl, bool win, int n, string buffer)
    {
        if (cycleKey || ctrl || win || n <= 0) return null;
        var text = buffer[..Math.Min(n, buffer.Length)];
        return text.Length == 0 || text.Any(char.IsControl) ? null : text;
    }
}
