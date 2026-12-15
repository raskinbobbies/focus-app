using System.Text.Json.Nodes;

namespace FocusApp;

/// A screen rectangle in physical pixels (right and bottom exclusive), so the rules below need no Windows types.
public readonly record struct Box(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// The view overlay's pill as the quick switcher opened from its search section lines up with it (physical pixels):
/// the pill window's rectangle, its monitor's work area, its card's left edge from its window's, and the gap.
public readonly record struct SwitcherAnchor(Box Pill, Box Work, int PillInset, int Gap);

/// Where the view overlay was left on a monitor: its top-left, from that monitor's work area's top-left.
public readonly record struct OverlaySpot(int X, int Y);

/// When the view overlay is first placed: once it has both its window handle and its laid-out size. WPF raises
/// Loaded before SourceInitialized for this window (SizeToContent lays it out while the handle is made), so
/// placing on Loaded alone ran with no handle, did nothing, and left it where SourceInitialized moved it: the
/// work area's top-left (owner, build 27p). Each call says whether to place now; true only once.
public sealed class OverlayStart
{
    bool _handle, _loaded, _placed;
    public bool HandleReady() { _handle = true; return Ready(); }
    public bool Loaded() { _loaded = true; return Ready(); }
    bool Ready()
    {
        if (!_handle || !_loaded || _placed) return false;
        return _placed = true;
    }
}

/// The pure parts of the view overlay (ViewOverlay.cs, Decision 16): where it goes on a monitor, and
/// whether a press on it was a click or a drag. Kept free of windows so the tests can run them.
public static class OverlayPlace
{
    /// The saved spot's key: the monitor's device name and its bounds, so a monitor that changed
    /// resolution or moved in the layout starts at the default spot again instead of off its edge.
    public static string MonitorKey(string device, Box bounds) =>
        $"{device}@{bounds.Left},{bounds.Top},{bounds.Width}x{bounds.Height}";

    /// The top-left that puts a w×h box at (x, y) fully inside work; pinned to work's top-left when
    /// the box is bigger than it.
    public static (int X, int Y) Clamp(int x, int y, int w, int h, Box work) =>
        (Math.Max(work.Left, Math.Min(x, work.Right - w)), Math.Max(work.Top, Math.Min(y, work.Bottom - h)));

    /// No saved spot (owner, 2026-11-27): the bottom-right corner of the work area, a margin in from its edges,
    /// so just above a bottom taskbar, and still bottom-right of the work area with the taskbar elsewhere.
    public static (int X, int Y) Default(int w, int h, Box work, int margin) =>
        Clamp(work.Right - margin - w, work.Bottom - margin - h, w, h, work);

    /// A saved spot (or the default) on that monitor, clamped on screen.
    public static (int X, int Y) At(OverlaySpot? spot, int w, int h, Box work, int margin) =>
        spot is { } s ? Clamp(work.Left + s.X, work.Top + s.Y, w, h, work) : Default(w, h, work, margin);

    /// The spot to save for a box at (x, y) on a monitor with work area work.
    public static OverlaySpot SpotOf(int x, int y, Box work) => new(x - work.Left, y - work.Top);

    /// Whether the pill hides (owner, 2026-11-27): always while the taskbar, Start or search is in front; for a
    /// window full screen on its monitor only with Settings → Hide view overlay in full-screen apps on (off by
    /// default: it stays shown, raised above the full-screen window).
    public static bool Hides(bool fullScreen, bool hideInFullScreen, bool taskbarInFront) =>
        taskbarInFront || fullScreen && hideInFullScreen;

    /// The pointer moved far enough from where the button went down to be a drag (Windows' drag
    /// rectangle, SM_CXDRAG × SM_CYDRAG); anything less is a click.
    public static bool IsDrag(int dx, int dy, int dragX, int dragY) => Math.Abs(dx) > dragX || Math.Abs(dy) > dragY;

    /// Which way the list of views opens from the pill (owner, 2026-11-28): toward the side with more room. Up
    /// from a pill in the lower half of its work area (its middle below the work area's middle), down from one
    /// in the upper half (or exactly in the middle). The pill's chevron asks this too, so the two always agree.
    /// "The other side when the preferred one doesn't fit" needs no case of its own: the preferred side always
    /// has at least as much room, so when the list doesn't fit there it doesn't fit the other way either, and
    /// ListAt clamps it (the tests check this).
    public static bool OpensUp(Box pill, Box work) => pill.Top + pill.Bottom > work.Top + work.Bottom;

    /// The height (pixels) the list of views' window has on the side it opens, OpensUp's: from gap past the pill
    /// to the work area's edge. Never below 0.
    public static int ListRoom(Box pill, Box work, int gap) =>
        Math.Max(0, OpensUp(pill, work) ? pill.Top - gap - work.Top : work.Bottom - pill.Bottom - gap);

    /// Where the list of views (a w×h window) opens: gap past the pill, the way OpensUp says, with its visible
    /// card's left edge on the pill's visible card's. pillInset and listInset: each window's transparent room
    /// for its shadow left of its card (pixels; both are the same on the right). Clamped into the work area,
    /// so near the right edge it shifts left; the card may reach as close to the work area's sides as the
    /// pill's card can (only see-through shadow room goes past), so it lines up at the left edge too.
    public static (int X, int Y) ListAt(Box pill, int w, int h, Box work, int gap, int pillInset = 0, int listInset = 0)
    {
        var y = OpensUp(pill, work) ? pill.Top - gap - h : pill.Bottom + gap;
        var slack = listInset - pillInset;
        return Clamp(pill.Left + pillInset - listInset, y, w, h, work with { Left = work.Left - slack, Right = work.Right + slack });
    }

    /// The quick switcher opened from the pill's search section (added 2026-11-29, owner): its width in DIPs, so its
    /// card is as wide as the pill's card (pillCard pixels at dpi) and both edges line up; never narrower than min.
    /// margins: the switcher's shadow room left and right of its card (DIPs).
    public static double SearchWidth(int pillCard, uint dpi, double margins, double min) =>
        Math.Max(min, pillCard * 96.0 / dpi + margins);

    /// The tallest the switcher's list may be (DIPs) so the whole switcher fits on the side it opens (ListRoom,
    /// room pixels at dpi; OpensUp picks the side with more room): around is everything else in its height (DIPs).
    /// At most most; down to 0 (the box alone) rather than reach over the pill. A side with less room than around
    /// can't hold even the box: then the work area clamps it over the pill.
    public static double SearchListHeight(int room, uint dpi, double around, double most) =>
        Math.Max(0, Math.Min(most, Math.Floor(room * 96.0 / dpi - around)));

    /// Esc or a second click on the search section gives the keyboard back to the window that had it before: only
    /// to one that is shown and not minimised, and never to Focus's own windows that don't take activation (the
    /// pill, its lists).
    public static bool CanGiveBackTo(bool visible, bool minimised, bool ownNoActivate) => visible && !minimised && !ownNoActivate;

    /// settings.json's saved spots: { "<monitor key>": { "X": 10, "Y": 20 } }. An entry this build can't
    /// read (hand-edited, a stray string) is skipped, not the whole file.
    public static Dictionary<string, OverlaySpot> ParseSpots(JsonObject? json)
    {
        var spots = new Dictionary<string, OverlaySpot>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in json ?? new JsonObject())
            if (value is JsonObject o && o["X"] is JsonValue x && x.TryGetValue<int>(out var sx)
                && o["Y"] is JsonValue y && y.TryGetValue<int>(out var sy))
                spots[key] = new OverlaySpot(sx, sy);
        return spots;
    }

    /// A late read of settings.json (Settings.ReadLate): the file's spots for monitors this run hasn't
    /// saved one for; a spot saved this run wins. Returns how many were taken.
    public static int MergeSpots(Dictionary<string, OverlaySpot> run, IReadOnlyDictionary<string, OverlaySpot> file)
    {
        var n = 0;
        foreach (var (k, v) in file) if (run.TryAdd(k, v)) n++;
        return n;
    }

    // The shell's own windows that come to the front when the taskbar is used (owner, 2026-11-27): each
    // class with the processes that own it. Hovering never makes them the foreground, so it doesn't count.
    static readonly Dictionary<string, string[]> TaskbarClasses = new(StringComparer.Ordinal)
    {
        ["Shell_TrayWnd"] = ["explorer"],                       // the taskbar
        ["Shell_SecondaryTrayWnd"] = ["explorer"],              // the taskbar on another monitor
        ["NotifyIconOverflowWindow"] = ["explorer"],            // the tray overflow (Windows 10)
        ["TopLevelWindowForOverflowXamlIsland"] = ["explorer"], // the tray overflow (Windows 11)
        ["TaskListThumbnailWnd"] = ["explorer"],                // taskbar thumbnails
        ["DV2ControlHost"] = ["explorer"],                      // a jump list (classic)
        // Start, search, jump lists, quick settings and notifications
        ["Windows.UI.Core.CoreWindow"] = ["StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost"],
    };

    /// The foreground window (class cls, its process's name as Process.ProcessName gives it) is the taskbar
    /// or something opened from it: the overlay steps aside until the foreground moves on. process is only
    /// asked for a class on the list.
    public static bool IsTaskbarUi(string cls, Func<string> process) =>
        TaskbarClasses.TryGetValue(cls, out var owners)
        && owners.Contains(process(), StringComparer.OrdinalIgnoreCase);

    /// How long the taskbar itself (or a thumbnail) must stay in front before the overlay hides for it.
    public static readonly TimeSpan TaskbarSettle = TimeSpan.FromMilliseconds(300);

    /// Clicking a taskbar button or thumbnail makes the taskbar the foreground for a moment, then the app:
    /// hiding at once would blink the pill on every click. So for these the overlay waits TaskbarSettle and
    /// hides only if the taskbar is still in front. Start, search, the tray overflow and jump lists hide at
    /// once (they open over the pill's corner).
    public static bool WaitsBeforeHiding(string cls) =>
        cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TaskListThumbnailWnd";
}
