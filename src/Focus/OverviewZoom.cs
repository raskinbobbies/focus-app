namespace FocusApp;

/// The overview's zoom and landing (fractal PR 9b). Pure: the camera's path, whether it animates at all, which pane
/// a click lands on, and which tab each pane of a tile shows.
public static class OverviewZoom
{
    /// One zoom, in or out: a cubic ease-out over this long.
    public const double DurationMs = 250;

    /// Whether to zoom at all. With Windows "Animation effects" off (Focus has no motion setting of its own: Ui.Animate
    /// follows the same switch), or with no tile or no window size to zoom from or to, the switch is instant.
    public static bool Animates(bool windowsAnimations, OvRect? tile, OvRect window) =>
        windowsAnimations && tile is { } t && Positive(t.W) && Positive(t.H) && Positive(window.W) && Positive(window.H);

    /// Cubic ease-out: 0 at 0, 1 at 1 and after, fast first then settling. NaN or below 0 gives 0.
    public static double Ease(double t)
    {
        if (!(t > 0)) return 0;
        if (t >= 1) return 1;
        var u = 1 - t;
        return 1 - u * u * u;
    }

    /// The world rect camera c shows on the screen rect.
    public static OvRect Seen(OvCamera c, OvRect screen) =>
        new((screen.X - c.Dx) / c.Scale, (screen.Y - c.Dy) / c.Scale, screen.W / c.Scale, screen.H / c.Scale);

    /// The camera elapsedMs into a zoom from one camera to another: the world rect seen moves straight from one to the
    /// other, eased, so a tile grows or shrinks in place. Done once the time is up, and then exactly to.
    public static (OvCamera Camera, bool Done) Step(OvCamera from, OvCamera to, OvRect screen, double elapsedMs,
        double durationMs = DurationMs)
    {
        if (!(elapsedMs < durationMs) || !Positive(durationMs) || !Positive(from.Scale) || !Positive(to.Scale)) return (to, true);
        var e = Ease(elapsedMs / durationMs);
        OvRect a = Seen(from, screen), b = Seen(to, screen);
        double L(double x, double y) => x + (y - x) * e;
        var camera = OverviewRules.Fit(new OvRect(L(a.X, b.X), L(a.Y, b.Y), L(a.W, b.W), L(a.H, b.H)), screen);
        return (camera, false);
    }

    /// The pane to focus once landed: the clicked pane, when the view is shown split (shown: its tree as the view
    /// window shows it, ShownRules.LayoutOf) and still has that pane. Null: the view as it was (its name or frame was
    /// clicked, a key picked it, it shows one pane, or the pane has gone).
    public static Guid? LandPane(OvLand land, SplitNode shown)
    {
        if (shown is Pane || land.PaneId is not { } text || !Guid.TryParse(text, out var id)) return null;
        return SplitTree.Contains(shown, id) ? id : null;
    }

    /// The tab a pane shows in the overview, as the view window shows it (ShownRules): the focused pane's is the
    /// view's active tab, another pane's its PaneShown entry; a pane with neither shows its first tab. A tab naming a
    /// pane the tree hasn't got belongs to its first pane. skip: tabs no pane holds (emails live in the email panel).
    public static T? PaneTab<T>(SplitNode shown, Guid focused, T? active, IReadOnlyDictionary<Guid, T> paneShown,
        IReadOnlyList<T> tabs, Func<T, Guid> paneOf, Func<T, bool> skip, Guid pane) where T : class
    {
        var p = ShownRules.PaneOf(shown, pane);
        bool In(T t) => !skip(t) && tabs.Contains(t) && ShownRules.PaneOf(shown, paneOf(t)) == p;
        if (p == ShownRules.PaneOf(shown, focused)) { if (active != null && In(active)) return active; }
        else if (paneShown.TryGetValue(p, out var s) && In(s)) return s;
        return tabs.FirstOrDefault(In);
    }

    static bool Positive(double v) => double.IsFinite(v) && v > 0;
}
