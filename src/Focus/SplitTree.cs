namespace FocusApp;

/// Horizontal: A on the left, B on the right (a "Split right"). Vertical: A on top, B below (a "Split down").
public enum SplitDir { Horizontal, Vertical }

/// A view's content area as a binary tree, like tmux. Immutable: every change returns a new tree.
public abstract record SplitNode;

/// One pane. Its tabs are the view's tabs whose PaneId is Id.
public sealed record Pane(Guid Id) : SplitNode;

/// Two children side by side (Horizontal) or stacked (Vertical). Ratio is A's share of the space left after the divider.
public sealed record Split(SplitDir Dir, double Ratio, SplitNode A, SplitNode B) : SplitNode;

/// A rect in DIPs.
public readonly record struct DipRect(double X, double Y, double Width, double Height);

/// A rect in whole pixels, right and bottom exclusive.
public readonly record struct PxRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// A divider between a split's two children. Path finds the split from the root: one 'a' or 'b' per step. Paths
/// are positional, so they hold only for the tree they came from: a divider drag must end if the tree changes.
/// In a host too small for its dividers, Rect can be zero wide (or high); callers skip empty rects.
public readonly record struct Divider(string Path, SplitDir Dir, PxRect Rect);

/// The least size a pane needs for the app window shown in it (owner 2026-12-04, "Grow the pane"), in DIPs, strip
/// included: measured from the rect Windows kept when the app's minimum size was more than its pane. A floor only
/// grows a pane, and never past what its neighbours need for their own minimums.
public readonly record struct PaneFloor(double Width, double Height);

public sealed record SplitLayout(IReadOnlyDictionary<Guid, PxRect> Panes, IReadOnlyList<Divider> Dividers);

/// What Repair did: the fixed tree, and which old pane ids now live in another pane (their tabs go there).
public sealed record Repaired(SplitNode Root, IReadOnlyDictionary<Guid, Guid> Moved)
{
    /// The pane a tab saved with this pane id belongs in: its own, where Repair moved it, else the first pane.
    public Guid PaneFor(Guid id) =>
        Moved.TryGetValue(id, out var to) ? to : SplitTree.Contains(Root, id) ? id : SplitTree.FirstPane(Root);
}

/// Pure split-pane rules: no WPF, no Win32.
public static class SplitTree
{
    public const double MinPaneWidth = 240, MinPaneHeight = 160, DividerDip = 6;
    public const double MinRatio = 0.05, MaxRatio = 0.95;
    public const int MaxDepth = 8;

    public static IEnumerable<Pane> Panes(SplitNode node) => node switch
    {
        Pane p => [p],
        Split s => Panes(s.A).Concat(Panes(s.B)),
        _ => [],
    };

    public static bool Contains(SplitNode root, Guid id) => Panes(root).Any(p => p.Id == id);
    public static Guid FirstPane(SplitNode node) => Panes(node).First().Id;
    static Guid LastPane(SplitNode node) => Panes(node).Last().Id;

    /// How many splits are above pane id, or -1 when there's no such pane.
    static int DepthOf(SplitNode n, Guid id, int depth = 0) => n switch
    {
        Pane p => p.Id == id ? depth : -1,
        Split s => DepthOf(s.A, id, depth + 1) is var a and >= 0 ? a : DepthOf(s.B, id, depth + 1),
        _ => -1,
    };

    /// Whether pane id may be split: it exists and the new split stays within MaxDepth, so Repair never folds a
    /// tree built by SplitPane. A pane too small to hold two minimums is the UI's check (fractal PR 4a), from Layout.
    public static bool CanSplit(SplitNode root, Guid id) => DepthOf(root, id) is >= 0 and < MaxDepth;

    /// Splits pane id in two. The new, empty pane goes right of or below it, or left of or above it when before.
    /// Returns the tree unchanged and Guid.Empty when CanSplit says no.
    public static (SplitNode Root, Guid NewPane) SplitPane(SplitNode root, Guid id, SplitDir dir, bool before = false,
        Guid? newId = null)
    {
        if (!CanSplit(root, id)) return (root, Guid.Empty);
        var fresh = new Pane(newId is { } n && n != Guid.Empty && !Contains(root, n) ? n : Guid.NewGuid());
        var tree = Replace(root, id, p => before ? new Split(dir, 0.5, fresh, p) : new Split(dir, 0.5, p, fresh));
        return (tree, fresh.Id);
    }

    /// Closes pane id: its sibling takes the parent's place. Returns the pane its tabs go to (the sibling's pane
    /// nearest the closed one), or null when id is the last pane or unknown, with the same tree. To tell those two
    /// apart (to grey Close), ask Panes(root).Count() > 1.
    public static (SplitNode Root, Guid? TabsTo) ClosePane(SplitNode root, Guid id)
    {
        Guid? to = null;
        SplitNode Walk(SplitNode n)
        {
            if (n is not Split s) return n;
            if (s.A is Pane a && a.Id == id) { to = FirstPane(s.B); return s.B; }
            if (s.B is Pane b && b.Id == id) { to = LastPane(s.A); return s.A; }
            var na = Walk(s.A);
            if (to is not null) return s with { A = na };
            var nb = Walk(s.B);
            return to is not null ? s with { B = nb } : s;
        }
        var tree = Walk(root);
        return to is null ? (root, null) : (tree, to);
    }

    /// Sets the ratio of the split at path, clamped so both sides keep their minimum size inside host (DIPs).
    /// When the split is too small for both minimums, they give way in proportion. Nested splits are sized from the
    /// stored outer ratios; Layout re-clamps, so where an outer ratio is itself held by minimums the two can differ
    /// slightly. Needs a repaired tree. Floors never go in here: the stored ratio is the user's own (review-272 M1).
    public static SplitNode SetRatio(SplitNode root, string path, double ratio, DipRect host)
    {
        SplitNode Walk(SplitNode n, int at, double w, double h)
        {
            if (n is not Split s) return n;
            bool side = s.Dir == SplitDir.Horizontal;
            double avail = Math.Max(0, (side ? w : h) - DividerDip), aLen = avail * s.Ratio, bLen = avail - aLen;
            if (at == path.Length) return s with { Ratio = Clamp(s, ratio, avail) };
            if (path[at] is not ('a' or 'b')) return n;
            return path[at] == 'a'
                ? s with { A = Walk(s.A, at + 1, side ? aLen : w, side ? h : aLen) }
                : s with { B = Walk(s.B, at + 1, side ? bLen : w, side ? h : bLen) };
        }
        return Walk(root, 0, host.Width, host.Height);
    }

    static double Clamp(Split s, double ratio, double avail)
    {
        if (!double.IsFinite(ratio)) ratio = 0.5;
        double minA = MinAlong(s.A, s.Dir, MinPaneWidth, MinPaneHeight, DividerDip),
               minB = MinAlong(s.B, s.Dir, MinPaneWidth, MinPaneHeight, DividerDip);
        double lo, hi;
        if (avail <= 0 || minA + minB >= avail) lo = hi = minA + minB > 0 ? minA / (minA + minB) : 0.5;
        else { lo = minA / avail; hi = 1 - minB / avail; }
        return Math.Clamp(Math.Clamp(ratio, lo, hi), MinRatio, MaxRatio);
    }

    /// Where A's length (DIPs) may lie in split s of avail, as Layout lays it out: minimums, and floors where given.
    public static (double Lo, double Hi) Range(Split s, double avail, IReadOnlyDictionary<Guid, PaneFloor>? floors) =>
        FloorRange(avail, MinAlong(s.A, s.Dir, MinPaneWidth, MinPaneHeight, DividerDip),
            MinAlong(s.B, s.Dir, MinPaneWidth, MinPaneHeight, DividerDip),
            MinAlong(s.A, s.Dir, MinPaneWidth, MinPaneHeight, DividerDip, floors),
            MinAlong(s.B, s.Dir, MinPaneWidth, MinPaneHeight, DividerDip, floors));

    /// A's length (DIPs) on screen: the stored ratio held to Range, floors included (Layout without the pixel rounding).
    public static double ShownA(Split s, double avail, IReadOnlyDictionary<Guid, PaneFloor>? floors)
    {
        var (lo, hi) = Range(s, avail, floors);
        return Math.Clamp(avail * (double.IsFinite(s.Ratio) ? Math.Clamp(s.Ratio, 0, 1) : 0.5), lo, Math.Max(lo, hi));
    }

    /// Where A's length may lie in a split of avail when both sides' minimums fit (minA + minB ≤ avail) and floorA,
    /// floorB (each at least its minimum) are what their panes' apps need. A floor gets as much as its neighbour can
    /// spare above its own minimum, the largest size possible; when both floors can't fit, they share avail in
    /// proportion (lo = hi). Without floors (floor = minimum) it is today's [minA, avail - minB].
    public static (double Lo, double Hi) FloorRange(double avail, double minA, double minB, double floorA, double floorB)
    {
        if (!(minA + minB <= avail)) // the minimums don't fit (or a NaN): the caller's proportional give-way, no floors
        {
            var p = minA + minB > 0 ? avail * minA / (minA + minB) : avail / 2;
            return (p, p);
        }
        if (!double.IsFinite(floorA)) floorA = minA;
        if (!double.IsFinite(floorB)) floorB = minB;
        double fa = Math.Min(Math.Max(floorA, minA), avail - minB), fb = Math.Min(Math.Max(floorB, minB), avail - minA);
        if (fa + fb <= avail) return (fa, avail - fb);
        var a = Math.Clamp(avail * fa / (fa + fb), minA, avail - minB);
        return (a, a);
    }

    /// The least length a subtree needs along dir: its panes' minimums (or floors, scaled to pixels, where bigger)
    /// plus the dividers between them.
    static double MinAlong(SplitNode n, SplitDir dir, double minW, double minH, double gap,
        IReadOnlyDictionary<Guid, PaneFloor>? floors = null, double scale = 1) => n switch
    {
        Split s when s.Dir == dir => MinAlong(s.A, dir, minW, minH, gap, floors, scale) + gap
            + MinAlong(s.B, dir, minW, minH, gap, floors, scale),
        Split s => Math.Max(MinAlong(s.A, dir, minW, minH, gap, floors, scale), MinAlong(s.B, dir, minW, minH, gap, floors, scale)),
        Pane p when floors != null && floors.TryGetValue(p.Id, out var f) =>
            Floored(dir == SplitDir.Horizontal ? minW : minH, (dir == SplitDir.Horizontal ? f.Width : f.Height) * scale),
        _ => dir == SplitDir.Horizontal ? minW : minH,
    };

    static double Floored(double min, double floor) => double.IsFinite(floor) ? Math.Max(min, Math.Ceiling(floor)) : min;

    /// Turns the tree into pane rects in whole pixels. Every edge is rounded once, so neighbouring panes meet the
    /// divider between them exactly: no seams, no overlaps. No rect is ever empty or negative: when the host is short
    /// the minimums give way in proportion, then the dividers shrink, and a host too small for one pixel per pane is
    /// treated as that big. Needs a repaired tree: everything loaded goes through Repair first. Floors (DIPs) grow a
    /// pane past its stored ratio where its neighbours can spare it (FloorRange); the stored ratios never change, so a
    /// saved layout keeps the user's own dividers and a floor that goes away gives them back.
    public static SplitLayout Layout(SplitNode root, DipRect host, double dpiScale,
        IReadOnlyDictionary<Guid, PaneFloor>? floors = null)
    {
        if (!double.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1;
        int Px(double v) => double.IsFinite(v) ? (int)Math.Round(v * dpiScale, MidpointRounding.AwayFromZero) : 0;
        int gap = Px(DividerDip), minW = Px(MinPaneWidth), minH = Px(MinPaneHeight);
        int left = Px(host.X), top = Px(host.Y);
        int right = Math.Max(Px(host.X + host.Width), left + Ones(root, SplitDir.Horizontal));
        int bottom = Math.Max(Px(host.Y + host.Height), top + Ones(root, SplitDir.Vertical));

        var panes = new Dictionary<Guid, PxRect>();
        var dividers = new List<Divider>();
        void Place(SplitNode n, PxRect r, string path)
        {
            if (n is Pane p) { panes[p.Id] = r; return; }
            var s = (Split)n;
            bool side = s.Dir == SplitDir.Horizontal;
            int lo = side ? r.Left : r.Top, span = side ? r.Width : r.Height;
            int oneA = Ones(s.A, s.Dir), oneB = Ones(s.B, s.Dir);
            int g = Math.Clamp(span - oneA - oneB, 0, gap);
            int avail = span - g;
            int minA = Math.Max(oneA, (int)MinAlong(s.A, s.Dir, minW, minH, gap));
            int minB = Math.Max(oneB, (int)MinAlong(s.B, s.Dir, minW, minH, gap));
            double ratio = double.IsFinite(s.Ratio) ? Math.Clamp(s.Ratio, 0, 1) : 0.5;
            // Each side's floor in pixels: its panes' floors where bigger than their minimums (FloorRange).
            // Capped at avail first, so a huge floor can't overflow the cast.
            int floorA = Math.Max(minA, (int)Math.Min(avail, MinAlong(s.A, s.Dir, minW, minH, gap, floors, dpiScale)));
            int floorB = Math.Max(minB, (int)Math.Min(avail, MinAlong(s.B, s.Dir, minW, minH, gap, floors, dpiScale)));
            var (aLo, aHi) = FloorRange(avail, minA, minB, floorA, floorB);
            int a = minA + minB <= avail
                ? Math.Clamp((int)Math.Round(avail * ratio, MidpointRounding.AwayFromZero),
                    (int)Math.Round(aLo, MidpointRounding.AwayFromZero), (int)Math.Round(aHi, MidpointRounding.AwayFromZero))
                : Math.Clamp((int)Math.Round(avail * (double)minA / (minA + minB), MidpointRounding.AwayFromZero),
                    oneA, avail - oneB);
            int edge = lo + a, next = edge + g;
            if (side)
            {
                Place(s.A, r with { Right = edge }, path + "a");
                dividers.Add(new Divider(path, s.Dir, r with { Left = edge, Right = next }));
                Place(s.B, r with { Left = next }, path + "b");
            }
            else
            {
                Place(s.A, r with { Bottom = edge }, path + "a");
                dividers.Add(new Divider(path, s.Dir, r with { Top = edge, Bottom = next }));
                Place(s.B, r with { Top = next }, path + "b");
            }
        }
        Place(root, new PxRect(left, top, right, bottom), "");
        return new SplitLayout(panes, dividers);
    }

    /// One pixel per pane along dir: the least a subtree needs so no pane is empty.
    static int Ones(SplitNode n, SplitDir dir) => n switch
    {
        Split s when s.Dir == dir => Ones(s.A, dir) + Ones(s.B, dir),
        Split s => Math.Max(Ones(s.A, dir), Ones(s.B, dir)),
        _ => 1,
    };

    /// Fixes a tree read from disk: a missing root becomes one pane; bad ratios become clamped (NaN or out of range
    /// gives half and half); a split missing a child is replaced by the other; empty or repeated pane ids get new
    /// ones; splits deeper than MaxDepth fold into their first pane. Moved says where folded panes' tabs go.
    public static Repaired Repair(SplitNode? root)
    {
        var seen = new HashSet<Guid>();
        var moved = new Dictionary<Guid, Guid>();
        SplitNode? Fix(SplitNode? n, int depth)
        {
            switch (n)
            {
                case Pane p:
                    if (p.Id != Guid.Empty && seen.Add(p.Id)) return p;
                    var id = Guid.NewGuid();
                    seen.Add(id);
                    return new Pane(id);
                case Split s:
                    if (depth >= MaxDepth)
                    {
                        var keep = Fix(Panes(s).FirstOrDefault(), depth);
                        foreach (var other in Panes(s).Skip(1))
                            if (other.Id != Guid.Empty) moved.TryAdd(other.Id, ((Pane)keep!).Id);
                        return keep;
                    }
                    var a = Fix(s.A, depth + 1);
                    var b = Fix(s.B, depth + 1);
                    if (a is null || b is null) return a ?? b;
                    var dir = Enum.IsDefined(s.Dir) ? s.Dir : SplitDir.Horizontal;
                    var ratio = double.IsFinite(s.Ratio) && s.Ratio > 0 && s.Ratio < 1 ? s.Ratio : 0.5;
                    return new Split(dir, Math.Clamp(ratio, MinRatio, MaxRatio), a, b);
                default:
                    return null;
            }
        }
        var fixedRoot = Fix(root, 0) ?? new Pane(Guid.NewGuid());
        foreach (var k in moved.Keys.Where(k => Contains(fixedRoot, k)).ToList()) moved.Remove(k);
        return new Repaired(fixedRoot, moved);
    }

    static SplitNode Replace(SplitNode n, Guid id, Func<Pane, SplitNode> with) => n switch
    {
        Pane p when p.Id == id => with(p),
        Split s => s with { A = Replace(s.A, id, with), B = Replace(s.B, id, with) },
        _ => n,
    };
}
