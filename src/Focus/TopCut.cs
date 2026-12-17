namespace FocusApp;

/// Whether Focus's window region can hide part of an app window, and so whether the window may be placed past its
/// body (owner, build fractal-g: the Claude desktop app covered Focus's whole top bar in a popped-out view, its crop
/// read back as held). Pure.
///
/// Focus hides a title bar by placing the window that much above the body and cutting it off with a region
/// (ViewWindow.PlaceCropped); a frame-off window's invisible borders reach past the body the same way
/// (PanePlacement.Outer). That only works when the region clips everything the window shows. A guess, not yet seen
/// on the device: a translucent Chromium/Electron window (WS_EX_COMPOSITED, its DWM frame extended into the whole
/// client area) has DWM's backdrop fill its window rect past the region, so its cut-off band still covers Focus's
/// bars while the region reads back as Focus's. Such a window is treated as composed and never cut: it goes wholly
/// inside its body, its own top bar showing there. WS_EX_LAYERED and WS_EX_NOREDIRECTIONBITMAP windows are cut as
/// before (review-286 S1): widely used, and not known to escape a region; the styles line shows them on the device.
public static class TopCut
{
    public const long WS_EX_LAYERED = 0x80000, WS_EX_NOREDIRECTIONBITMAP = 0x00200000, WS_EX_COMPOSITED = 0x02000000;
    /// The extended styles of a window treated as drawn past a window region. Widened only from device evidence.
    public const long ComposedStyles = WS_EX_COMPOSITED;

    /// A region set on a window with this extended style hides what it cuts away. Read with GetWindowLongPtr (a
    /// static style read, no message to the app), after the Hands off check. shapesItself (ShapesItself): the app
    /// replaces Focus's region with its own, so a cut never holds: never cut either.
    public static bool RegionHides(long exStyle, bool shapesItself) => (exStyle & ComposedStyles) == 0 && !shapesItself;

    /// The app shapes its own window, so Focus's crop can't hide its title bar (owner 2026-12-07, after #280: every
    /// Chromium app's top band showed over Focus's bars; Chromium sets its own region at every WM_SIZE, after
    /// Focus's layout). Decided up front, at every layout, for every Chromium/Electron/CEF window (Chromium), Qt
    /// window (IsQtWindow; device evidence 2026-12-18: Telegram Desktop's Qt6121QWindowIcon paints a dark 1px
    /// horizontal border line across Focus's TopRow and a vertical line down the left side when cropped above the
    /// body, even though GetWindowRgnBox reports crop held), and Microsoft Office desktop window (IsOfficeWindow;
    /// device evidence 2026-12-18: Excel's XLMAIN paints a solid green horizontal line across the very top of Focus's
    /// TopRow when shifted above the body and cropped; Word, PowerPoint, and Classic Outlook share Office's custom
    /// NetUI frame), so even the first layout never cuts one: with a custom
    /// frame (Brave) and with the system frame too. review-287 M1 guessed a system-framed one keeps its crop; on the
    /// device Stremio Enhanced (Electron, system frame) put its own region over Focus's at each layout and its cut-off
    /// top still covered its pane's strip (owner, fractal-k: a blank band, no ⋯). Any other app once it has replaced
    /// Focus's crop ReplacedToShape times in a row (AttachedWindow.ReplacesCrop). Such a window goes wholly inside
    /// its body, its own title bar showing.
    public static bool ShapesItself(string windowClass, bool replacesCrop) =>
        replacesCrop || Chromium(windowClass) || IsQtWindow(windowClass) || IsOfficeWindow(windowClass);

    /// A Chromium, Electron or CEF window (Chrome_WidgetWin_*, matched exactly): never cut (owner decision 2026-12-07).
    public static bool Chromium(string windowClass) => windowClass.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal);

    /// A Microsoft Office desktop window (Excel XLMAIN, Word OpusApp, PowerPoint PPTFrameClass, Classic Outlook
    /// rctrl_renwnd32): never cut (device evidence 2026-12-18: when shifted above Host.Top and cropped, Excel's custom
    /// Office frame paints a solid green horizontal border line right across the top of Focus's TopRow).
    public static bool IsOfficeWindow(string windowClass) =>
        windowClass is "XLMAIN" or "OpusApp" or "PPTFrameClass" or "rctrl_renwnd32";

    /// A Qt window (Qt&lt;digits&gt;QWindowIcon, e.g. Telegram Desktop's Qt6121QWindowIcon): never cut (device evidence
    /// 2026-12-18: when shifted above Host.Top and cropped, Telegram's Windows 11 DWM border/shadow still paints a dark
    /// horizontal line across Focus's TopRow and a vertical line down the left side beside the view pill).
    public static bool IsQtWindow(string windowClass)
    {
        const string Prefix = "Qt", Suffix = "QWindowIcon";
        if (string.IsNullOrEmpty(windowClass)
            || windowClass.Length <= Prefix.Length + Suffix.Length
            || !windowClass.StartsWith(Prefix, StringComparison.Ordinal)
            || !windowClass.EndsWith(Suffix, StringComparison.Ordinal))
            return false;
        for (var i = Prefix.Length; i < windowClass.Length - Suffix.Length; i++)
            if (!char.IsAsciiDigit(windowClass[i])) return false;
        return true;
    }

    /// An app that put its own region over Focus's crop at this many reads in a row (ReplacedInARow) shapes its
    /// window itself. Two, not one: an app that sets its mask once (Telegram) keeps its cut, which then holds.
    public const int ReplacedToShape = 2;

    /// The replacements in a row after one more read of the region: ours (Focus's own region found on, or its
    /// crop found held) starts the count over, so replacements hours apart (a maximise, a DPI change) never add up
    /// (review-287 S1).
    public static int ReplacedInARow(int inARow, bool ours) => ours ? 0 : inARow + 1;

    /// Lay the window out once more (ViewWindow.QueueInsideLayout): it turned out to shape itself during a layout that
    /// had read the old rule (regionHides) and so cut it.
    public static bool FlippedInLayout(bool before, bool after, bool regionHides) => !before && after && regionHides;

    /// What the check after a layout does with a window that shapes itself (review-287 S2): never GiveUp, which would
    /// turn its frame and shadow back on for the rest of the run. Later instead: logged, its frame stays off, and its
    /// overflow is cut once more after a delay (review-287 S4) and again at the next layout.
    public static CropRules.LostCrop AfterCheck(CropRules.LostCrop what, bool shapesItself) =>
        shapesItself && what == CropRules.LostCrop.GiveUp ? CropRules.LostCrop.Later : what;

    /// ApplyCrop's early return records the region on the window as a new ask (review-287 N3) only when Focus already
    /// had a crop and the region is a rectangle: the app's own mask (shape) stays the app's, never taken for Focus's
    /// crop and removed later (review-287 S5, review-280 N2).
    public static bool RecordsAsk(bool sameAsk, bool hadCrop, bool shape) => !sameAsk && hadCrop && !shape;

    /// The invisible borders a window is placed with: its own when the region hides what reaches past the body,
    /// none otherwise (its window rect is then the body itself).
    public static PxRect Borders(PxRect borders, bool regionHides) => regionHides ? borders : default;

    /// The window rect for a cropped window (crop: what the region cuts away on each side) in body: past the body by
    /// the cut on each side, above it by crop's top. Only ever asked for a window whose region hides (PlaceCropped
    /// returns before it for one that doesn't).
    public static PxRect CutRect(PxRect body, PxRect crop) =>
        new(body.Left - crop.Left, body.Top - crop.Top, body.Right + crop.Right, body.Bottom + crop.Bottom);

    /// The styles line is written first for a window tab (last: the ex-style last written, null for none), then again
    /// only when what Focus does with it changes (the WS_EX_COMPOSITED bit or ShapesItself), never for other bits an
    /// app flips, such as WS_EX_LAYERED for a fade (review-286 R1).
    public static bool StylesDue((long Ex, bool Shapes)? last, long exStyle, bool shapesItself) =>
        last is not { } l || Why(l.Ex, l.Shapes) != Why(exStyle, shapesItself);

    /// The debug.log line for a window's styles (StylesDue): the process name only.
    /// chromium (Chromium): the reason says so.
    public static string StylesLine(string process, long style, long exStyle, bool shapesItself, bool chromium = false) =>
        $"window styles [{process}]: style 0x{style:X}, ex 0x{exStyle:X}, {Why(exStyle, shapesItself, chromium)}";

    /// The passive watch's line (ViewWindow.CheckCropsNow, crop-diagnosis c): a window Focus still cuts lost its crop
    /// while Focus was idle. region: its bounding box, null for none; w, h: its size now; laidW, laidH: at its last
    /// layout, msSince before. Process name only.
    public static string GoneLine(string process, CropRules.Box? region, bool simple, int w, int h, int laidW, int laidH,
        long msSince, bool foreground) =>
        $"crop gone between layouts [{process}]: "
        + (region is { } r ? $"region {r.Left},{r.Top},{r.Right},{r.Bottom} ({(simple ? "rectangle" : "shape")})" : "no region")
        + $", window {w}x{h} (laid out {laidW}x{laidH}), "
        + (msSince / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
        + $" s after its last layout, size changed since: {YesNo(w != laidW || h != laidH)}, foreground: {YesNo(foreground)}";

    /// The check shortly after a layout found the crop still on (ViewWindow.RunCropChecks): once per tab show.
    public static string HeldLine(string process, CropRules.Box region, long msAfter) =>
        $"crop held at check [{process}]: region {region.Left},{region.Top},{region.Right},{region.Bottom}, {msAfter} ms after layout";

    static string YesNo(bool b) => b ? "yes" : "no";

    static string Why(long exStyle, bool shapesItself, bool chromium = false) =>
        (exStyle & ComposedStyles) != 0 ? "treated as composed: never cut, placed inside its body"
        : shapesItself && chromium ? "a Chromium/Electron window: never cut, placed inside its body with its own title bar"
        : shapesItself ? "the app sets its own region: never cut, placed inside its body" : "region hides its cut";
}
