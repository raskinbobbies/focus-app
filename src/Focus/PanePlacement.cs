namespace FocusApp;

/// Where each pane's window goes (fractal PR 3b, review H3 and M1). Pure. With Split panes off, or one pane, nothing
/// here is used: the shown window goes over the whole content area as before.
public static class PanePlacement
{
    /// The tree a view is shown with: the saved one with Split panes on; with it off its focused pane alone, so a saved
    /// split shows as one pane and the tree on disk is never touched (review M3).
    public static SplitNode Effective(bool splitPanes, SplitNode layout, Guid focused) =>
        splitPanes || layout is Pane ? layout : new Pane(ShownRules.PaneOf(layout, focused));

    /// Each pane's body on screen in pixels, each shared edge rounded once (SplitTree.Layout): no overlap, no seam.
    /// Null with one pane: the caller keeps today's whole-content-area placement. stripPx (pane strips, PR 4a) comes off
    /// each pane's top, so its window never covers its strip; 0 gives the whole pane.
    public static IReadOnlyDictionary<Guid, PxRect>? Bodies(SplitNode layout, double left, double top, double right,
        double bottom, double dpiScale, int stripPx = 0, IReadOnlyDictionary<Guid, PaneFloor>? floors = null)
    {
        if (layout is Pane) return null;
        if (!double.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1;
        var host = new DipRect(left / dpiScale, top / dpiScale, (right - left) / dpiScale, (bottom - top) / dpiScale);
        // SplitTree rounds the outer edges; one pane truncates them. Cut back to the truncated content area, so no
        // body reaches a pixel onto Focus's own strips (review-250 Low 4).
        var content = new PxRect((int)left, (int)top, (int)right, (int)bottom);
        return SplitTree.Layout(layout, host, dpiScale, floors).Panes.ToDictionary(kv => kv.Key, kv => UnderStrip(Clip(kv.Value, content), stripPx));
    }

    /// r below a strip stripPx high; never inside out (a pane shorter than its strip keeps an empty body at its bottom).
    public static PxRect UnderStrip(PxRect r, int stripPx) => r with { Top = Math.Min(r.Bottom, r.Top + Math.Max(0, stripPx)) };

    /// r cut back to clip: a title-bar window's invisible borders never reach a gap, divider or neighbour (review M1).
    /// Never inside out: an empty result keeps clip's corner.
    public static PxRect Clip(PxRect r, PxRect clip)
    {
        int l = Math.Max(r.Left, clip.Left), t = Math.Max(r.Top, clip.Top);
        return new PxRect(l, t, Math.Max(l, Math.Min(r.Right, clip.Right)), Math.Max(t, Math.Min(r.Bottom, clip.Bottom)));
    }

    /// The window rect that puts a window's visible frame on body's edges, its invisible borders just outside: the
    /// offset the one-pane layout (ViewWindow.LayoutRect) gives every window before any cut.
    public static PxRect Outer(PxRect body, PxRect borders) =>
        new(body.Left - borders.Left, body.Top - borders.Top, body.Right + borders.Right, body.Bottom + borders.Bottom);

    /// A frameless window in a pane (ViewWindow.PlaceFrameless): window rect Outer(body), region its visible frame,
    /// so on screen it shows exactly body, as a cropped window does. Its region already keeps its invisible borders
    /// off Focus's resize border, gaps and neighbours (hit-testing stops at a region), so nothing is cut back first:
    /// cut, it stopped one border short of the view's edge where a cropped neighbour reaches it (owner 2026-12-03).
    public static (PxRect Window, CropRules.Box Region) Frameless(PxRect body, PxRect borders)
    {
        var w = Outer(body, borders);
        return (w, CropRules.VisibleRegion(new(w.Left, w.Top, w.Right, w.Bottom),
            new(borders.Left, borders.Top, borders.Right, borders.Bottom)));
    }

    /// A layout that is about the focused pane's window only (a tab switch, or its own edge blockers asking again)
    /// leaves the window shown in another pane where it is when Focus last put that same window into this same body
    /// and its blockers are still up: nothing about that pane changed. Owner glitch reports 2026-12-04: every switch
    /// in one pane moved the other pane's window up to three times. Any other layout (a move, resize, divider drag,
    /// a pane's tab changing, the window's own blockers asking) places every pane as before.
    public static bool KeepOther(bool focusedOnly, PxRect? lastBody, PxRect body, bool hasEdges) =>
        focusedOnly && hasEdges && lastBody == body;

    /// The app kept a bigger window than it was asked for (its minimum size is more than its pane): it then reaches
    /// past its pane, over a divider, a neighbour's strip or the view's edge. Read from Focus's last known rect only.
    public static bool KeptBigger(PxRect asked, PxRect now) => now.Width > asked.Width || now.Height > asked.Height;

    /// The crop (window coordinates) for a window that is now at now after Focus asked for asked with crop: the crop
    /// grown with the window (its title-bar cut stays where it was; a bigger window shows more on the right and
    /// bottom), then cut to the pane body (owner 2026-12-04, "Cut the overflow"): crop ∩ pane, so a window kept
    /// bigger than its pane never covers a divider, a neighbour or the view's edge. A window that fits where it was
    /// asked to go keeps crop exactly. Never inside out: an empty result keeps the corner (the caller then keeps crop).
    public static CropRules.Box OverflowCut(CropRules.Box crop, PxRect asked, PxRect now, PxRect body)
    {
        var grown = Grown(crop, asked, now);
        int l = Math.Max(grown.Left, body.Left - now.Left), t = Math.Max(grown.Top, body.Top - now.Top);
        return new(l, t, Math.Max(l, Math.Min(grown.Right, body.Right - now.Left)),
            Math.Max(t, Math.Min(grown.Bottom, body.Bottom - now.Top)));
    }

    /// crop for a window kept bigger than asked: its right and bottom edges move out with the window's. Never in: a
    /// window kept smaller (a maximum size) keeps crop, so nothing counts as hidden (review-283 N1).
    public static CropRules.Box Grown(CropRules.Box crop, PxRect asked, PxRect now) =>
        crop with { Right = crop.Right + Math.Max(0, now.Width - asked.Width), Bottom = crop.Bottom + Math.Max(0, now.Height - asked.Height) };

    /// How much of the window OverflowCut hides: the grown crop's width and height less the cut's.
    public static (int W, int H) Hidden(CropRules.Box crop, PxRect asked, PxRect now, CropRules.Box cut)
    {
        var g = Grown(crop, asked, now);
        return (Math.Max(0, (g.Right - g.Left) - (cut.Right - cut.Left)), Math.Max(0, (g.Bottom - g.Top) - (cut.Bottom - cut.Top)));
    }

    /// The debug.log line for it: the process name only, no title.
    /// regionHides false (TopCut): the window is treated as composed past a region, so the cut can't hide its
    /// overflow; the line says so (review-286 S3).
    /// shapesItself (TopCut.ShapesItself): says that instead (review-287 N6).
    public static string OverflowLine(string process, (int W, int H) hidden, bool regionHides = true, bool shapesItself = false) => regionHides
        ? $"overflow cut [{process}]: {hidden.W} x {hidden.H} px hidden"
        : $"overflow cut [{process}]: {hidden.W} x {hidden.H} px past its pane, can't be hidden ({Inside(shapesItself)})";

    static string Inside(bool shapesItself) => shapesItself ? "sets its own region" : "treated as composed";

    /// Written once per change: when something is hidden and it isn't what was last written for that window. A
    /// window that fits again (0 x 0) writes nothing but is remembered, so a later overflow is written again.
    public static bool OverflowDue((int W, int H)? last, (int W, int H) now) => now != (0, 0) && now != last;

    /// The pane size (DIPs, strip included) that holds an app that kept now when asked for asked in body (owner
    /// 2026-12-04, "Grow the pane"): the pane grown by as much as the app kept more. Windows won't say another
    /// process's minimum size, so the rect it kept is the measure. Null when it fits.
    public static PaneFloor? FloorFor(PxRect body, int stripPx, PxRect asked, PxRect now, double dpiScale)
    {
        if (!KeptBigger(asked, now)) return null;
        if (!double.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1;
        return new((body.Width + Math.Max(0, now.Width - asked.Width)) / dpiScale,
            (body.Height + Math.Max(0, stripPx) + Math.Max(0, now.Height - asked.Height)) / dpiScale);
    }

    /// A window's floor only grows while it lives: the bigger of each side. Grew says the panes need laying out again,
    /// so a floor that stays the same (the view can't fit it, and the app keeps the same size) asks nothing: no loop.
    /// How often one window's floor may grow: an app that grows each time it is laid out stops being followed here.
    public const int MaxFloorGrows = 4;

    public static (PaneFloor Floor, bool Grew) Grow(PaneFloor? old, PaneFloor seen)
    {
        if (old is not { } o) return (seen, true);
        var f = new PaneFloor(Math.Max(o.Width, seen.Width), Math.Max(o.Height, seen.Height));
        return (f, f != o);
    }

    /// One debug.log line per pane layout (owner check 2026-12-03): the pane, how the window went in, its body, the
    /// rect asked for and the rect Focus last read for it (EdgeBlockers' own read; "?" when it has none).
    public static string LayoutLine(string process, Guid pane, string how, PxRect body, PxRect asked, PxRect? now) =>
        $"pane layout [{process}] pane {pane.ToString()[..8]} {how}: body {Show(body)}, asked {Show(asked)}, now "
        + (now is { } n ? Show(n) + (Moved(asked, n) ? MovedNote : "") + (KeptBigger(asked, n) ? BiggerNote : "") : "?");

    /// The "how" of a layout line: how the window went in, "one pane" for a whole-content-area layout (no split, or a
    /// popped-out view with one pane: no line was written for those before), and when DWM composes it past a region
    /// (TopCut), that it was kept inside.
    public static string How(string how, bool onePane, bool regionHides, bool shapesItself = false) =>
        how + (onePane ? ", one pane" : "") + (regionHides ? "" : $", kept inside ({Inside(shapesItself)})");

    /// What a one-pane layout line says apart from where Focus's window is: how it went in, and the asked and read
    /// rects against the area (each edge's offset). Moving or resizing Focus's window keeps it; anything else changes it.
    /// Never the app's own rect itself (review-286 R2): one that kept a bigger size, or moves itself, would change the
    /// key at every step of a resize; only whether it moved or kept bigger, as yes/no.
    public static string OnePaneKey(string how, PxRect area, PxRect asked, PxRect? now) =>
        $"{how}|{Offsets(area, asked)}|" + (now is { } n ? $"{Moved(asked, n)},{KeptBigger(asked, n)}" : "?");

    static string Offsets(PxRect area, PxRect r) =>
        $"{r.Left - area.Left},{r.Top - area.Top},{r.Right - area.Right},{r.Bottom - area.Bottom}";

    /// Its top-left isn't where it was asked to go: a region cut to the asked size then shows past its body (over its
    /// strip, for one that moved up), which a bigger size alone doesn't do to a cropped window.
    public static bool Moved(PxRect asked, PxRect now) => now.Left != asked.Left || now.Top != asked.Top;

    const string MovedNote = " (moved)";
    const string BiggerNote = " (kept bigger: its minimum size is more than the pane)";
    public const long LogEveryMs = 1000;

    /// A layout line is written when it says something new: at most once a second per window while a drag moves it,
    /// but at once when the window starts or stops keeping a bigger size.
    public static bool LogDue(string? last, long lastAt, string line, long now) =>
        line != last && (last == null || now - lastAt >= LogEveryMs || last.EndsWith(BiggerNote) != line.EndsWith(BiggerNote));

    static string Show(PxRect r) => $"{r.Left},{r.Top} {r.Width}x{r.Height}";

    /// Where an admin window that isn't shown goes (review H3): its own pane in the shown view, else the largest pane
    /// (the first of equals). Never the whole content area, so strips, dividers and gaps stay clear.
    public static Guid AdminPane(SplitNode layout, IReadOnlyDictionary<Guid, PxRect> bodies, bool shownView, Guid tabPane)
    {
        if (shownView) return ShownRules.PaneOf(layout, tabPane);
        Guid best = SplitTree.FirstPane(layout);
        long most = -1;
        foreach (var p in SplitTree.Panes(layout))
            if (bodies.TryGetValue(p.Id, out var r) && (long)r.Width * r.Height > most) (best, most) = (p.Id, (long)r.Width * r.Height);
        return best;
    }
}
