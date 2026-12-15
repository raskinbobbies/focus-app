using FocusApp;
using Xunit;

namespace Focus.Tests;

public class OwnerChainTests
{
    const uint Self = 100, Brave = 200, Explorer = 300;

    // A held Brave window (2) owned by a view window (1); a Brave dialog (3) owned by the Brave window.
    static readonly Dictionary<IntPtr, IntPtr> Owners = new() { [3] = 2, [2] = 1 };
    static readonly Dictionary<IntPtr, uint> Pids = new() { [1] = Self, [2] = Brave, [3] = Brave, [4] = Explorer };
    static IntPtr OwnerOf(IntPtr h) => Owners.TryGetValue(h, out var o) ? o : IntPtr.Zero;

    [Fact]
    public void WalksEachOwnerUpTheChain() =>
        Assert.Equal([3, 2, 1], OwnerChain.Walk(3, OwnerOf).Select(h => (int)h));

    [Fact]
    public void AnOwnedOrdinaryWindowIsInsideFocus()
    {
        // GA_ROOTOWNER stops at the Brave window (not WS_POPUP): its pid alone read as outside. The chain reaches the view window.
        Assert.False(OwnerChain.Outside(OwnerChain.Walk(2, OwnerOf).Select(h => Pids[h]), Self));
        Assert.False(OwnerChain.Outside(OwnerChain.Walk(3, OwnerOf).Select(h => Pids[h]), Self));
    }

    [Fact]
    public void AnUnownedOtherAppIsOutside() =>
        Assert.True(OwnerChain.Outside(OwnerChain.Walk(4, OwnerOf).Select(h => Pids[h]), Self));

    [Fact]
    public void ALoopingChainStops()
    {
        var chain = OwnerChain.Walk(5, h => h == 5 ? 6 : 5).ToList();
        Assert.Equal(OwnerChain.Max, chain.Count);
    }

    [Fact]
    public void NoWindowNoChain() => Assert.Empty(OwnerChain.Walk(IntPtr.Zero, OwnerOf));
}
