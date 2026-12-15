using FocusApp;
using Xunit;

namespace Focus.Tests;

public class PerfRulesTests
{
    [Theory]
    [InlineData(true, 1, true)]   // the first read answered: no re-read 250 ms later (sweep-perf 1)
    [InlineData(false, 1, false)] // no answer: retried
    [InlineData(false, 2, false)]
    [InlineData(false, 3, true)]  // MaxProbes reads: the fixed width stays
    [InlineData(true, 2, true)]
    public void A_probe_is_final_once_answered_or_out_of_reads(bool answered, int reads, bool final) =>
        Assert.Equal(final, PerfRules.ProbeFinal(answered, reads, 3));

    [Theory]
    [InlineData(true, 1, false)]  // answered right after a frame/crop change: read once more
    [InlineData(false, 3, true)]  // out of reads all the same
    public void A_probe_after_a_frame_change_is_read_again(bool answered, int reads, bool final) =>
        Assert.Equal(final, PerfRules.ProbeFinal(answered, reads, 3, settling: true));

    [Fact]
    public void Snapshot_count_is_logged_every_ten_minutes()
    {
        Assert.False(PerfRules.SnapshotLogDue(1000, 1000 + PerfRules.SnapshotLogEveryMs - 1));
        Assert.True(PerfRules.SnapshotLogDue(1000, 1000 + PerfRules.SnapshotLogEveryMs));
    }

    [Fact]
    public void A_sound_answer_is_fresh_for_more_than_one_tick()
    {
        Assert.True(PerfRules.AudioFresh(0, 1000));
        Assert.True(PerfRules.AudioFresh(0, PerfRules.AudioFreshMs));
        Assert.False(PerfRules.AudioFresh(0, PerfRules.AudioFreshMs + 1));
    }

    [Fact]
    public void A_plain_move_lays_out_at_once()
    {
        var g = new SizingGuard();
        Assert.True(g.LayoutOnMove());
        Assert.False(g.Exit()); // nothing was skipped: no extra layout at the end of a move
    }

    [Fact]
    public void Sizing_from_an_edge_skips_moves_and_lays_out_once_at_the_end()
    {
        var g = new SizingGuard();
        g.Sizing();
        Assert.False(g.LayoutOnMove());
        Assert.False(g.LayoutOnMove());
        Assert.True(g.Exit());
        Assert.True(g.LayoutOnMove()); // the next move (title bar drag) lays out again
        Assert.False(g.Exit());
    }

    [Fact]
    public void Sizing_from_the_right_or_bottom_needs_no_layout_at_the_end()
    {
        var g = new SizingGuard();
        g.Sizing(); // no move: only the size changed, and that laid out
        Assert.False(g.Exit());
    }

    [Fact]
    public void A_save_waits_and_is_pushed_back_by_each_ask()
    {
        var d = new SaveDebounce();
        Assert.False(d.Pending);
        Assert.False(d.Ask(0));
        Assert.True(d.Pending);
        Assert.False(d.Ask(400));
        Assert.False(d.Ask(SaveDebounce.MaxWaitMs - 1));
        d.Done();
        Assert.False(d.Pending);
    }

    [Fact]
    public void A_save_never_waits_longer_than_the_cap_while_asks_keep_coming()
    {
        var d = new SaveDebounce();
        for (long t = 0; t < SaveDebounce.MaxWaitMs; t += 300) Assert.False(d.Ask(t));
        Assert.True(d.Ask(SaveDebounce.MaxWaitMs));
        d.Done();
        Assert.False(d.Ask(SaveDebounce.MaxWaitMs + 10)); // a new wait starts after the write
    }
}
