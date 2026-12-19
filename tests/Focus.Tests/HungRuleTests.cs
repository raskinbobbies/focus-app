using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Which call form a held window gets (sweep-windows #1, review-290) and the one layout after a display change (#3).
public class HungRuleTests
{
    const uint NoZOrder = 0x4, NoActivate = 0x10, ShowWindow = 0x40, NoSize = 0x1, NoMove = 0x2, Posted = HungRule.SWP_ASYNCWINDOWPOS;
    const uint Layout = NoZOrder | NoActivate | ShowWindow;

    [Fact]
    public void A_posted_call_adds_only_the_async_flag()
    {
        Assert.Equal(Layout, HungRule.PlaceFlags(Layout, post: false));
        Assert.Equal(Layout | Posted, HungRule.PlaceFlags(Layout, post: true));
        const uint raise = NoMove | NoSize | NoActivate;
        Assert.Equal(raise | Posted, HungRule.PlaceFlags(raise, post: true));
        Assert.Equal(raise | Posted, HungRule.PlaceFlags(raise | Posted, post: false)); // the helper's form: unchanged
    }

    [Fact]
    public void A_responsive_app_never_gets_posted_calls()
    {
        var p = new PostedCalls();
        Assert.False(p.Post(hung: false, now: 0));
        Assert.False(p.Post(hung: false, now: 10_000));
        Assert.False(p.On);
    }

    [Fact]
    public void Calls_stay_posted_until_the_app_has_answered_for_a_while() // review-290 S1
    {
        var p = new PostedCalls();
        Assert.True(p.Post(hung: true, now: 1000));
        Assert.True(p.Post(hung: true, now: 60_000)); // hung for a minute
        Assert.True(p.Post(hung: false, now: 90_000)); // first answer: the clock starts here, not at the last posted call
        Assert.True(p.Post(hung: false, now: 90_000 + HungRule.KeepPostingMs - 1));
        Assert.True(p.On);
        Assert.False(p.Post(hung: false, now: 90_000 + HungRule.KeepPostingMs));
        Assert.False(p.On);
        Assert.False(p.Post(hung: false, now: 200_000));
    }

    [Fact]
    public void Hanging_again_while_answering_starts_over()
    {
        var p = new PostedCalls();
        p.Post(hung: true, now: 0);
        p.Post(hung: false, now: 100); // answering since 100
        Assert.True(p.Post(hung: true, now: 1000));
        Assert.True(p.Post(hung: false, now: 1000 + HungRule.KeepPostingMs)); // answering since then, not since 100
        Assert.False(p.Post(hung: false, now: 1000 + 2 * HungRule.KeepPostingMs));
    }

    [Fact]
    public void A_window_reading_visible_with_a_posted_hide_is_shown_again() // review-290 M1
    {
        Assert.True(HungRule.NeedsShow(visible: false, hidePosted: false));
        Assert.True(HungRule.NeedsShow(visible: true, hidePosted: true));
        Assert.True(HungRule.NeedsShow(visible: false, hidePosted: true));
        Assert.False(HungRule.NeedsShow(visible: true, hidePosted: false));
    }

    [Fact]
    public void The_incoming_tab_goes_over_a_pending_hide_only_on_top_and_once() // review-290 R1
    {
        Assert.True(HungRule.RaiseOverPendingHide(viewOnTop: true, raisedAlready: false, straightAbove: false, aboveHandsOffOrUnknown: false));
        Assert.False(HungRule.RaiseOverPendingHide(viewOnTop: false, raisedAlready: false, straightAbove: false, aboveHandsOffOrUnknown: false)); // a game in front
        Assert.False(HungRule.RaiseOverPendingHide(viewOnTop: true, raisedAlready: true, straightAbove: false, aboveHandsOffOrUnknown: false)); // every later layout
        Assert.False(HungRule.RaiseOverPendingHide(viewOnTop: true, raisedAlready: false, straightAbove: true, aboveHandsOffOrUnknown: false));
        Assert.False(HungRule.RaiseOverPendingHide(viewOnTop: true, raisedAlready: false, straightAbove: false, aboveHandsOffOrUnknown: true));
    }

    [Fact]
    public void Wiring_the_raise_goes_straight_above_the_hung_window_never_to_the_top()
    {
        var code = SourceText.Read("ViewWindow.xaml.cs");
        var m = code[code.IndexOf("void RaiseOverPendingHide(WindowTab win)", StringComparison.Ordinal)..];
        m = m[..m.IndexOf("\n    }", StringComparison.Ordinal)];
        var gate = m.IndexOf("if (a == null || ViewOnTop() is var top && !top) return;", StringComparison.Ordinal);
        var read = m.IndexOf("var above = Native.GetWindow(a.Hwnd, Native.GW_HWNDPREV);", StringComparison.Ordinal);
        var handsOff = m.IndexOf("HandsOff.WindowOrUnknown(above)", StringComparison.Ordinal);
        var put = m.IndexOf("WindowOps.PutUnder(win.Saved, above);", StringComparison.Ordinal);
        Assert.True(gate > 0 && read > gate && handsOff > read && put > handsOff);
        Assert.Contains("!t.Saved.RaisedOverPendingHide && WindowOps.HidePending(t.Saved)", m);
        Assert.DoesNotContain("WindowOps.Raise(", m); // never HWND_TOP
        Assert.DoesNotContain("HidePendingHere(win)) WindowOps.Raise", code);
        var ops = SourceText.Read("Helper/WindowOps.cs");
        Assert.Contains("Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER, Posting(w)));", ops);
    }

    [Fact]
    public void Wiring_asks_Hands_off_first_and_hides_only_after_HideRule()
    {
        var ops = SourceText.Read("Helper/WindowOps.cs");
        // Hands off by the record's pid before IsHungAppWindow takes the handle (review-290 N2/N4).
        Assert.Contains("!HandsOff.Pid(w.Pid) && w.Posted.Post(Native.IsHungAppWindow(new IntPtr(w.Hwnd)), Environment.TickCount64);", ops);
        // The posted hide is the HideRule.Run hide action: it runs only after the pid and Hands off checks.
        var run = ops[ops.IndexOf("HideRule.Run(", StringComparison.Ordinal)..ops.IndexOf("showAgain:", StringComparison.Ordinal)];
        Assert.Contains("if (w.HidePosted = Posting(w)) Native.ShowWindowAsync(h, Native.SW_HIDE); else Native.ShowWindow(h, Native.SW_HIDE);", run);
        Assert.Contains("w.RaisedOverPendingHide = false;", run); // a new posted hide may be raised over once
        Assert.DoesNotContain("IsHungAppWindow", ops[..ops.IndexOf("HideRule.Run(", StringComparison.Ordinal)]);
        // Any successful show clears the posted hide (failed ShowWindowAsync preserves HidePosted).
        Assert.Contains("if ((flags & Native.SWP_SHOWWINDOW) != 0 && showQueued) w.HidePosted = false;", ops);

        // Showing a hidden (or HidePosted) window moves/sizes first without SWP_SHOWWINDOW, then calls
        // ShowWindow(SW_SHOWNA) / ShowWindowAsync(SW_SHOWNA) so Win32 sends WM_SHOWWINDOW(TRUE) symmetrically
        // with ShowWindow(SW_HIDE) (preserving Excel 365's NetUI Ribbon across tab switches).
        var place = SourceText.Body(ops, "public static bool Place(");
        RestoreListedTests.InOrder(place,
            "HungRule.NeedsShow(Native.IsWindowVisible(h), w.HidePosted)",
            "flags & ~Native.SWP_SHOWWINDOW",
            "Native.SetWindowPos(",
            "Native.ShowWindowAsync(h, Native.SW_SHOWNA)",
            "Native.ShowWindow(h, Native.SW_SHOWNA)");
    }

    [Fact]
    public void Wiring_a_posted_move_compares_no_read_and_falls_back_to_the_title_bar()
    {
        var code = SourceText.Read("ViewWindow.xaml.cs");
        // Title-bar layout: a posted move resets the ask, so no self-check, pane log or floor reads the old rect.
        Assert.Contains("if (WindowOps.Place(win.Saved, r.Left, r.Top, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW) || movedHidden)\n"
            + "                    _asked = null;", code);
        // Frameless: a posted move gives up the cut for now, and the caller lays it out with its title bar.
        Assert.Contains("Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW) || movedHidden) { _frameOnWhy = \"not responding\"; return false; }", code);
        // PlaceFrameless still skips a hung window first.
        Assert.Contains("if (Native.IsHungAppWindow(win.Hwnd)) { _frameOnWhy = \"not responding\"; return false; }", code);
        // No region is set while calls are posted.
        Assert.Contains("if (WindowOps.Posting(this)) { RefusedHung = true; return false; }", SourceText.Read("WindowGuard.cs"));
    }

    [Fact]
    public void A_burst_of_display_messages_lays_out_once_after_the_last()
    {
        var d = new Debounce();
        var ids = new[] { d.Poke(), d.Poke(), d.Poke() }; // WM_DISPLAYCHANGE, then WM_DPICHANGED twice
        Assert.False(d.Fire(ids[0]));
        Assert.False(d.Fire(ids[1]));
        Assert.True(d.Fire(ids[2]));
        Assert.False(d.Fire(ids[2])); // once
    }

    [Fact]
    public void A_later_change_lays_out_again()
    {
        var d = new Debounce();
        Assert.True(d.Fire(d.Poke()));
        var late = d.Poke();
        Assert.True(d.Fire(late));
    }

    [Fact]
    public void A_poke_while_waiting_moves_the_layout_to_the_new_one()
    {
        var d = new Debounce();
        var first = d.Poke();
        var second = d.Poke();
        Assert.False(d.Fire(first)); // the first delay ends: superseded, nothing laid out
        Assert.True(d.Fire(second));
    }
}
