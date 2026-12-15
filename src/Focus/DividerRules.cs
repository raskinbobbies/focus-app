namespace FocusApp;

/// Divider drags (fractal PR 4b). Pure. A drag moves a ghost line only; the ratio is set once, on release, because
/// resizing Outlook or Excel live stutters. A double-click puts the split back to half and half. DIPs are measured from
/// the content area's top-left corner; a drag's delta is along the split (x for Split right, y for Split down).
public static class DividerRules
{
    /// The dividers on screen in pixels, from the same host and rounding as PanePlacement.Bodies, so each one sits
    /// exactly in the gap between its panes. Empty rects (a host too small for its dividers) are left out; none with one pane.
    public static IReadOnlyList<Divider> Dividers(SplitNode layout, double left, double top, double right, double bottom,
        double dpiScale, IReadOnlyDictionary<Guid, PaneFloor>? floors = null)
    {
        if (layout is Pane) return [];
        if (!double.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1;
        var host = new DipRect(left / dpiScale, top / dpiScale, (right - left) / dpiScale, (bottom - top) / dpiScale);
        var content = new PxRect((int)left, (int)top, (int)right, (int)bottom);
        return SplitTree.Layout(layout, host, dpiScale, floors).Dividers
            .Select(d => d with { Rect = PanePlacement.Clip(d.Rect, content) })
            .Where(d => d.Rect.Width > 0 && d.Rect.Height > 0).ToList();
    }

    /// The split at path and the rect it fills in host, sized from the stored ratios as SplitTree.SetRatio sizes them.
    /// Null when path names no split (the tree changed). With floors, sized as Layout shows them (SplitTree.ShownA), so
    /// a drag starts from the divider on screen (review-272 M2).
    public static (Split Split, DipRect Rect)? SplitAt(SplitNode root, string path, DipRect host,
        IReadOnlyDictionary<Guid, PaneFloor>? floors = null)
    {
        var (n, r) = (root, host);
        foreach (var step in path)
        {
            if (n is not Split s || step is not ('a' or 'b')) return null;
            bool side = s.Dir == SplitDir.Horizontal;
            double avail = Math.Max(0, (side ? r.Width : r.Height) - SplitTree.DividerDip);
            double a = floors == null ? avail * s.Ratio : SplitTree.ShownA(s, avail, floors);
            r = (side, step) switch
            {
                (true, 'a') => r with { Width = a },
                (true, _) => r with { X = r.X + a + SplitTree.DividerDip, Width = avail - a },
                (false, 'a') => r with { Height = a },
                _ => r with { Y = r.Y + a + SplitTree.DividerDip, Height = avail - a },
            };
            n = step == 'a' ? s.A : s.B;
        }
        return n is Split found ? (found, r) : null;
    }

    /// Where a drag that moved the divider at path by delta DIPs leaves it: the ratio a release stores (SetRatio's clamp,
    /// so both sides keep their minimums, nested splits too) and the ghost line, one divider thick, across the split.
    /// Null when path names no split. With floors (review-272 M1, M2) the drag starts from the divider on screen and its
    /// ghost stops at a floor, but the ratio stays the user's: unchanged when the divider wasn't moved or was only
    /// pressed against a floor, else where it was dropped (no floor in it), so it comes back when the floor goes.
    public static (double Ratio, DipRect Ghost)? Drag(SplitNode root, string path, DipRect host, double delta,
        IReadOnlyDictionary<Guid, PaneFloor>? floors = null)
    {
        if (floors is { Count: > 0 }) return FlooredDrag(root, path, host, delta, floors);
        if (SplitAt(root, path, host) is not var (s, r)) return null;
        bool side = s.Dir == SplitDir.Horizontal;
        double avail = Math.Max(0, (side ? r.Width : r.Height) - SplitTree.DividerDip);
        double want = avail > 0 && double.IsFinite(delta) ? s.Ratio + delta / avail : s.Ratio;
        var ratio = SplitAt(SplitTree.SetRatio(root, path, want, host), path, host)!.Value.Split.Ratio;
        return (ratio, Ghost(side, r, avail * ratio));
    }

    static (double Ratio, DipRect Ghost)? FlooredDrag(SplitNode root, string path, DipRect host, double delta,
        IReadOnlyDictionary<Guid, PaneFloor> floors)
    {
        if (SplitAt(root, path, host, floors) is not var (s, r)) return null;
        bool side = s.Dir == SplitDir.Horizontal;
        double avail = Math.Max(0, (side ? r.Width : r.Height) - SplitTree.DividerDip);
        double shown = SplitTree.ShownA(s, avail, floors), target = shown + (double.IsFinite(delta) ? delta : 0);
        var (lo, hi) = SplitTree.Range(s, avail, floors);
        double edge = Math.Clamp(target, lo, Math.Max(lo, hi));
        // Kept only when the divider didn't move on screen: not dragged, or already held at a floor and pressed against
        // it. Otherwise the drop point is stored, a floor's edge included (review-272 re-review: no snap back).
        bool keep = delta == 0 || !double.IsFinite(delta) || avail <= 0 || Math.Abs(edge - shown) < 1e-9;
        var ratio = keep ? s.Ratio : SplitAt(SplitTree.SetRatio(root, path, edge / avail, host), path, host)!.Value.Split.Ratio;
        return (ratio, Ghost(side, r, edge));
    }

    static DipRect Ghost(bool side, DipRect r, double edge) =>
        side ? r with { X = r.X + edge, Width = SplitTree.DividerDip } : r with { Y = r.Y + edge, Height = SplitTree.DividerDip };

    /// The release: the tree with the ratio Drag gave. Unchanged when the tree is no longer the one the drag started on
    /// (paths are positional), or with no split at path.
    public static SplitNode Release(SplitNode now, SplitNode atStart, string path, DipRect host, double delta,
        IReadOnlyDictionary<Guid, PaneFloor>? floors = null) =>
        Equals(now, atStart) && Drag(now, path, host, delta, floors) is { } d ? SplitTree.SetRatio(now, path, d.Ratio, host) : now;

    /// An arrow key on a focused divider: how far it moves, in DIPs (Shift: further). Null for a key across it, such as
    /// Up on a side-by-side divider. The move then goes through Release, as a drag's does.
    public static double? KeyDelta(SplitDir dir, string key, bool big)
    {
        double step = big ? 64 : 16;
        return (dir, key) switch
        {
            (SplitDir.Horizontal, "Left") or (SplitDir.Vertical, "Up") => -step,
            (SplitDir.Horizontal, "Right") or (SplitDir.Vertical, "Down") => step,
            _ => null,
        };
    }

    /// A double-click: back to half and half, or as near as the minimums allow. A floor still holds the divider on
    /// screen (Layout), but the stored ratio is 0.5 (review-272 M1).
    public static SplitNode Reset(SplitNode root, string path, DipRect host) =>
        SplitAt(root, path, host) is null ? root : SplitTree.SetRatio(root, path, 0.5, host);
}
