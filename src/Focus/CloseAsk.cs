namespace FocusApp;

/// The only place that may ask another app's window to close, and only through CloseRule's checks. Its real Windows
/// calls are in CloseAsk.Calls.cs.
static partial class CloseAsk
{
    /// Ask the app to close its window, as if its own ✕ were clicked, if every check passes. The app may show a
    /// "save?" prompt and cancel: the tab only goes away when the window is destroyed. After a refusal, nothing else
    /// may be done with the window. mark: what must be noted just before it's asked.
    public static CloseEnd Run(WindowTab w, Func<bool> inView, Action? mark = null) =>
        CloseRule.Run(Target(w), inView, () => mark?.Invoke(), Calls);

    /// The same checks, but the window isn't asked to close.
    public static CloseEnd Check(WindowTab w, Func<bool> inView) => CloseRule.Check(Target(w), inView, Calls);

    static CloseTarget Target(WindowTab w) => new(w.Hwnd, w.Saved.Pid, w.Saved.ProcessStart, () => w.GivenBack, w.Process);
}
