namespace FocusApp;

/// What a pane in the overview shows for its tab.
public enum Preview
{
    /// A DWM thumbnail of the window as it is now (it is on screen).
    Live,
    /// The last picture Focus took of it while it was on screen (it is hidden now).
    LastSeen,
    /// Only its icon: no call takes its handle.
    IconOnly,
}

public enum PreviewKind { App, Web, Closed }

/// Focus's own records about a tab, all read before the overview opens: nothing here asks the window.
/// ExeFile: WindowTab.ExeFile (the exe file name verbatim, null when unreadable). Shown: on screen when the
/// overview opened. Protected: it asked Windows to keep it out of captures (display affinity).
public readonly record struct PreviewFacts(string? ExeFile, PreviewKind Kind = PreviewKind.App, bool Released = false,
    bool ViaHelper = false, bool HelperStopped = false, bool Shown = false, bool Protected = false);

/// An axis-aligned rect in device-independent units, kept free of WPF so the tests can use it.
public readonly record struct OvRect(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public bool Contains(double x, double y) => x >= X && x < Right && y >= Y && y < Bottom;
}

/// The overview's camera: world point p goes to screen point p * Scale + (Dx, Dy).
public readonly record struct OvCamera(double Scale, double Dx, double Dy)
{
    public static readonly OvCamera Identity = new(1, 0, 0);
    public OvRect Map(OvRect r) => new(r.X * Scale + Dx, r.Y * Scale + Dy, r.W * Scale, r.H * Scale);
    public (double X, double Y) Unmap(double x, double y) => ((x - Dx) / Scale, (y - Dy) / Scale);
}

/// One view's tile, in world units: its name label above, its frame, and its panes inside the frame.
public sealed record OvTile(string ViewId, OvRect Label, OvRect Frame, IReadOnlyList<(string PaneId, OvRect Rect)> Panes);

/// Where a click lands: a view, and the pane in it (null: the view as it was).
public readonly record struct OvLand(string ViewId, string? PaneId);

/// Layout plan for one view card's tab chip strip: ordered tab indices shown as chips, indices collapsed
/// into the +N overflow chip, and indices matching the active overview filter.
public sealed record OvChipPlan(
    IReadOnlyList<int> Visible,
    IReadOnlyList<int> Overflow,
    IReadOnlySet<int> Matching);

/// The overview's pure rules (fractal PR 7): the Hands off gate for pictures, the grid of views, and the camera.
public static class OverviewRules
{
    public const double ChipStripHeight = 26;
    public const double MinPreviewHeight = 36;
    public const double ChipMinWidth = 72;
    public const double ChipGap = 4;
    public const double OverflowChipWidth = 32;
    public const double StripPadX = 4;
    /// The one Hands off gate for overview pictures. Fails closed: an exe name Focus couldn't read, or one on the
    /// list, gives IconOnly, whether the list is empty or not. Admin windows (ViaHelper) are Live only (Medium
    /// can't read their pixels, so never LastSeen). Web pages and closed tabs have no app window: IconOnly.
    /// OverviewThumbs.Register (DwmRegisterThumbnail) and LastSeen.Capture (CaptureAsync) must call this first,
    /// then check the pid as HideRule does, before any other call on the window.
    public static Preview Preview(PreviewFacts f, HandsOffList list)
    {
        if (f.Kind != PreviewKind.App || f.Released) return FocusApp.Preview.IconOnly;
        if (f.ExeFile is not { Length: > 0 } exe || exe == "?" || list.Matches(exe)) return FocusApp.Preview.IconOnly;
        if (f.Protected || f.HelperStopped) return FocusApp.Preview.IconOnly;
        if (f.ViaHelper) return f.Shown ? FocusApp.Preview.Live : FocusApp.Preview.IconOnly;
        return f.Shown ? FocusApp.Preview.Live : FocusApp.Preview.LastSeen;
    }

    /// Columns and rows for n views: the layout giving the biggest tiles of the screen's aspect (w / h) in the
    /// area, with gap between and around tiles and a label strip above each. Ties go to more columns (wider).
    public static (int Cols, int Rows) Grid(int n, double areaW, double areaH, double aspect, double gap = 0, double label = 0)
    {
        if (n <= 0) return (0, 0);
        var best = (Cols: 1, Rows: n);
        var bestW = -1.0;
        for (var cols = 1; cols <= n; cols++)
        {
            var rows = (n + cols - 1) / cols;
            if (cols > 1 && (n + cols - 2) / (cols - 1) == rows) continue; // same rows, more empty cells
            var w = TileWidth(cols, rows, areaW, areaH, aspect, gap, label);
            if (w >= bestW - 1e-9) { bestW = w; best = (cols, rows); }
        }
        return best;
    }

    static double TileWidth(int cols, int rows, double areaW, double areaH, double aspect, double gap, double label) =>
        Math.Max(0, Math.Min((areaW - (cols + 1) * gap) / cols, ((areaH - (rows + 1) * gap) / rows - label) * aspect));

    /// Each view's frame in the area (world units), row by row; the grid is centred, and so is a short last row.
    /// The label strip sits above each frame (Label = frame.Y - label).
    public static List<OvRect> Tiles(int n, OvRect area, double aspect, double gap = 0, double label = 0)
    {
        var tiles = new List<OvRect>(Math.Max(n, 0));
        // No tiles for an empty area or an aspect that isn't a positive number (a 0x0 read during a DPI change).
        if (n <= 0 || !Positive(aspect) || !Positive(area.W) || !Positive(area.H)) return tiles;
        var (cols, rows) = Grid(n, area.W, area.H, aspect, gap, label);
        var w = TileWidth(cols, rows, area.W, area.H, aspect, gap, label);
        var h = w / aspect;
        var cellH = label + h;
        var top = area.Y + (area.H - (rows * cellH + (rows - 1) * gap)) / 2;
        for (var i = 0; i < n; i++)
        {
            int row = i / cols, col = i % cols;
            var inRow = Math.Min(cols, n - row * cols);
            var left = area.X + (area.W - (inRow * w + (inRow - 1) * gap)) / 2;
            tiles.Add(new(left + col * (w + gap), top + row * (cellH + gap) + label, w, h));
        }
        return tiles;
    }

    /// A pane's rect inside its view's tile: where it sits in the real window, scaled onto the tile.
    /// A window with no size gives the whole tile, never Infinity or NaN.
    public static OvRect PaneInTile(OvRect paneOnScreen, OvRect windowOnScreen, OvRect tile)
    {
        if (!Positive(windowOnScreen.W) || !Positive(windowOnScreen.H)) return tile;
        double sx = tile.W / windowOnScreen.W, sy = tile.H / windowOnScreen.H;
        return new(tile.X + (paneOnScreen.X - windowOnScreen.X) * sx, tile.Y + (paneOnScreen.Y - windowOnScreen.Y) * sy,
            paneOnScreen.W * sx, paneOnScreen.H * sy);
    }

    /// The camera that shows the world rect on the screen rect: as big as fits with its aspect kept, centred.
    /// Fit(tile, window) starts the zoom out with the tile exactly on the real window; Fit(area, area) is the grid.
    public static OvCamera Fit(OvRect world, OvRect screen)
    {
        // Either rect empty, negative or not finite: Identity, never a 0 scale (Unmap divides by it) or a mirror.
        if (!Positive(world.W) || !Positive(world.H) || !Positive(screen.W) || !Positive(screen.H)) return OvCamera.Identity;
        var s = Math.Min(screen.W / world.W, screen.H / world.H);
        return new(s, screen.X + (screen.W - world.W * s) / 2 - world.X * s, screen.Y + (screen.H - world.H * s) / 2 - world.Y * s);
    }

    static bool Positive(double v) => double.IsFinite(v) && v > 0;

    /// What a click at a screen point picks: a pane (that view, that pane focused), else a tile's frame or name
    /// (the view as it was), else null (empty space: back to the view you came from).
    public static OvLand? Land(double x, double y, OvCamera camera, IEnumerable<OvTile> tiles)
    {
        var (wx, wy) = camera.Unmap(x, y);
        foreach (var t in tiles)
        {
            foreach (var (pane, rect) in t.Panes)
                if (rect.Contains(wx, wy)) return new(t.ViewId, pane);
            if (t.Frame.Contains(wx, wy) || t.Label.Contains(wx, wy)) return new(t.ViewId, null);
        }
        return null;
    }

    /// Splits a view tile into the top preview rect (panes & DWM live thumbnails) and the bottom tab chip strip.
    /// Preview.Bottom <= ChipStrip.Y always, so DWM thumbnails never overlap the chips. Returns a zero-height
    /// chip strip when hasTabs is false or the tile is too small to preserve a readable preview above the strip.
    public static (OvRect Preview, OvRect ChipStrip) SplitTile(OvRect tile, bool hasTabs,
        double stripHeight = ChipStripHeight, double minPreviewHeight = MinPreviewHeight)
    {
        if (!hasTabs || !Positive(tile.W) || !Positive(tile.H) || !Positive(stripHeight))
            return (tile, new OvRect(tile.X, tile.Bottom, Math.Max(0, tile.W), 0));
        var minPrev = double.IsFinite(minPreviewHeight) && minPreviewHeight > 0 ? minPreviewHeight : 0;
        if (tile.H < stripHeight + minPrev)
            return (tile, new OvRect(tile.X, tile.Bottom, tile.W, 0));
        var previewH = tile.H - stripHeight;
        return (
            new OvRect(tile.X, tile.Y, tile.W, previewH),
            new OvRect(tile.X, tile.Y + previewH, tile.W, stripHeight));
    }

    /// Whether a single tab title matches a non-empty overview filter (case-insensitive).
    public static bool MatchesTab(string? tabTitle, string? filter) =>
        !string.IsNullOrEmpty(filter)
        && !string.IsNullOrEmpty(tabTitle)
        && tabTitle.Contains(filter, StringComparison.CurrentCultureIgnoreCase);

    /// Whether a view matches the overview filter: empty filter matches all views; otherwise matches when the
    /// view name OR any of its tab titles contains the filter (case-insensitive).
    public static bool MatchesView(string? viewName, IEnumerable<string?>? tabTitles, string? filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        if (!string.IsNullOrEmpty(viewName) && viewName.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
            return true;
        if (tabTitles == null) return false;
        foreach (var title in tabTitles)
            if (!string.IsNullOrEmpty(title) && title.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
                return true;
        return false;
    }

    /// Plans which tab chips fit in stripWidth and which overflow into the +N chip. Matching tabs are pushed to
    /// the front (in original order) when filtering; without a filter, an active tab that would otherwise overflow
    /// is kept visible in the last visible slot so the active tab stays obvious.
    public static OvChipPlan PlanChips(IReadOnlyList<string?> tabTitles, double stripWidth, string? filter = null,
        int activeIndex = -1, double minChipWidth = ChipMinWidth, double gap = ChipGap,
        double overflowWidth = OverflowChipWidth, double padX = StripPadX)
    {
        var n = tabTitles.Count;
        if (n == 0 || !Positive(stripWidth))
            return new OvChipPlan([], [], new HashSet<int>());

        var matching = new HashSet<int>();
        if (!string.IsNullOrEmpty(filter))
        {
            for (var i = 0; i < n; i++)
                if (MatchesTab(tabTitles[i], filter)) matching.Add(i);
        }

        var ordered = new List<int>(n);
        if (matching.Count > 0)
        {
            for (var i = 0; i < n; i++) if (matching.Contains(i)) ordered.Add(i);
            for (var i = 0; i < n; i++) if (!matching.Contains(i)) ordered.Add(i);
        }
        else
        {
            for (var i = 0; i < n; i++) ordered.Add(i);
        }

        var usable = Math.Max(0, stripWidth - 2 * Math.Max(0, padX));
        var step = Math.Max(1, minChipWidth) + Math.Max(0, gap);
        var maxNoOverflow = (int)Math.Floor((usable + Math.Max(0, gap)) / step);
        int visibleCount;
        if (n <= maxNoOverflow || (n == 1 && usable >= overflowWidth))
            visibleCount = n;
        else if (usable < overflowWidth)
            visibleCount = 0;
        else
            visibleCount = Math.Clamp((int)Math.Floor((usable - overflowWidth) / step), 0, n);

        if (matching.Count == 0 && activeIndex >= 0 && activeIndex < n && visibleCount > 0 && visibleCount < n)
        {
            var pos = ordered.IndexOf(activeIndex);
            if (pos >= visibleCount)
            {
                ordered.RemoveAt(pos);
                ordered.Insert(visibleCount - 1, activeIndex);
            }
        }

        return new OvChipPlan(ordered.Take(visibleCount).ToList(), ordered.Skip(visibleCount).ToList(), matching);
    }
}
