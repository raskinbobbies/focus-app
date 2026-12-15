using System.Windows.Threading;

namespace FocusApp;

/// Turns wheel deltas into switches (PillWheel): whole notches add up (WheelSteps), and the switch they ask for
/// is coalesced to one at a time at most every PillWheel.MinSwitchGapMs, always as far as the notches turned so
/// far ask. The switch runs at Background priority, so wheel turns already posted are counted first. One switch
/// at a time: a switch that pumps messages (opening a view can) lets no other start inside it; what was turned
/// meanwhile goes once it has finished.
public sealed class WheelPacer
{
    readonly WheelSteps _steps = new();
    readonly DispatcherTimer _wait = new();
    readonly Dispatcher _dispatcher;
    readonly Action<int> _switch;
    readonly Func<bool> _gone;
    readonly string _log;
    int _pending;
    bool _queued, _switching;
    long _lastSwitch = long.MinValue / 2;

    /// switchTo: the switch for these many steps (positive: down the list). gone: the switch must no longer
    /// happen (the window closed, Focus is quitting).
    public WheelPacer(Dispatcher dispatcher, Action<int> switchTo, Func<bool> gone, string log)
    {
        _dispatcher = dispatcher;
        _switch = switchTo;
        _gone = gone;
        _log = log;
        _wait.Tick += (_, _) => { _wait.Stop(); Queue(); };
    }

    /// A wheel turn. True when it made at least one whole step (a switch is on its way).
    public bool Turn(int delta)
    {
        var steps = _steps.Add(delta);
        if (steps == 0) return false;
        _pending += steps;
        Glitch.UserCycled(); // the switch is the user's: not a flicker (review-265 N1)
        Queue();
        return true;
    }

    /// What was left over of a notch is forgotten (the pointer left).
    public void Reset() => _steps.Reset();

    public void Stop()
    {
        _wait.Stop();
        _pending = 0;
    }

    void Queue()
    {
        if (_queued || _switching || _wait.IsEnabled || _pending == 0) return;
        var wait = PillWheel.WaitMs(Environment.TickCount64, _lastSwitch);
        if (wait > 0) { _wait.Interval = TimeSpan.FromMilliseconds(wait); _wait.Start(); return; }
        _queued = true;
        _dispatcher.BeginInvoke(Switch, DispatcherPriority.Background);
    }

    void Switch()
    {
        _queued = false;
        var steps = _pending;
        _pending = 0;
        if (steps == 0 || _gone()) return;
        _lastSwitch = Environment.TickCount64;
        Glitch.UserCycled();
        _switching = true;
        try { _switch(steps); }
        catch (Exception ex) { Store.Log($"{_log}: wheel switch failed: {ex}"); }
        finally { _switching = false; }
        if (!_gone()) Queue();
    }
}

/// The wheel over a view pill (the view overlay's views half, and the view pill in the shared Focus window):
/// steps through the views in the list's order (most recent first, as the wheel found them), down = next,
/// wrapping, parked views passed by (resuming one reopens its files, so only a click on its row does that).
/// The switch is that click's (ViewManager.Open), also for a popped-out view: its own window comes to the front
/// (restored if minimised) and, as far as Windows lets a wheel turn have the foreground, active (WheelFront).
/// It steps from what that pill shows (shown).
public sealed class ViewWheel
{
    readonly ViewManager _views;
    readonly WheelPacer _pacer;
    readonly string _log;
    readonly Func<Workspace?> _shown;
    // The views in the order they had when the wheel started over the pill: switching reorders them, so it is
    // kept until the pointer leaves or the views change.
    List<Workspace>? _order;
    // What the wheel last switched to and what was shown just after (PillWheel.From): a view that didn't open
    // isn't what is shown, and the next notch must go on from it.
    Workspace? _pick, _atPick;

    /// shown: the view the pill shows. Stepping onto a popped-out view leaves a pill that shows another view as it
    /// was; the next notch goes on from that pick (PillWheel.From), so it doesn't look dead.
    public ViewWheel(ViewManager views, Dispatcher dispatcher, Func<bool> gone, string log, Func<Workspace?> shown)
    {
        _views = views;
        _log = log;
        _shown = shown;
        _pacer = new WheelPacer(dispatcher, Step, () => gone() || _views.Quitting, log);
        _views.ViewsChanged += ForgetOrder;
    }

    /// A wheel turn over the pill. True when it made at least one whole step.
    public bool Turn(int delta) => _pacer.Turn(delta);

    /// The pointer left the pill: the next turn starts from the views' order then.
    public void Leave()
    {
        _order = null;
        _pacer.Reset();
    }

    public void Stop()
    {
        _views.ViewsChanged -= ForgetOrder;
        _pacer.Stop();
    }

    void ForgetOrder() => _order = null;

    void Step(int steps)
    {
        var shown = _shown();
        var order = (_order ??= _views.SwitchOrder()).Where(_views.Views.Contains).ToList();
        var from = PillWheel.From(order, shown, _pick, _atPick);
        var to = PillWheel.Next(order, v => PillWheel.IsViewStop(v.Parked) || v == from, from, steps);
        if (to == null || to == from) return;
        Store.Log($"{_log}: wheel {(steps > 0 ? "down" : "up")} {Math.Abs(steps)} to {to.Name}");
        _pick = to;
        if (_views.Open(to) == null) Store.Log($"{_log}: {to.Name} didn't open");
        else _views.WheelFront(to, _log); // Open's Activate is refused while another app has the foreground
        _atPick = _shown();
    }
}
