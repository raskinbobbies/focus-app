namespace FocusApp.Browser;

/// What a join does and asks, for MoveJoin.Run. Any of these may throw, even after doing its work.
public interface IMoveJoin
{
    /// Takes the window. It may refuse, with nothing done.
    void Attach();
    /// Adds its tab to its view, making a new view first if that was asked for.
    void AddTab();
    void Hide();
    /// Gives the window back, with or without a tab. Never touches the tab.
    void GiveBack();
    void RemoveTab();
    /// Drops the view AddTab made, if it made one and that has no tabs.
    void DropView();
    /// Focus holds the window, owns it or has a guard record whose give-back isn't finished. A record kept only for
    /// title-bar or frame clean-up doesn't count.
    bool Held { get; }
    /// Its tab is in a view, whether or not Focus still holds the window: true after GiveBack, until the tab is removed.
    bool InView { get; }
    /// The window is live, still owned by its view's window (not given back), and hidden. Never true of a closed one.
    bool Hidden { get; }
}

/// The order of a join and its clean-up (Decision 21). Pure, so a throw at every step is unit-tested. It never throws.
public static class MoveJoin
{
    /// None: the window has its tab, and is held and hidden. JoinFailed: Focus holds nothing, and no tab is left.
    /// Unknown: anything else. failed is told what threw, and where.
    public static MoveError Run(IMoveJoin join, Action<string, Exception> failed)
    {
        Try("attach", join.Attach);
        if (Ask("held", () => join.Held) == true) Try("add tab", join.AddTab);
        // A handler can throw after the tab was added, so ask instead of trusting the throw. The window must be
        // hidden before it counts as joined.
        if (Ask("in view", () => join.InView) == true)
        {
            Try("hide", join.Hide);
            if (Ask("hidden", () => join.Hidden) == true && Ask("held", () => join.Held) == true
                && Ask("in view", () => join.InView) == true) return MoveError.None;
        }
        // Not joined. A tab is never removed while Focus may hold its window: it's the way to reach it.
        if (Ask("held", () => join.Held) != false) Try("give back", join.GiveBack);
        if (Ask("held", () => join.Held) != false) return MoveError.Unknown;
        if (Ask("in view", () => join.InView) != false) Try("remove tab", join.RemoveTab);
        Try("drop view", join.DropView);
        return Ask("in view", () => join.InView) == false ? MoveError.JoinFailed : MoveError.Unknown;

        void Try(string step, Action act)
        {
            try { act(); }
            catch (Exception ex) { failed(step, ex); }
        }

        bool? Ask(string what, Func<bool> ask)
        {
            try { return ask(); }
            catch (Exception ex) { failed(what, ex); return null; }
        }
    }
}
