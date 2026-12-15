namespace FocusApp;

/// Pure rules for Focus's title-bar crop (a window region), so the tests can check them without Win32.
public static class CropRules
{
    /// AttachedWindow.TurnFrameOff: its record couldn't be saved with the frame off at failedAt (0: never), so the
    /// frame stayed on. Tried again only once a save has worked since (lastSavedAt), or FrameRetryMs later: an
    /// unwritable attached-windows.json would otherwise flicker the frame and try the disk on every layout.
    public const long FrameRetryMs = 10_000;
    public static bool MayTryFrameOff(long failedAt, long lastSavedAt, long now) =>
        failedAt == 0 || lastSavedAt > failedAt || now - failedAt >= FrameRetryMs;

    /// WindowGuard.Publish: a window is attached again while an older record of it is still kept. Does the new
    /// record take over the old one's crop (CanCrop, and the region on the window counted as Focus's)? Capture saw
    /// that region and so said CanCrop false: without this, nothing would ever remove it and the title bar would
    /// stay cut away.
    /// - pending: the old record's removal still waits on a hung app. Whatever is on the window now, the region
    ///   is Focus's (or will be gone), and the new record must be able to crop again once it's done.
    /// - crop left (given back already, the removal threw or wasn't done): only when the old record can crop, its
    ///   region wasn't removed since, a region is on the window now, and the old record counts it as its own
    ///   (a region this run set has to match; a record read back from disk has no box, so any region counts).
    public static bool TakesOverCrop(bool oldPending, bool oldGiven, bool oldCanCrop, bool oldRemoved,
        bool regionNow, bool oldOwnsRegion) =>
        oldPending || oldGiven && oldCanCrop && !oldRemoved && regionNow && oldOwnsRegion;

    /// Does the window draw its own title bar and caption buttons, so DWM's frame can go off while its title bar
    /// is shown (ViewWindow.PlaceFrameless) without changing how it looks? Chromium and Electron windows
    /// (Chrome_WidgetWin_*: Brave, Chrome, Edge, VS Code, T3 Code) whose client area reaches the top of their
    /// visible frame: they paint the bar and buttons themselves. Any other app keeps DWM's frame: measured on this PC
    /// (26H2, 2026-11-28) with DWM's frame off, a classic title bar turns into Windows' old basic frame, and caption
    /// buttons DWM draws over a self-drawn bar (Notepad, Explorer) are gone. clientTop, visibleTop: screen pixels.
    public static bool DrawsOwnFrame(string windowClass, int clientTop, int visibleTop) =>
        windowClass.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) && clientTop <= visibleTop;

    /// Is there a title bar above the window's content for the crop to cut (owner, build fractal-i: File Explorer)?
    /// cropTop: TitleBars.Measure's top (rows from the window's top to its first row that isn't caption; never above
    /// bordersTop, where its probes start); bordersTop: the invisible top border (AttachedWindow.Borders). Equal: the
    /// content reaches the visible top, as in an app that extends DWM's frame into its client area and has DWM draw
    /// its caption buttons there (Explorer's tab row; likely Settings and other WinUI/DirectUI apps). A crop always
    /// turns DWM's frame off (AttachedWindow.ApplyCrop), and with it off user32 paints Windows' basic caption, title
    /// and classic buttons over that content at every non-client paint, while the region only trims invisible
    /// borders. Such a window is never cropped: DWM's frame stays on, no region, placed inside its body (NoBarHow).
    /// Equality only (review-288 N1): an app that answers a few rows of resize edge and then client would still be
    /// cropped frame off, its basic caption showing below the cut; none seen in the owner's logs (every other cut
    /// top is 38 px or more). If one shows, widen this to "cut less than the basic caption at this DPI".
    /// Placed inside its body it gets no region, so a pane smaller than its minimum size leaves it overflowing uncut
    /// (as any window with its title bar shown): it can't be cut without turning its frame off.
    public static bool NoBarToCut(int cropTop, int bordersTop) => cropTop <= bordersTop;

    /// How a NoBarToCut window went in (the pane layout line) and why its frame stayed on (FrameOnLine).
    public const string NoBarHow = "no title bar to cut, frame on, inside its body";
    public const string NoBarWhy = "no title bar to cut (its content reaches its top): no region, placed inside its body";

    /// The edge blockers cover the window's top resize edge too (EdgeBlockers.Place's cropped): its title bar is cut
    /// away, or it has none (NoBarHow): its invisible top border then lies inside the body, just under Focus's strip,
    /// and must not be grabbable (owner 2026-11-27, app edges not grabbable; review-288 M1). how: the layout's _asked.How.
    /// noBar: this layout found no bar to cut (ViewWindow._noBar). A move posted to a hung app (or one in its 2 s tail)
    /// leaves no how to compare, but the window is still laid out inside its body: its top edge stays covered (sweep 3, 3).
    public static bool TopEdgeCovered(bool cropped, string? how, bool noBar = false) =>
        cropped || how == NoBarHow || how == null && noBar;

    /// A crop ApplyCrop refused keeps its measurement while an earlier removal is under way (clearPending, issue #25)
    /// or when it was refused only because the app is hung or in its 2 s tail (refusedHung): the re-layout once it
    /// answers cuts it again (sweep 3, 1). Any other refusal drops it, and the window is laid out with its bar.
    public static bool KeepsMeasurement(bool clearPending, bool refusedHung) => clearPending || refusedHung;

    /// The region (window coordinates) that leaves only the window's visible frame: the window (screen) less its
    /// invisible borders (AttachedWindow.Borders). Taken from the window, not the content area: on a side that
    /// KeepOffResizeBorder cut back, the app lays its frame out inside the smaller window, so its border moves in.
    /// Clamped to the window; a window with no width or height (or a negative one: a layout rect taken while
    /// Focus was being minimised, owner crash 2026-11-28) gives an empty region instead of throwing.
    public static Box VisibleRegion(Box window, Box borders)
    {
        int w = Math.Max(0, window.Right - window.Left), h = Math.Max(0, window.Bottom - window.Top);
        return new Box(Math.Clamp(borders.Left, 0, w), Math.Clamp(borders.Top, 0, h),
            Math.Clamp(w - borders.Right, 0, w), Math.Clamp(h - borders.Bottom, 0, h));
    }

    /// A rectangle by its edges (Native.RECT without Win32, for the tests).
    public readonly record struct Box(int Left, int Top, int Right, int Bottom)
    {
        /// No width or no height: nothing to lay a window out in (ViewWindow skips the move).
        public bool IsEmpty => Right <= Left || Bottom <= Top;
    }

    /// A record that says it may not crop (Capture saw a region on the window, or Disown) may again when the window
    /// has no region now: nothing of the app's is there to mistake for Focus's, and a region it sets later still
    /// isn't Focus's box (AttachedWindow.IsOurs), so it's disowned again. Chromium sets a region only while
    /// maximized and Focus restores held windows, so T3 Code attached maximized was never cropped and kept DWM's
    /// shadow (owner 2026-11-28); a Chromium app maximized while held gives its crop up the same way. Each time the
    /// region is gone, but at most once per RecropGapMs (lastAt: when it last did, 0 never), so an app that keeps
    /// setting its own isn't cropped on and off at every layout. Never for an admin window, a record read back from
    /// disk (it can't tell its region from the app's), a removal still under way, or a frame Focus still has to set back.
    /// The app swapped Focus's crop for a region over its whole window (owner glitch reports 2026-12-04: Brave,
    /// Spotify and stremio-shell-ng, each "crop allowed again" after every switch). A Chromium window whose DWM frame
    /// is off sets a region of its own window rect when it is resized, so moving a cropped window to a new size
    /// replaced the crop; the next layout took that for the app's own shape (Disown), laid the window out with its
    /// title bar and DWM's frame and shadow back on, and only a later switch cropped it again. A region covering
    /// the whole window cuts nothing away: Focus may set its crop over it. Only asked once Focus had set one
    /// (CropBox), so an app that held its region from the start (Capture: CanCrop false) is never touched.
    /// box: the region's bounding box, width and height: the window's, all in window coordinates.
    /// simple: the region is one rectangle (GetWindowRgnBox's SIMPLEREGION). A shape whose bounding box is the whole
    /// window (Chromium's rounded-corner mask, set on every size change while its DWM frame is off: owner debug.log
    /// on build fractal-d, "region 0,0,1451,956 (shape), window 1451x956") is Shape: Focus sets its crop cut to the
    /// app's region (crop ∩ region), so the rounded corners stay and the title bar is cut, instead of giving
    /// cropping up and turning DWM's frame and shadow back on. A shape or rectangle that doesn't cover the whole
    /// window cuts something away and stays the app's own (review-274 L1). The caller only asks with a crop of
    /// Focus's set (CropBox).
    public static ReplacedCrop AppReplacedCrop(bool simple, Box box, int width, int height) =>
        width <= 0 || height <= 0 || box.Left > 0 || box.Top > 0 || box.Right < width || box.Bottom < height
            ? ReplacedCrop.No : simple ? ReplacedCrop.Rect : ReplacedCrop.Shape;

    /// Focus's crop was cut to the app's shape when the window was cutW x cutH, and it is w x h now: that shape was
    /// for another size, so the cut is set again (review-280 L2). An app that sets its mask once (Telegram, Hermes)
    /// would otherwise keep a grown window's right and bottom edges clipped, or a shrunk one's corners square.
    public static bool CutStale(int cutW, int cutH, int w, int h) => cutW != w || cutH != h;

    /// AppReplacedCrop's answer. No: the app's own region (Disown). Rect: Focus's crop replaces it. Shape: Focus's
    /// crop cut to the app's region.
    public enum ReplacedCrop { No, Rect, Shape }

    /// A frame-off window must never be left uncut over Focus's top bar and pane strips (owner, build fractal-e:
    /// blank bands where the tabs were). True when the window's region no longer stays inside the crop Focus asked
    /// for, on any edge: no region at all, or one reaching past it (the app's own whole-window shape, 0,0,W,H, put
    /// back after Focus's cut: the title bar, a frameless window's invisible borders or #283's overflow uncut).
    /// Focus's own cut to the app's shape is inside the ask. hasRegion: GetWindowRgnBox found one; region: its
    /// bounding box; asked: the crop asked for (both window coordinates).
    public static bool CropLost(bool hasRegion, Box region, Box asked) =>
        !hasRegion || region.Left < asked.Left || region.Top < asked.Top || region.Right > asked.Right
        || region.Bottom > asked.Bottom;

    /// What the check shortly after a frame-off layout does (ViewWindow.RunCropChecks). Skip: the window isn't shown
    /// here now (switched away, popped out, the view minimised): nothing is read, and the losses in a row start
    /// over. Held: still cut. Recut: lay it out again, which cuts the app's new shape (at most MaxRecuts times in a
    /// row). GiveUp: the app puts its region back after every cut, so the window goes back to fractal-d's behaviour
    /// for the rest of this run (StaysGivenUp): title bar shown with DWM's frame on (shadow, but Focus's strips stay
    /// visible), never a frame-off window left uncut. Later: GiveUp for a window that shapes itself
    /// (TopCut.AfterCheck): its frame stays off and it is cut once more after RecutLaterMs (review-287 S4).
    public enum LostCrop { Skip, Held, Recut, GiveUp, Later }
    public const int MaxRecuts = 1;
    public const int RecutLaterMs = 2000;
    public static LostCrop AfterLayoutCheck(bool shown, bool lost, int lostInARow) =>
        !shown ? LostCrop.Skip : !lost ? LostCrop.Held : lostInARow < MaxRecuts ? LostCrop.Recut : LostCrop.GiveUp;

    /// How long after the last frame-off layout of a burst (a drag, a resize, several panes) the crops are read
    /// again: long enough for the app's posted region change. Timed from the last layout, never the first
    /// (review-284 M1): a read straight after a layout's own re-set would pass a crop the app is about to replace.
    public const int CropCheckMs = 250;
    public static bool CheckDue(long lastLayoutAt, long now) => now - lastLayoutAt >= CropCheckMs;
    /// How much longer to wait before the check is due (at least 1 ms while it isn't).
    public static int CheckWaitMs(long lastLayoutAt, long now) =>
        CheckDue(lastLayoutAt, now) ? 0 : (int)Math.Max(1, CropCheckMs - (now - lastLayoutAt));

    /// A window whose crop was given up after a lost cut (CropLostThisRun) stays given up for this run, whatever its
    /// region and frame do next (review-284 M2): no crop again (MayCropAgain) and no frame off (FrameOnWhy), so a
    /// tab switch never covers the strips again. A new attach makes a new record and tries afresh.
    public static bool StaysGivenUp(bool cropLostThisRun) => cropLostThisRun;

    /// The debug.log line for a lost crop: the process name only, no title.
    public static string LostLine(string process, LostCrop what, int times) =>
        $"crop lost after layout [{process}]: the app's own region left it uncut ({Times(times)}), "
        + what switch
        {
            LostCrop.GiveUp => "title bar shown with its frame for the rest of this run",
            LostCrop.Later => $"left uncut, frame kept off, cut again once in {RecutLaterMs / 1000} s or at the next layout",
            _ => "cut again",
        };

    static string Times(int n) => n == 1 ? "once" : $"{n} times";

    /// cropLost: StaysGivenUp (review-284 M2).
    public static bool MayCropAgain(bool canCrop, bool viaHelper, bool live, bool clearPending, bool frameOff,
        bool regionNow, long now, long lastAt, bool cropLost = false) =>
        !StaysGivenUp(cropLost) && !canCrop && !viaHelper && live && !clearPending && !frameOff && !regionNow
        && (lastAt == 0 || now - lastAt >= RecropGapMs);

    public const int RecropGapMs = 5000;

    /// Why ViewWindow.PlaceFrameless kept a window's DWM frame on before asking anything of the window: its shadow
    /// then falls on Focus's bars (owner 2026-12-04, "the shadow is back"). Null: nothing in the way so far. Only
    /// Focus's own records: no call on the window.
    /// cropLost: StaysGivenUp (review-284 M2), named first.
    public static string? FrameOnWhy(bool canCrop, bool showsThrough, bool cropLost = false) =>
        StaysGivenUp(cropLost) ? "crop lost after every cut earlier this run" : !canCrop ? "a region of its own" : showsThrough ? "frame kept earlier this run" : null;

    /// A window TitleBars.DrawsOwnFrame said no to (review-270 M2): the numbers it decided on, but only for Chromium
    /// and Electron windows (Chrome_WidgetWin_*), the ones expected to say yes; any other keeps DWM's frame by design
    /// (null). clientOffset: client top below the window top; bordersTop: AttachedWindow.Borders().Top; frameOff:
    /// Focus had turned the frame off (its borders then come from the record, not DWM).
    public static string? NotSelfDrawnWhy(string windowClass, int clientOffset, int bordersTop, bool frameOff) =>
        windowClass.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)
            ? $"not self-drawn (client top +{clientOffset}, borders top {bordersTop}, frame {(frameOff ? "off" : "on")})"
            : null;

    /// The passive debug.log line for it: written when a window's reason first shows or changes (FrameOnDue).
    public static string FrameOnLine(string process, string why) => $"frame on [{process}]: {why}";

    /// A window's reason is logged once, and again only when it changes. null now: its frame went off, or it was
    /// never one to turn off (it keeps DWM's frame by design); nothing is logged.
    public static bool FrameOnDue(string? last, string? now) => now != null && now != last;

    /// AttachedWindow.ApplyCrop found DWM's frame drawn on a window whose frame Focus had turned off: something
    /// turned it back on since the last layout (the app itself, a theme or session change), and its shadow showed
    /// until this layout turned it off again.
    public static string FrameBackLine(string process, string how) => $"frame found on again [{process}] ({how}), turned off";
}
