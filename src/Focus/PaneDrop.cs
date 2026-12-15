namespace FocusApp;

/// Where on a pane's body a dragged tab lands: the middle moves it into the pane, an edge splits the pane there.
public enum DropZone { Middle, Left, Right, Top, Bottom }

/// Dragging tabs between panes (fractal PR 5): which pane and zone the cursor is over, what the drop does, and how the
/// panes' shown tabs follow. Pure: no WPF, no Win32. Only used with Split panes on; a one-pane view drags as today.
public static class PaneDrop
{
    /// An edge zone is the outer quarter of the body on that side.
    public const double EdgeShare = 0.25;

    /// The pane whose body holds (x, y), in screen pixels; null over a strip, a divider, a gap or outside.
    public static Guid? PaneAt(IReadOnlyDictionary<Guid, PxRect> bodies, int x, int y)
    {
        foreach (var (id, r) in bodies)
            if (r.Width > 0 && r.Height > 0 && x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom) return id;
        return null;
    }

    /// The zone of body under (x, y): the nearest edge within its outer quarter, else the middle. An edge whose split
    /// isn't allowed (sideways: Left and Right; down: Top and Bottom; PaneRules.Menu) counts as the middle.
    /// Null outside the body, or for an empty one.
    public static DropZone? Zone(PxRect body, int x, int y, bool sideways, bool down)
    {
        if (body.Width <= 0 || body.Height <= 0 || x < body.Left || x >= body.Right || y < body.Top || y >= body.Bottom) return null;
        double fx = (x - body.Left + 0.5) / body.Width, fy = (y - body.Top + 0.5) / body.Height;
        var (zone, share) = new[] { (DropZone.Left, fx), (DropZone.Right, 1 - fx), (DropZone.Top, fy), (DropZone.Bottom, 1 - fy) }
            .MinBy(z => z.Item2);
        if (share >= EdgeShare) return DropZone.Middle;
        return zone is DropZone.Left or DropZone.Right ? (sideways ? zone : DropZone.Middle) : (down ? zone : DropZone.Middle);
    }

    /// What a drop on the body in zone does: the split it makes (null: none) and whether the new pane goes before (left
    /// of or above) the old one. Null when the drop changes nothing. An edge of the pane every one of whose tabs is
    /// being dragged doesn't split it (the pane would only close again): it counts as its middle. The middle of a pane
    /// every dragged tab is already in does nothing.
    public static (SplitDir? Split, bool Before)? Plan(DropZone zone, bool allFromHere, bool emptiesHere)
    {
        if (emptiesHere) zone = DropZone.Middle;
        return zone switch
        {
            DropZone.Middle => allFromHere ? null : (null, false),
            DropZone.Left => (SplitDir.Horizontal, true),
            DropZone.Right => (SplitDir.Horizontal, false),
            DropZone.Top => (SplitDir.Vertical, true),
            _ => (SplitDir.Vertical, false),
        };
    }

    /// The part of body the overlay lights for zone: the whole body for the middle, else the half the new pane takes.
    public static PxRect Lit(PxRect body, DropZone zone) => zone switch
    {
        DropZone.Left => body with { Right = body.Left + body.Width / 2 },
        DropZone.Right => body with { Left = body.Right - body.Width / 2 },
        DropZone.Top => body with { Bottom = body.Top + body.Height / 2 },
        DropZone.Bottom => body with { Top = body.Bottom - body.Height / 2 },
        _ => body,
    };

    /// Moves the tabs in moving (of tabs, the view's tabs in order) into pane to, which becomes the focused pane. A pane
    /// that showed a moved tab shows its first tab left, or nothing; the pane focus left keeps showing its tab. Pane to
    /// shows the one tab dragged, or for several the shown tab if it moved, else what to showed, else the first moved.
    /// A pane the move empties (one that had tabs, other than to) closes by itself. Returns the new tree, the focused
    /// pane and the tab it shows; paneShown is updated in place and keeps no entry for the focused pane.
    public static (SplitNode Layout, Guid Focused, T? Show) Move<T>(SplitNode layout, Guid focused, T? active,
        IDictionary<Guid, T> paneShown, IReadOnlyList<T> tabs, Func<T, Guid> paneOf, IReadOnlyList<T> moving, Guid to,
        Action<T, Guid> setPane) where T : class
    {
        to = ShownRules.PaneOf(layout, to);
        var from = ShownRules.PaneOf(layout, focused);
        Guid PaneOf(T t) => ShownRules.PaneOf(layout, paneOf(t));
        var had = tabs.Select(PaneOf).ToHashSet();
        if (active != null) paneShown[from] = active;
        foreach (var t in moving) setPane(t, to);
        foreach (var (pane, shown) in paneShown.ToList())
        {
            if (pane == to || !moving.Contains(shown)) continue;
            if (tabs.FirstOrDefault(t => !moving.Contains(t) && PaneOf(t) == pane) is { } next) paneShown[pane] = next;
            else paneShown.Remove(pane);
        }
        var show = moving.Count == 1 ? moving[0]
            : active != null && moving.Contains(active) ? active
            : paneShown.TryGetValue(to, out var kept) ? kept : moving.FirstOrDefault();
        paneShown.Remove(to);
        var tree = layout;
        foreach (var pane in Emptied(layout, had, tabs.Select(paneOf)).Where(p => p != to))
            if (SplitTree.ClosePane(tree, pane) is (var closed, not null))
            {
                tree = closed;
                paneShown.Remove(pane);
            }
        return (tree, to, show);
    }

    /// The panes of had (panes that held tabs before a move) that hold none of the tabs left, whose pane ids are given:
    /// they close by themselves. An id not in layout counts as the pane ShownRules.PaneOf gives it; a fresh empty pane,
    /// never in had, is never named.
    public static IEnumerable<Guid> Emptied(SplitNode layout, IEnumerable<Guid> had, IEnumerable<Guid> left)
    {
        var holding = left.Select(p => ShownRules.PaneOf(layout, p)).ToHashSet();
        return had.Select(p => ShownRules.PaneOf(layout, p)).Distinct().Where(p => !holding.Contains(p)).ToList();
    }
}
