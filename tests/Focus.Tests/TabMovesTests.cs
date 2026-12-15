using FocusApp;
using FocusApp.Browser;
using Xunit;

namespace Focus.Tests;

public class TabMovesTests
{
    static readonly BrowserProcess Brave = new(10, 5);
    const long Me = 1, Other = 2, T0 = 1_000;
    const string Tabs = "Chrome_WidgetWin_1", Held = "already in a view";
    static readonly IntPtr Old = 100, New = 200, New2 = 300;
    static readonly (IntPtr, MoveError) Wait = (IntPtr.Zero, MoveError.None);
    readonly TabMoves _moves = new();

    string Begin(long now = T0) => _moves.Begin(Me, Brave, null, [Old], now)!;

    string Search()
    {
        var id = Begin();
        Assert.Equal((Brave, (Guid?)null), _moves.Complete(Me, id, T0));
        return id;
    }

    /// Ends the move as failed and over, with these windows there.
    void Fail(string id, params IntPtr[] windows)
    {
        _moves.End(id, taken: false, T0);
        _moves.Finish(windows);
    }

    (IntPtr, MoveError) Look(string id, long at, params MoveWindow[] windows) => _moves.Look(id, windows, T0 + at);
    bool Keeps(IntPtr hwnd, uint pid = 10, bool byHand = false) => _moves.Keeps(hwnd, _ => pid, byHand);
    static MoveWindow Ok(IntPtr h) => new(h, null);
    static bool NotAsked(IntPtr _) => throw new InvalidOperationException("asked");

    [Theory]
    [InlineData("brave.exe", 5, false, false, true)]
    [InlineData("Brave.exe", 5, false, false, true)]
    [InlineData("chrome.exe", 5, false, false, false)]
    [InlineData(null, 5, false, false, false)]
    [InlineData("brave.exe", 0, false, false, false)] // its start time can't be read
    [InlineData("brave.exe", 5, true, false, false)]
    [InlineData("brave.exe", 5, false, true, false)]
    [InlineData("brave.exe", 5, false, null, false)] // can't tell if it runs as administrator
    public void Checks_the_browser_by_its_process(string? exe, long start, bool ignored, bool? outranks, bool ok) =>
        Assert.Equal(ok, TabMoves.IsBrave(exe, start, ignored, outranks));

    [Theory]
    [InlineData(Tabs, false, false, false, true)]
    [InlineData(Tabs, true, true, false, true)] // held: its view's window owns it
    [InlineData(Tabs, true, true, true, true)]
    [InlineData(Tabs, false, true, false, false)] // a bubble or menu
    [InlineData(Tabs, false, false, true, false)] // picture-in-picture
    [InlineData("Chrome_WidgetWin_0", true, true, false, false)]
    public void Counts_windows_that_could_hold_tabs(string cls, bool held, bool owned, bool overlay, bool counts) =>
        Assert.Equal(counts, TabMoves.CouldBeTab(cls, held, owned, overlay));

    [Fact]
    public void Takes_the_one_new_window_once_it_has_settled()
    {
        var id = Search();
        Assert.Equal(Wait, Look(id, 0, new MoveWindow(Old, Held))); // every older window is in a view
        Assert.Equal(Wait, Look(id, 100, new(Old, Held), new(New, "cloaked")));
        Assert.Equal(Wait, Look(id, 200, new(Old, Held), Ok(New)));
        Assert.Equal(Wait, Look(id, 199 + TabMoves.SettleMs, new(Old, Held), Ok(New)));
        Assert.Equal((New, MoveError.None), Look(id, 200 + TabMoves.SettleMs, new(Old, Held), Ok(New)));
    }

    [Fact]
    public void Settles_again_after_it_was_not_ready()
    {
        var id = Search();
        Look(id, 0, Ok(New));
        Look(id, 100, new MoveWindow(New, "cloaked"));
        Assert.Equal(Wait, Look(id, TabMoves.SettleMs, Ok(New)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("hidden")]
    [InlineData("cloaked")]
    [InlineData(Held)]
    public void Takes_nothing_when_there_are_two(string? second)
    {
        var id = Search();
        Assert.Equal(Wait, Look(id, 0, Ok(New)));
        Assert.Equal((IntPtr.Zero, MoveError.Ambiguous), Look(id, TabMoves.SettleMs, Ok(New), new(New2, second)));
    }

    [Fact]
    public void Takes_no_other_window_when_one_becomes_held_or_closes()
    {
        var id = Search();
        Look(id, 0, Ok(New));
        Assert.Equal(Wait, Look(id, TabMoves.SettleMs, new MoveWindow(New, Held)));
        Assert.Equal((IntPtr.Zero, MoveError.Ambiguous), Look(id, TabMoves.SettleMs, new(New, Held), Ok(New2)));
        Assert.Equal((IntPtr.Zero, MoveError.Ambiguous), Look(id, 2 * TabMoves.SettleMs, Ok(New2)));
    }

    [Fact]
    public void Stops_looking_at_the_deadline()
    {
        var id = Search();
        Assert.Equal(Wait, Look(id, TabMoves.MatchMs - 1, Ok(Old)));
        Assert.Equal((IntPtr.Zero, MoveError.NotFound), Look(id, TabMoves.MatchMs, Ok(Old)));
        Assert.Equal((IntPtr.Zero, MoveError.WindowRefused), Look(id, TabMoves.MatchMs, new MoveWindow(New, Held)));
    }

    [Fact]
    public void An_id_works_once_for_its_own_connection_and_not_after_it_expires()
    {
        var id = Begin();
        Assert.Null(_moves.Complete(Me, new string('0', 32), T0));
        Assert.Null(_moves.Complete(Other, id, T0));
        Assert.False(_moves.Cancel(Other, id, T0));
        Assert.Null(_moves.Complete(Me, id, T0 + TabMoves.ClaimMs));
        Assert.NotNull(_moves.Complete(Me, id, T0 + TabMoves.ClaimMs - 1));
        Assert.Null(_moves.Complete(Me, id, T0 + TabMoves.ClaimMs - 1)); // replayed
        _moves.End(id, taken: true, T0);
        Assert.Null(_moves.Complete(Me, id, T0));
        Assert.False(_moves.Cancel(Me, id, T0));
    }

    [Fact]
    public void Only_one_move_at_a_time_until_the_last_is_over()
    {
        var id = Begin();
        Assert.False(_moves.Due(T0 + TabMoves.ClaimMs + TabMoves.TailMs - 1));
        Assert.True(_moves.Due(T0 + TabMoves.ClaimMs + TabMoves.TailMs)); // expired by itself
        Assert.True(_moves.Cancel(Me, id, T0));
        Assert.False(_moves.Due(T0 + TabMoves.TailMs - 1));
        Assert.True(_moves.Due(T0 + TabMoves.TailMs));
        Assert.Null(_moves.Begin(Other, Brave, null, [], T0 + TabMoves.TailMs)); // due, but not finished
        _moves.Finish([]);
        var second = Begin();
        Assert.NotEqual(id, second);
        _moves.End(second, taken: true, T0);
        Assert.True(_moves.Due(T0)); // one that worked has no tail
    }

    [Fact]
    public void Cancel_and_disconnect_stop_the_search()
    {
        var id = Search();
        _moves.Disconnected(Other, T0);
        Assert.Equal(Wait, Look(id, 0, Ok(New)));
        _moves.Disconnected(Me, T0);
        Assert.Equal((IntPtr.Zero, MoveError.Cancelled), Look(id, TabMoves.SettleMs, Ok(New)));
        _moves.Disconnected(Me, T0 + 1_000); // again: the tail isn't made longer
        Assert.True(_moves.Due(T0 + TabMoves.TailMs));
        _moves.Finish([]);

        var next = Search();
        Assert.True(_moves.Cancel(Me, next, T0));
        Assert.Equal((IntPtr.Zero, MoveError.Cancelled), Look(next, 0, Ok(New)));
    }

    [Fact]
    public void During_a_move_nothing_takes_the_browsers_new_windows()
    {
        Assert.False(Keeps(New));
        Begin();
        Assert.False(Keeps(Old));
        Assert.False(Keeps(New, pid: 11));
        Assert.True(Keeps(New));
        Assert.True(Keeps(New, byHand: true)); // a greyed tab's click or Start could take the moved tab's window
        Destroyed(New, _ => false);
        Assert.True(Keeps(New));
    }

    [Fact]
    public void After_a_move_that_worked_restore_can_take_every_window()
    {
        var id = Search();
        Look(id, 0, Ok(New));
        _moves.End(id, taken: true, T0);
        Assert.Null(_moves.ToList); // no need to read its windows
        Assert.True(_moves.Finish(null)); // and the scan runs
        Assert.False(Keeps(New) || Keeps(New2) || Keeps(Old));
    }

    [Fact]
    public void After_a_failed_search_restore_can_take_only_windows_it_did_not_see()
    {
        var id = Search();
        Look(id, 0, Ok(Old), Ok(New));
        Fail(id, Old, New, New2); // New2 came after the search
        Assert.True(Keeps(New));
        Assert.False(Keeps(New, byHand: true)); // a greyed tab's click and Start always work
        Assert.False(Keeps(New2) || Keeps(Old));
    }

    [Fact]
    public void After_a_failure_with_no_search_restore_can_take_no_new_window()
    {
        var id = Begin();
        Assert.Equal(Brave, _moves.ToList);
        _moves.End(id, taken: false, T0);
        Assert.True(_moves.Finish([Old, New, New2]));
        Assert.True(Keeps(New) && Keeps(New2));
        Assert.False(Keeps(Old) || Keeps(New, byHand: true));
    }

    [Fact]
    public void No_scan_after_a_failure_when_its_windows_cannot_be_listed()
    {
        var id = Search();
        Look(id, 0, Ok(New));
        _moves.End(id, taken: false, T0);
        Assert.False(_moves.Finish(null));
        Assert.True(Keeps(New)); // what the search saw is still kept
        Assert.False(_moves.Watching); // and another move can start
    }

    void Destroyed(IntPtr h, Func<IntPtr, bool> live) => _moves.Gone(h, _ => Brave.Pid, _ => ZSeen.Fine, live);

    /// A failed move's handle, destroyed during a later move (Decision 18). pid: the handle's now.
    [Theory]
    [InlineData(11u, ZSeen.Listed, false)] // a game reused it
    [InlineData(11u, ZSeen.Unknown, false)]
    [InlineData(11u, ZSeen.Fine, false)]
    [InlineData(0u, null, false)] // no window has it
    [InlineData(10u, ZSeen.Listed, true)] // Brave's own pid, reused by a game or put on the list: it may be open
    [InlineData(10u, ZSeen.Unknown, true)]
    public void A_failed_moves_handle_is_not_asked_about_unless_its_pid_and_name_allow_it(uint pid, ZSeen? seen, bool kept)
    {
        Assert.Equal(10u, Brave.Pid);
        Fail(Begin(), New);
        _moves.Begin(Me, Brave, null, [New], T0); // so only the note keeps it
        _moves.Gone(New, _ => pid, p =>
        {
            Assert.Equal(pid, p);
            Assert.Equal(Brave.Pid, p); // a name is only read for a matching pid
            return seen;
        }, NotAsked);
        Assert.Equal(kept, Keeps(New));
    }

    [Fact]
    public void No_pid_never_counts_as_the_same_one()
    {
        Assert.NotNull(_moves.Begin(Me, new BrowserProcess(0, 5), null, [], T0));
        _moves.Disconnected(Me, T0);
        _moves.Finish([New]);
        Begin();
        _moves.Gone(New, _ => 0, _ => ZSeen.Fine, NotAsked); // would throw
    }

    [Fact]
    public void A_failed_moves_handle_with_its_own_pid_goes_once_its_window_has()
    {
        Fail(Begin(), New);
        _moves.Begin(Me, Brave, null, [New], T0);
        Destroyed(New, _ => true);
        Assert.True(Keeps(New));
        Destroyed(New, _ => false);
        Assert.False(Keeps(New));
    }

    [Fact]
    public void A_handle_used_again_is_not_the_failed_moves_window()
    {
        Fail(Begin(), New, New2);
        Assert.False(Keeps(New, pid: 11)); // by another process
        _moves.Gone(New, _ => throw new InvalidOperationException("pid"), _ => throw new InvalidOperationException("name"), NotAsked); // by the same one
        Assert.False(Keeps(New));
        _moves.Begin(Me, Brave, null, [New2], T0);
        Destroyed(New2, _ => true); // in a move the event may be false
        _moves.Gone(Old, _ => throw new InvalidOperationException("pid"), _ => ZSeen.Fine, NotAsked); // every other destroyed window
        Assert.True(Keeps(New2));
        _moves.Reset();
        Assert.False(Keeps(New2));
    }
}
