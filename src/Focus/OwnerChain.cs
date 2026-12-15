namespace FocusApp;

/// A window's owner chain, walked with GW_OWNER (pure, unit-tested; the caller passes the lookup). Not
/// GA_ROOTOWNER alone: that one climbs GetParent, which returns the owner only for WS_POPUP windows, so an
/// owned ordinary window (an attached Brave or T3 Code window, a held admin window) is its own root owner.
public static class OwnerChain
{
    /// Owner chains are short; a bad or looping one is cut here.
    public const int Max = 8;

    /// h, then each owner up its chain, at most Max windows.
    public static IEnumerable<IntPtr> Walk(IntPtr h, Func<IntPtr, IntPtr> owner)
    {
        for (var n = 0; h != IntPtr.Zero && n < Max; n++, h = owner(h))
            yield return h;
    }

    /// Checked's limit. Higher, as it has no GA_ROOTOWNER after it: that climbs past windows nobody checked.
    public const int CheckedMax = 32;

    /// A chain with every window checked before it's asked for its owner. Windows: those that may be asked
    /// (AskRules.MayAsk). Stopped: what the next one is (listed or unknown), or null if the chain just ended.
    public readonly record struct Chain(IReadOnlyList<IntPtr> Windows, ZSeen? Stopped);

    /// h, then each owner up its chain, up to the first that may not be asked or is gone (seen: null).
    public static Chain Checked(IntPtr h, Func<IntPtr, IntPtr> owner, Func<IntPtr, ZSeen?> seen)
    {
        var windows = new List<IntPtr>();
        while (h != IntPtr.Zero && windows.Count < CheckedMax)
        {
            var s = seen(h);
            if (!AskRules.MayAsk(s)) return new(windows, s);
            windows.Add(h);
            h = owner(h);
        }
        return new(windows, null);
    }

    /// h is fg (the window in front) or owns it, or that can't be told: h may be further up than an unknown name,
    /// which isn't asked for its owner. The rest of a chain that stops at a listed or gone window doesn't count.
    public static bool InFront(IntPtr h, IntPtr fg, Func<IntPtr, IntPtr> owner, Func<IntPtr, ZSeen?> seen) =>
        fg == h || (Checked(fg, owner, seen) is var c && (c.Windows.Contains(h) || c.Stopped == ZSeen.Unknown));

    /// Whether fg (the window in front), or a window up its owner chain, is mine. Null: that can't be told, as the
    /// walk stopped at an unknown name. mine only gets windows that passed their check: a handle it knows can be
    /// another window's by now. The rest of a chain that stops at a listed or gone window doesn't count.
    public static bool? Owns(IntPtr fg, Func<IntPtr, bool> mine, Func<IntPtr, IntPtr> owner, Func<IntPtr, ZSeen?> seen)
    {
        var chain = Checked(fg, owner, seen);
        return chain.Windows.Any(mine) ? true : chain.Stopped == ZSeen.Unknown ? null : false;
    }

    /// No window in the chain (by its process) is Focus's: the point a tab was dropped on is outside Focus.
    public static bool Outside(IEnumerable<uint> chainPids, uint selfPid) => !chainPids.Contains(selfPid);
}
