namespace FocusApp;

/// The app's own state, read and changed as it is at each step. Closing: windows just asked to close, with when.
public sealed record RedXState<TView, TTab>(ICollection<TView> Views, Func<TView, ICollection<TTab>> Tabs,
    IDictionary<IntPtr, long> Closing, Func<bool> Quitting, Func<bool> Releasing) where TView : class
{
    /// The view still exists and still has the tab.
    public bool Holds(TView? view, TTab tab) => view != null && Views.Contains(view) && Tabs(view).Contains(tab);
}

/// Every balloon the tray can show, so the tests can see which one a red ✕ uses: only Hint, which has no click of
/// its own and clears any earlier one's. The others can give a balloon a click, keep another's, or not show.
public interface IBalloons
{
    void Hint(string text);
    bool HintIfFree(string text);
    void Plain(string text);
    bool Notify(string text, string clickTo, Action onClick, TimeSpan within, bool prompts, string? withoutClick);
}

/// What a red ✕ does outside itself. Check and Run: CloseAsk's. Run makes every check again, then marks and posts.
/// Balloons: the tray, null if there isn't one.
public sealed record RedXCalls(Func<Func<bool>, CloseEnd> Check, Action Show, Func<Func<bool>, Action, CloseEnd> Run,
    Func<long> Now, Action<string> Log, Func<string, bool> AppListed, Func<IBalloons?> Balloons);

/// The red ✕'s steps: check, show the tab (so the app's prompt isn't owned by a hidden window), then Run. Pure, so
/// the tests can check their order. A refusal changes nothing, and a tab already shown is left as it is. Once Focus
/// is quitting or a crash give-back has started, it starts no new step, not even a log line. A crash give-back can
/// still start just after any read of it, even the last, so the next step can still run, even the mark and post.
/// If Show throws, so does this, and the window isn't asked to close.
public static class RedX
{
    public static void Close<TView, TTab>(RedXState<TView, TTab> s, TTab tab, IntPtr hwnd, string app, RedXCalls c)
        where TView : class
    {
        bool Stopping() => s.Quitting() || s.Releasing();
        if (Stopping()) return; // Quit only ever gives windows back, never closes one
        var view = s.Views.FirstOrDefault(v => s.Tabs(v).Contains(tab));
        bool InView() => s.Holds(view, tab) && !Stopping(); // the last thing read before the mark

        var end = c.Check(InView);
        if (Stopping()) return;
        if (end == CloseEnd.Ready)
        {
            c.Show();
            if (Stopping()) return;
            end = c.Run(InView, () => s.Closing[hwnd] = c.Now()); // anything can have changed while it showed
        }
        if (end == CloseEnd.Asked || Stopping()) return;
        c.Log(CloseRule.LogLine(end));
        if (CloseRule.Message([new(app, end, c.AppListed(app))]) is { } text && !Stopping()) c.Balloons()?.Hint(text);
    }
}
