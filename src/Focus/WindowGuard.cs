using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusApp;

/// Everything needed to give one attached window back, and to recognise that window later
/// (an HWND alone can be reused by an unrelated window after the app closes).
public sealed class AttachedWindow
{
    /// Whether its calls are posted (HungRule, WindowOps.Posting), and whether a posted hide may not have landed yet
    /// (WindowOps.HidePending). In memory only (not public: never saved), UI thread.
    internal readonly PostedCalls Posted = new();
    internal bool HidePosted;
    /// The incoming tab was put over it once for this posted hide (HungRule.RaiseOverPendingHide).
    internal bool RaisedOverPendingHide;

    public long Hwnd { get; set; }
    public uint Pid { get; set; }
    public long ProcessStart { get; set; }
    public long OriginalOwner { get; set; }
    /// The Focus window that owned it, so a restore after a crash only touches windows still owned by it.
    public long Host { get; set; }
    public Native.WINDOWPLACEMENT Placement { get; set; }
    /// False if GetWindowPlacement failed: release then just shows the window where it is.
    public bool HasPlacement { get; set; }
    /// The window had no region of its own when attached, so Focus may crop its title bar with one
    /// (Decision 12), and any region it has while recorded here is Focus's to remove. False in files
    /// written before hidden title bars, so those never touch a region.
    public bool CanCrop { get; set; }
    /// Focus turned DWM's frame off for the crop (Native.SetDwmFrame): the policy to set back when the
    /// crop goes, also after a crash (RestoreOrphans). Null: Focus hasn't touched it. Saved, so the next
    /// start knows it was Focus's doing.
    public int? FramePolicy { get; set; }
    [JsonIgnore] public bool FrameOff => FramePolicy != null;
    /// The last ApplyCrop found DWM's frame drawn while FrameOff: something turned it back on since. In memory only.
    [JsonIgnore] public bool FoundFrameOn { get; private set; }
    /// The last ApplyCrop set no region because the window's calls are posted (HungRule): its frame-on reason.
    [JsonIgnore] internal bool RefusedHung { get; private set; }
    /// The window's invisible borders, read just before its frame went off (DWM reads none while it's
    /// off), and the DPI they were read at. In memory only.
    [JsonIgnore] public Native.RECT? FrameBorders { get; internal set; }
    [JsonIgnore] public uint FrameBordersDpi { get; internal set; }

    /// The invisible resize borders: as read before Focus turned the frame off (scaled to the window's
    /// DPI now), or from DWM. Either way in physical pixels, as Focus (per-monitor aware) reads them, not
    /// in the app's own coordinates. A DPI-unaware app reads 96 on every monitor (Windows scales it as a
    /// bitmap), so its borders are never rescaled: on a monitor with another DPI they're off by that step
    /// until the frame is next turned off while drawn (ApplyCrop reads them again then).
    public Native.RECT Borders()
    {
        var h = new IntPtr(Hwnd);
        if (!FrameOff || FrameBorders is not { } b) return Native.InvisibleBorders(h);
        var dpi = Native.GetDpiForWindow(h);
        if (dpi == 0 || FrameBordersDpi == 0 || dpi == FrameBordersDpi) return b;
        int S(int v) => (int)Math.Round(v * (double)dpi / FrameBordersDpi);
        return new Native.RECT { Left = S(b.Left), Top = S(b.Top), Right = S(b.Right), Bottom = S(b.Bottom) };
    }
    /// It had a taskbar button when it joined (TaskbarButtons.Qualifies), so giving it back asks Explorer
    /// for one again. True in files written before this was recorded: every window that can join had one.
    public bool HadTaskbarButton { get; set; } = true;
    /// Adopted by the admin helper: every write goes through it (WindowOps), and it keeps its own record for
    /// the give-back. Saved, so the next start knows Focus can't give it back itself (RestoreOrphans).
    [JsonInclude] public bool ViaHelper { get; internal set; }
    /// What the last give-back did about its taskbar button (TaskbarButtons.Add), for debug.log.
    [JsonIgnore] public string TaskbarNote { get; internal set; } = "";
    /// Hidden when given back: Explorer adds its button when it shows, and RecheckTaskbar makes sure.
    /// Or Explorer was slow and the request is still queued: the recheck makes sure of that too.
    [JsonIgnore] public bool TaskbarPending => TaskbarNote is TaskbarButtons.WhenShown or TaskbarButtons.Queued;

    /// Given back once already: a later Release (Quit's last pass, or a later start for a record kept
    /// to finish removing the crop or setting the frame back) only finishes that, so a window the user
    /// has since moved, or the app has hidden to the tray, doesn't come back. Saved for that reason.
    public bool Given { get => _given; set { _given = value; _settled = value; } }
    volatile bool _given;
    /// Given back and its owner and placement are back too (the give-back has finished): only then may its
    /// record go (ClearEnded, RestoreFrame). Release sets Given first, so a crop removal ending on its own thread
    /// meanwhile must not drop the record of a window that is still owned and hidden.
    [JsonIgnore] internal bool Settled => _settled;
    volatile bool _settled;
    /// Its give-back is on disk (WindowGuard.SaveGivenBack), so a record kept after it isn't saved again for it.
    /// In memory only, under WindowGuard's lock.
    [JsonIgnore] internal bool GivenSaved { get; set; }
    /// A crop removal is waiting on a hung app (see ClearCrop): the record stays until it's done.
    [JsonIgnore] public bool ClearPending => _clearPending;
    volatile bool _clearPending;
    /// The region Focus last set (window coordinates), in memory only. A region that differs is the
    /// app's own: Focus stops cropping and never removes it (WindowGuard.Disown).
    [JsonIgnore] public Native.RECT? CropBox { get; set; }
    /// Made by Capture in this run. A record read back from disk has no CropBox, so there any region on
    /// a window with CanCrop counts as Focus's.
    [JsonIgnore] public bool Live { get; private set; }
    /// The region on the window is Focus's even without a matching CropBox: inherited from an older
    /// record whose removal was still pending (WindowGuard.Add). Cleared once Focus sets or removes one.
    volatile bool _trustRegion;
    public void TrustRegion() => _trustRegion = true;
    /// Focus's region was removed (or wasn't there any more) since it last set one: a region on the window now is
    /// someone else's, also for a record read back from disk (no CropBox). In memory only.
    [JsonIgnore] public bool RegionRemoved => _regionRemoved;
    volatile bool _regionRemoved;

    /// Is the region now on the window (bounding box) the one Focus set?
    internal bool IsOurs(Native.RECT box) => !Live || _trustRegion || CropBox is { } ours && Same(box, ours);

    /// Ours, or the app put a region over its whole window in place of Focus's crop (CropRules.AppReplacedCrop):
    /// one that cuts nothing away, so Focus may set or remove its crop over it instead of giving cropping up.
    /// Reads only the window's rect. type: GetWindowRgnBox's answer for box. Not ours: what was seen goes to
    /// _foreign for "crop given up" (review-274 M1), so the owner's log shows the region that made Focus stop.
    /// shape: the app's region is a shape over the whole window (CropRules.ReplacedCrop.Shape): ApplyCrop cuts its
    /// crop to it, ClearCrop leaves it on.
    bool OursOrReplaced(IntPtr h, Native.RECT box, int type, out bool shape)
    {
        shape = false;
        if (IsOurs(box)) { _replacedInARow = TopCut.ReplacedInARow(_replacedInARow, ours: true); return true; }
        _foreign = $"region {box.Left},{box.Top},{box.Right},{box.Bottom} ({(type == Native.SIMPLEREGION ? "rectangle" : "shape")})";
        // Never mid-crash, and never a Hands off app's window (its record's pid: no call takes the handle).
        if (CropBox == null || WindowGuard.Releasing || HandsOff.Pid(Pid) || !Native.GetWindowRect(h, out var wr)) return false;
        _foreign += $", window {wr.Width}x{wr.Height}";
        var how = CropRules.AppReplacedCrop(type == Native.SIMPLEREGION, new(box.Left, box.Top, box.Right, box.Bottom), wr.Width, wr.Height);
        if (how == CropRules.ReplacedCrop.No) return false;
        shape = how == CropRules.ReplacedCrop.Shape;
        // Placed inside its body with a whole-window region: the app's own over it hides nothing of Focus's. Not
        // counted or logged (no "crop kept" at every resize of a Chromium app).
        if (InsideHarmless) return true;
        // Every time counted, at most a few lines a minute: an app that keeps swapping it shows as a rising count.
        // Only ever asked from a layout (ApplyCrop, KeepCropAfterMove) or a removal: never on a timer of its own.
        _replacedCount++;
        // Before the line: from here the window is never cut (TopCut.ShapesItself); its view lays it out again.
        _replacedInARow = TopCut.ReplacedInARow(_replacedInARow, ours: false);
        if (_replacedInARow >= TopCut.ReplacedToShape) ReplacesCrop = true;
        if (_replacedLog.Allow(Environment.TickCount64, out _))
            Store.Log($"crop kept 0x{Hwnd:X}: the app put a whole-window {(shape ? "shape" : "region")} over it, set again ({_replacedCount} times)");
        return true;
    }
    int _replacedCount;
    readonly LogLimit _replacedLog = new(3, 60_000);
    int _replacedInARow; // UI thread
    /// The app replaced Focus's crop TopCut.ReplacedToShape times in a row: never cut again for this record.
    [JsonIgnore] internal bool ReplacesCrop { get; private set; }
    /// A Chromium/Electron window (TopCut.Chromium, custom or system frame), as read at its last layout (ViewWindow.RegionHidesFor).
    [JsonIgnore] internal bool OwnFrame { get; set; }
    /// TopCut.ShapesItself: never cut (TopCut.RegionHides), placed wholly inside its body. In memory only.
    internal bool ShapesItself => ReplacesCrop || OwnFrame;
    /// The region Focus last set is the whole window, asked for a window placed inside its body (ApplyCrop's whole).
    bool _askedWhole;
    /// A whole-window region of a window that shapes itself: whatever the app puts over it, nothing reaches past the
    /// body, so it isn't counted, logged or given up on (KeepCropAfterMove, CheckCropAfterLayout).
    bool InsideHarmless => ShapesItself && _askedWhole;
    /// The crop Focus asked for while it still cuts this window (frame off, not placed whole inside its body), for
    /// ViewWindow's passive watch; null otherwise. No call.
    internal Native.RECT? CutAsked =>
        CropBox != null && CanCrop && !ViaHelper && !_clearPending && !_askedWhole ? _cropAsked : null;
    /// What the last region Focus didn't count as its own looked like (OursOrReplaced), for Disown's line.
    [JsonIgnore] internal string? Foreign => _foreign;
    volatile string? _foreign;

    /// After a move or resize of a cropped window: the app may have swapped the crop for its own whole-window
    /// region while it handled the new size (CropRules.AppReplacedCrop). Set it back at once, in the same layout,
    /// so its title bar never shows uncut over Focus's strips until the next layout. True when the crop is on
    /// (still, or set again); false when setting it again failed (the app's own region: Disown), and the caller
    /// lays the window out with its title bar in this same layout (review-274 M1). UI thread.
    internal bool KeepCropAfterMove()
    {
        if (CropBox is not { } had || _cropAsked is not { } want || ViaHelper || _clearPending || HandsOff.Pid(Pid)
            || InsideHarmless) return true;
        var h = new IntPtr(Hwnd);
        // Cut to the app's shape at another window size (review-280 L2): the cut was made before the move, against
        // the old-size shape, and an app that sets its mask once (Telegram, Hermes) never sends a new one, so the
        // grown window's right and bottom edges would stay clipped. Set again: the plain crop, or a new cut if the
        // app has put a shape for the new size on meanwhile.
        if (!CutStale(h) && Native.GetWindowRgnBox(h, out var box) != Native.RGN_ERROR && Same(box, had)) return true;
        if (!ApplyCrop(want, _askedWhole)) return false;
        // Did it hold (review-280 L1)? An app that sets its shape again on the move SetWindowRgn causes shows its
        // title bar uncut until the next layout: logged, so device checks can tell that from a crop that held.
        if (CropBox is { } now && (Native.GetWindowRgnBox(h, out var after) == Native.RGN_ERROR || !Same(after, now)))
        {
            _lostCount++;
            if (_lostLog.Allow(Environment.TickCount64, out _))
                Store.Log($"crop replaced again 0x{Hwnd:X}: the app set its own region right after the re-set ({_lostCount} times), cut again next layout");
        }
        return true;
    }
    int _lostCount;
    readonly LogLimit _lostLog = new(3, 60_000);

    /// Shortly after the last frame-off layout of a burst (ViewWindow.RunCropChecks): is the window still cut? The
    /// read-back in KeepCropAfterMove runs before the app's message loop does, so an app that puts its whole-window
    /// shape back afterwards (owner debug.log, fractal-e: "crop kept ... shape" climbing at every layout, no
    /// "replaced again") left its title bar uncut over Focus's strips until the next layout, and that cut lost again.
    /// shown: the window is shown here now (Skip otherwise: nothing read, the count starts over). One read of the
    /// region only. GiveUp: cropping given up (Disown) for the rest of this run (CropLostThisRun); the layout the
    /// caller runs next turns the frame back on (ClearCrop) and lays it out with its title bar, as fractal-d did.
    /// Nothing for an admin or Hands off window, or one Focus isn't cropping. UI thread.
    internal CropRules.LostCrop CheckCropAfterLayout(bool shown)
    {
        if (!shown) { _lostInARow = 0; return CropRules.LostCrop.Skip; }
        if (CropBox == null || _cropAsked is not { } asked || !CanCrop || ViaHelper || _clearPending || InsideHarmless
            || WindowGuard.Releasing || HandsOff.Pid(Pid) || !StillSameWindow()) return CropRules.LostCrop.Held;
        var h = new IntPtr(Hwnd);
        var type = Native.GetWindowRgnBox(h, out var box);
        var lost = CropRules.CropLost(type != Native.RGN_ERROR, new(box.Left, box.Top, box.Right, box.Bottom),
            new(asked.Left, asked.Top, asked.Right, asked.Bottom));
        var what = CropRules.AfterLayoutCheck(shown, lost, _lostInARow);
        if (what == CropRules.LostCrop.Held) { _lostInARow = 0; _replacedInARow = 0; return what; }
        _lostInARow++;
        _lostTimes++;
        // Never given up on a window that shapes itself: its frame stays off (review-287 S2).
        if (TopCut.AfterCheck(what, ShapesItself) is CropRules.LostCrop.Later) { _lostInARow = 0; return CropRules.LostCrop.Later; }
        if (what == CropRules.LostCrop.GiveUp)
        {
            _lostInARow = 0;
            CropLostThisRun = true; // before Disown: RecheckCanCrop and PlaceFrameless refuse from here on
            _foreign = type == Native.RGN_ERROR ? "region removed after every cut"
                : $"region {box.Left},{box.Top},{box.Right},{box.Bottom} put back after every cut";
            WindowGuard.Disown(this);
        }
        return what;
    }

    /// A Recut whose layout didn't place this window cropped again (it isn't checked again): the count starts over,
    /// so a later single loss is cut again rather than given up on a stale count (review-284 L2).
    internal void LostCheckEnded() => _lostInARow = 0;

    /// The crop was lost after every cut this run (CropRules.StaysGivenUp): never cropped or frame-off again until a
    /// new attach (a new record). In memory only.
    [JsonIgnore] internal bool CropLostThisRun { get; private set; }
    internal int LostTimes => _lostTimes;
    int _lostInARow, _lostTimes; // UI thread only
    /// The crop ApplyCrop was last asked for (window coordinates); CropBox is the bounding box of the region it set,
    /// smaller when it was cut to the app's shape. In memory only, set and cleared with CropBox (DropCrop).
    Native.RECT? _cropAsked;
    /// The window's size when the crop was cut to the app's shape (null: a plain crop). UI thread.
    (int W, int H)? _cutFor;

    /// Focus's crop was cut to the app's shape at a window size other than the window's now (review-280 L2).
    bool CutStale(IntPtr h) =>
        _cutFor is { } at && (!Native.GetWindowRect(h, out var wr) || CropRules.CutStale(at.W, at.H, wr.Width, wr.Height));

    /// Focus's crop is no longer on the window, or no longer Focus's to keep: everything it knew about it goes.
    internal void DropCrop()
    {
        CropBox = null;
        _cropAsked = null;
        _cutFor = null;
        _askedWhole = false;
    }

    public static AttachedWindow Capture(IntPtr hwnd, IntPtr host)
    {
        var wp = new Native.WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        var ok = Native.GetWindowPlacement(hwnd, ref wp)
            && wp.rcNormalPosition.Width > 0 && wp.rcNormalPosition.Height > 0;
        var pid = Native.GetPid(hwnd);
        Native.GetWindowRect(hwnd, out var size);
        return new AttachedWindow
        {
            Hwnd = hwnd.ToInt64(), Pid = pid, ProcessStart = Native.GetProcessStartTime(pid),
            OriginalOwner = Native.GetWindowLongPtr(hwnd, Native.GWLP_HWNDPARENT).ToInt64(),
            Host = host.ToInt64(), Placement = wp, HasPlacement = ok,
            OriginalWidth = size.Right - size.Left, OriginalHeight = size.Bottom - size.Top,
            CanCrop = Native.GetWindowRgnBox(hwnd, out _) == Native.RGN_ERROR, Live = true,
            HadTaskbarButton = TaskbarButtons.Qualifies(hwnd, mustBeVisible: false),
            BeforeLateRead = !WindowGuard.LateSettled,
        };
    }

    /// Captured while attached-windows.json was still unread, or while its late read was giving windows back
    /// (WindowGuard.TryReadLate): the window may have been in the last run's state. In memory only.
    [JsonIgnore] internal bool BeforeLateRead { get; set; }

    /// Take the window's state as it is now (a fresh Capture of the same window) as what to give back: the
    /// owner, placement, size, region and taskbar button. The identity, host and anything Focus set stay.
    public void RetakeFrom(AttachedWindow fresh)
    {
        OriginalOwner = fresh.OriginalOwner;
        Placement = fresh.Placement;
        HasPlacement = fresh.HasPlacement;
        OriginalWidth = fresh.OriginalWidth;
        OriginalHeight = fresh.OriginalHeight;
        CanCrop = fresh.CanCrop;
        HadTaskbarButton = fresh.HadTaskbarButton;
    }

    internal enum WindowIdentity { Different, Same, Unverifiable }

    /// Same: live window, same PID, and matching process start time.
    /// Unverifiable: live window with the same PID, but StartTimeToUndo returned 0 while ProcessStart != 0
    /// (e.g. OpenProcess transiently failed or was denied) — cannot prove identity or that it's gone.
    /// Different: window is gone, PID differs, or start time differs.
    internal WindowIdentity CheckIdentity()
    {
        var h = new IntPtr(Hwnd);
        // Ungated: a window held before its app went on the Hands off list must still be given back (Decision 18).
        if (!Native.IsWindow(h) || Native.GetPid(h) != Pid) return WindowIdentity.Different;
        var start = Native.StartTimeToUndo(Pid);
        if (start == ProcessStart) return WindowIdentity.Same;
        return start == 0 && ProcessStart != 0 ? WindowIdentity.Unverifiable : WindowIdentity.Different;
    }

    /// Is this HWND still the same window (same process instance) we attached?
    public bool StillSameWindow() => CheckIdentity() == WindowIdentity.Same;

    /// Give the window back: original owner, original placement (minimized/maximized included), visible.
    /// Only Win32 calls, none of which wait on a hung app, so this is safe on any thread, even mid-crash.
    /// The crop goes first, so the window never reappears without its title bar.
    /// dropAt: the tab was dragged out of Focus and let go there (screen pixels): see MoveToDrop.
    /// False only for an admin window (ViaHelper) whose give-back couldn't be sent (no helper): the caller
    /// keeps its tab, so it can be given back once the helper runs again.
    public bool Release(Native.POINT? dropAt = null)
    {
        if (!StillSameWindow()) return true;
        if (ViaHelper) return GiveBackViaHelper(hidden: false); // its record has the placement; no drop spot
        TryClearCrop();
        if (_given) return true;
        _given = true;
        GivenAt = Environment.TickCount64;
        var h = new IntPtr(Hwnd);
        RestoreOwner(h);
        Native.SetTransitionsDisabled(h, false);
        if (dropAt is { } p) MoveToDrop(h, p);
        else ShowAtPlacement(h);
        AddTaskbarButton(h);
        _settled = true; // the caller's Remove (or the crop removal's end) may drop the record from here on
        return true;
    }

    /// Explorer may not give a window back its button on its own (TaskbarButtons). The crash path does
    /// this afterwards, all at once on a thread of its own (WindowGuard.EmergencyReleaseAll).
    void AddTaskbarButton(IntPtr h)
    {
        if (HiddenByApp) { TaskbarNote = "taskbar: none (its app hid it)"; return; }
        TaskbarNote = WindowGuard.Releasing ? "taskbar: re-added after the crash give-back" : TaskbarButtons.Add(h, HadTaskbarButton);
    }

    /// After a give-back: ask again for the button of a window given back but not hidden by its app
    /// (one given back hidden has shown by now). Null when there's nothing to do.
    internal string? RecheckTaskbar()
    {
        if (!_given || HiddenByApp || !StillSameWindow()) return null;
        TaskbarNote = TaskbarButtons.Add(new IntPtr(Hwnd), HadTaskbarButton);
        return TaskbarNote;
    }

    /// GetWindowRect's size when the window joined: the fallback for a drop when GetWindowPlacement failed.
    public int OriginalWidth { get; set; }
    public int OriginalHeight { get; set; }

    /// A tab dragged out of Focus: the window shows restored (even if it was minimized when it joined),
    /// at its own size, with its visible top-left just above-left of the release point so the cursor is
    /// on its title bar, kept inside that monitor's work area (DropSpot). One that was maximized when it
    /// joined is put there first and then maximized, so it fills the monitor it was dropped on. Every call
    /// posts to the app's thread, in order, so a busy app can't hold Focus up. A DPI-aware app rescales
    /// itself on arrival when that monitor's scaling differs; the caller then runs KeepAtDrop.
    void MoveToDrop(IntPtr h, Native.POINT p)
    {
        // Size from the saved normal rect (its offsets aren't screen coordinates, its size is).
        var (w, ht) = HasPlacement
            ? (Placement.rcNormalPosition.Right - Placement.rcNormalPosition.Left, Placement.rcNormalPosition.Bottom - Placement.rcNormalPosition.Top)
            : (OriginalWidth, OriginalHeight);
        if (w <= 0 || ht <= 0) { ShowAtPlacement(h); return; }
        var maximized = HasPlacement && Placement.showCmd == Native.SW_SHOWMAXIMIZED;
        if (HasPlacement)
        {
            var wp = AsyncPlacement();
            wp.showCmd = Native.SW_SHOWNOACTIVATE;
            if (!Native.SetWindowPlacement(h, ref wp)) Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
        }
        else Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
        var b = Native.InvisibleBorders(h);
        var (x, y) = DropSpot(p, w - b.Left - b.Right, ht - b.Top - b.Bottom);
        // HWND_TOP (zero, without SWP_NOZORDER): it lands above whatever it was dropped on.
        Native.SetWindowPos(h, IntPtr.Zero, x - b.Left, y - b.Top, w, ht, Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
        if (maximized) Native.ShowWindowAsync(h, Native.SW_SHOWMAXIMIZED);
        else _dropSpot = (x, y);
    }

    /// Where a window of this visible size goes for a drop at p: top-left 24/12 px above-left of the
    /// cursor, clamped into the work area of the monitor under p.
    static (int X, int Y) DropSpot(Native.POINT p, int vw, int vh)
    {
        var work = Native.WorkAreaAt(p);
        return (Math.Clamp(p.X - 24, work.Left, Math.Max(work.Left, work.Right - vw)),
                Math.Clamp(p.Y - 12, work.Top, Math.Max(work.Top, work.Bottom - vh)));
    }

    /// After a drop at p has settled: a window that changed size on the way (a DPI-aware app arriving on
    /// a monitor with other scaling) is moved back to DropSpot for its real size, so its title bar stays
    /// under the cursor and it stays on the work area. Only while it is still where MoveToDrop put it:
    /// its visible top-left within 24 px of that spot (a DPI resize keeps the top-left; the invisible
    /// borders change by a few pixels), so a window the user has since dragged or snapped (Win+Arrow) is
    /// left alone. Also skipped when this isn't the window given back (StillSameWindow, or Release bailed),
    /// when a Focus window owns it again (re-attached), or when it's maximized, minimized, hidden or
    /// being dragged.
    public void KeepAtDrop(Native.POINT p)
    {
        if (_dropSpot is not { } spot || !_given || !StillSameWindow()) return;
        var h = new IntPtr(Hwnd);
        var owner = Native.GetWindow(h, Native.GW_OWNER);
        if (owner != IntPtr.Zero && Native.GetPid(owner) == (uint)Environment.ProcessId) { _dropSpot = null; return; }
        if (!Native.IsWindowVisible(h) || Native.IsZoomed(h) || Native.IsIconic(h) || Native.PrimaryButtonDown) return;
        if (Native.DwmGetWindowRect(h, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT v,
                System.Runtime.InteropServices.Marshal.SizeOf<Native.RECT>()) != 0) Native.GetWindowRect(h, out v);
        if (Math.Abs(v.Left - spot.X) > 24 || Math.Abs(v.Top - spot.Y) > 24) { _dropSpot = null; return; } // moved by the user
        var (x, y) = DropSpot(p, v.Right - v.Left, v.Bottom - v.Top);
        if (x == v.Left && y == v.Top) return;
        Native.GetWindowRect(h, out var outer);
        Native.SetWindowPos(h, IntPtr.Zero, outer.Left + x - v.Left, outer.Top + y - v.Top, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
        _dropSpot = (x, y);
    }

    /// The visible top-left MoveToDrop (or the last KeepAtDrop) put the window at; null once it moved on.
    (int X, int Y)? _dropSpot;

    /// When Release gave it back (Environment.TickCount64), for Quit's last check: a window given back
    /// while letting go that is still hidden gets shown (WindowGuard.EnsureUnowned). 0 if never.
    [JsonIgnore] public long GivenAt { get; private set; }
    /// Given back hidden because its app hid it (ReleaseHidden): Quit's last check leaves it hidden.
    [JsonIgnore] public bool HiddenByApp { get; private set; }

    /// Show all windows: the window shows where it was before Focus took it, without the crop, but stays
    /// owned by its view window and nothing is given back. The view's PositionActiveWindow lays it out
    /// and crops it again when it is next shown as a tab. A window that was minimized shows restored: it
    /// is still owned, so it has no taskbar button to bring it back from minimized. False when the
    /// window isn't the one attached any more (or was given back): nothing was shown.
    public bool ShowAtOriginalPlace()
    {
        if (_given || !StillSameWindow()) return false;
        TryClearCrop();
        ShowAtPlacement(new IntPtr(Hwnd), restoreMinimized: true);
        HidePosted = false; // posted (async placement): it lands after any posted hide
        return true;
    }

    /// The saved placement (maximized included, and minimized unless restoreMinimized), shown without activating.
    void ShowAtPlacement(IntPtr h, bool restoreMinimized = false)
    {
        if (!HasPlacement) { Native.ShowWindowAsync(h, Native.SW_SHOWNA); return; }
        var wp = AsyncPlacement();
        wp.showCmd = wp.showCmd switch
        {
            Native.SW_SHOWMINIMIZED or Native.SW_MINIMIZE or Native.SW_SHOWMINNOACTIVE when !restoreMinimized => Native.SW_SHOWMINNOACTIVE,
            Native.SW_SHOWMAXIMIZED => Native.SW_SHOWMAXIMIZED,
            _ => Native.SW_SHOWNOACTIVATE,
        };
        if (!Native.SetWindowPlacement(h, ref wp)) Native.ShowWindowAsync(h, Native.SW_SHOWNA);
    }

    /// Give back a window the app hid itself (closed to the tray): original owner and place, as
    /// Release does, but left hidden.
    /// False as for Release: an admin window with no helper to give it back.
    public bool ReleaseHidden()
    {
        if (!StillSameWindow()) return true;
        if (ViaHelper)
        {
            if (!GiveBackViaHelper(hidden: true)) return false;
            HiddenByApp = true;
            return true;
        }
        TryClearCrop();
        if (_given) return true;
        _given = true;
        HiddenByApp = true;
        var h = new IntPtr(Hwnd);
        RestoreOwner(h);
        Native.SetTransitionsDisabled(h, false);
        if (HasPlacement)
        {
            var wp = AsyncPlacement();
            wp.showCmd = Native.SW_HIDE;
            Native.SetWindowPlacement(h, ref wp);
        }
        _settled = true;
        return true;
    }

    /// Given (and true) only once the helper's give-back was queued.
    bool GiveBackViaHelper(bool hidden)
    {
        if (_given) return true;
        if (!WindowOps.GiveBack(this, hidden)) return false;
        _given = true;
        _settled = true; // never cropped by Focus: no crop removal to wait for
        GivenAt = Environment.TickCount64;
        if (!hidden) AddTaskbarButton(new IntPtr(Hwnd));
        return true;
    }

    /// The UI's give-back of an admin window (grey ✕, drag-out, view delete): sent, then awaited, so the tab
    /// goes only once the helper said Ok. Afterwards Release sees it given and does nothing more. The crash
    /// and Quit paths use Release, which doesn't wait. Never throws.
    internal async Task<HelperStatus> GiveBackAwaited()
    {
        if (_given || !StillSameWindow()) return HelperStatus.Ok;
        var h = new IntPtr(Hwnd);
        if (AdminHelper.Client is not { } c) return HelperStatus.Dead;
        if (!c.Held(h)) return WindowOps.OwnedByFocus(h) ? HelperStatus.NotAdopted : HelperStatus.Ok; // given back already
        var (s, _) = await c.Call(HelperOp.Release, h);
        // Not held by it any more (its record went): given back unless a Focus window still owns it.
        if (s is HelperStatus.NotAdopted or HelperStatus.Gone && !WindowOps.OwnedByFocus(h)) s = HelperStatus.Ok;
        if (s != HelperStatus.Ok || _given) return s;
        _given = true;
        _settled = true;
        GivenAt = Environment.TickCount64;
        AddTaskbarButton(h);
        return s;
    }

    /// For a record read back after a crash: never touch its owner or placement again.
    public void MarkGiven() => Given = true;

    /// Quit's last check (WindowGuard.EnsureUnowned): the window is still owned by a Focus window, so it
    /// must go back now, whatever happened to it before. Given back already (then re-owned, or the owner
    /// write didn't take): only the owner goes back, and it's shown where it is if it's hidden. Otherwise
    /// a normal Release. Only for the window recorded (same pid and process start): anything else is left
    /// to a newer record or the sweep. Win32 calls only.
    internal void GiveBackAgain()
    {
        if (!StillSameWindow()) return;
        if (!_given || ViaHelper) { Release(); return; } // the helper's ReleaseAll covers the rest
        var h = new IntPtr(Hwnd);
        TryClearCrop();
        RestoreOwner(h);
        if (!Native.IsWindowVisible(h)) Native.ShowWindowAsync(h, Native.SW_SHOWNA);
        AddTaskbarButton(h);
    }

    /// A failure to remove the crop (Thread.Start under memory pressure, say) must never stop the owner
    /// and placement from being given back.
    void TryClearCrop()
    {
        try { ClearCrop(); }
        catch { /* the region stays; the next start removes it (RestoreOrphans) */ }
    }

    /// Crop to want (window coordinates). False, with nothing changed, when the window has a region that
    /// isn't ours (the app set its own: cropping stops for good) or SetWindowRgn fails.
    /// DWM's frame goes off first (FrameOff): on Windows 11 26H2 DWM otherwise keeps drawing the title
    /// bar through the region, and its drop shadow round the window. Off, the region clips the window
    /// and the shadow, rounded corners and the invisible resize borders outside it are gone too.
    /// whole: want is the whole window of one placed inside its body (ViewWindow.PlaceFrameless, ShapesItself).
    public bool ApplyCrop(Native.RECT want, bool whole = false)
    {
        // FoundFrameOn: this call found DWM's frame drawn although Focus had turned it off (its own read, FrameDrawn).
        // A removal still waiting on a hung app would undo this one: show the bar until it's done.
        FoundFrameOn = false;
        RefusedHung = false; // this call's answer only: a refusal for another reason never reads as the hang's
        if (!CanCrop || _clearPending) return false;
        // A hung app (HungRule): SetWindowRgn would wait for it. The caller lays it out with its title bar.
        if (WindowOps.Posting(this)) { RefusedHung = true; return false; }
        var h = new IntPtr(Hwnd);
        var drawn = FrameDrawn(h);
        var shape = false;
        if (Native.GetWindowRgnBox(h, out var box) is var type && type != Native.RGN_ERROR)
        {
            if (!OursOrReplaced(h, box, type, out shape)) { RestoreFrame(h); WindowGuard.Disown(this); return false; }
            // A live resize repositions often: don't repaint the app. Focus's region for the same ask: its own box.
            // A cut made against another window size is set again (CutStale).
            var sameAsk = CropBox != null && _cropAsked is { } asked && Same(asked, want);
            var own = sameAsk ? CropBox!.Value : want;
            if (!_trustRegion && Same(box, own) && !drawn && !CutStale(h))
            {
                // The region on it is a new ask already (maybe the app's own whole-window one): record it as the ask,
                // so a later KeepCropAfterMove never sets an older one back (review-287 N3).
                if (TopCut.RecordsAsk(sameAsk, CropBox != null, shape)) (CropBox, _cropAsked, _cutFor) = (box, want, null);
                _askedWhole = whole;
                return true;
            }
        }
        // The frame as it really is, not as this record last left it: an older record of the same window
        // (its removal was pending at re-attach) may have set it back since.
        if (drawn)
        {
            if (FrameOff)
            {
                FoundFrameOn = true; // turned back on since Focus turned it off (logged by the caller, CropRules.FrameBackLine)
                // What to set back is known already. The borders are read again while DWM still draws
                // them: a record read back from disk has none, and the DPI may have changed since.
                // A bad read keeps the borders this record has (never stored); none yet: the default frame.
                if (Native.TryInvisibleBorders(h, out var fb)) (FrameBorders, FrameBordersDpi) = (fb, Native.GetDpiForWindow(h));
                else if (FrameBorders is null) (FrameBorders, FrameBordersDpi) = (Native.DefaultBorders(h), Native.GetDpiForWindow(h));
                Native.SetDwmFrame(h, Native.DWMNCRP_DISABLED);
            }
            else if (!TurnFrameOff(h)) return false; // not saved: no frame change and no crop
        }
        var rgn = Native.CreateRectRgn(want.Left, want.Top, want.Right, want.Bottom);
        if (rgn == IntPtr.Zero) return false;
        var set = want;
        (int W, int H)? cutFor = null;
        if (shape && Native.GetWindowRect(h, out var size) && CutToAppShape(h, rgn) is { } cut) (set, cutFor) = (cut, (size.Width, size.Height));
        // On success the system owns the region; on failure it's still ours to free.
        if (Native.SetWindowRgn(h, rgn, true) == 0) { Native.DeleteObject(rgn); return false; }
        // Its bounding box, so the next layout knows the region as Focus's (IsOurs) and leaves it be.
        CropBox = set;
        _cropAsked = want;
        _cutFor = cutFor;
        _askedWhole = whole;
        _trustRegion = false;
        _regionRemoved = false;
        return true;
    }

    /// Cut crop (a rectangle) to the window's own region, read now (a copy: the app's stays its own). The new bounding
    /// box, or null with crop unchanged when the region is gone or the cut would leave nothing (the plain crop goes on).
    /// The region is read again here, after GetWindowRgnBox said it covers the window: an app that changes it in
    /// between gets a cut of its newer shape, made Focus's; the next layout sees it as such (review-280 N6).
    static Native.RECT? CutToAppShape(IntPtr h, IntPtr crop)
    {
        var app = Native.CreateRectRgn(0, 0, 0, 0);
        if (app == IntPtr.Zero) return null;
        try
        {
            if (Native.GetWindowRgn(h, app) == Native.RGN_ERROR) return null;
            var tmp = Native.CreateRectRgn(0, 0, 0, 0);
            if (tmp == IntPtr.Zero) return null;
            try
            {
                if (Native.CombineRgn(tmp, crop, app, Native.RGN_AND) is var r && (r == Native.RGN_ERROR || r == Native.NULLREGION)) return null;
                if (Native.GetRgnBox(tmp, out var box) == Native.RGN_ERROR) return null;
                // A failed copy leaves crop the plain ask: then its box is the ask, not the cut (review-280 N1).
                if (Native.CombineRgn(crop, tmp, IntPtr.Zero, Native.RGN_COPY) == Native.RGN_ERROR) return null;
                return box;
            }
            finally { Native.DeleteObject(tmp); }
        }
        finally { Native.DeleteObject(app); }
    }

    /// CanCrop is false but the window has no region now (CropRules.MayCropAgain): it may be cropped, or its
    /// frame turned off, again. UI thread.
    internal void RecheckCanCrop()
    {
        if (CanCrop || ViaHelper || !Live || CropRules.StaysGivenUp(CropLostThisRun)) return; // the usual case, before any call
        var h = new IntPtr(Hwnd);
        if (HandsOff.Window(h)) return; // never touched (Decision 18)
        var region = Native.GetWindowRgnBox(h, out _) != Native.RGN_ERROR;
        var now = Environment.TickCount64;
        if (!CropRules.MayCropAgain(CanCrop, ViaHelper, Live, _clearPending, FrameOff, region, now, _recropAt, CropLostThisRun)) return;
        _recropAt = now;
        WindowGuard.Reown(this);
    }
    long _recropAt;

    static bool Same(Native.RECT a, Native.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// Remove the title-bar crop (our window region), if there is one. Safe on any thread.
    /// SetWindowRgn waits for the app, so for a hung app (and for every app during Quit, logoff or a
    /// crash) it runs on a thread of its own and the record stays in WindowGuard until it's done; if
    /// Focus exits first, the next start does it (RestoreOrphans).
    /// False when the removal ran here and failed (SetWindowRgn returned 0): Focus's region is still on the
    /// window. True otherwise, including a removal handed to its own thread (ClearPending until it's done).
    public bool ClearCrop()
    {
        if (ViaHelper) return true; // never cropped by Focus (build step 7)
        var h = new IntPtr(Hwnd);
        // No longer croppable (Disown) but the frame couldn't be set back then: try again.
        if (!CanCrop) { RestoreFrame(h); return true; }
        var type = Native.GetWindowRgnBox(h, out var box);
        if (type == Native.RGN_ERROR) { RestoreFrame(h); Forget(); return true; }
        // Another window under a reused handle: nothing of it is read further (review-274 N1).
        if (!StillSameWindow()) return true;
        // A region we didn't set is the app's own: leave it.
        if (!OursOrReplaced(h, box, type, out var shape)) { RestoreFrame(h); WindowGuard.Disown(this); return true; }
        // The app's shape over Focus's crop: Focus's region is gone already, and the shape is the app's to keep.
        // Forget drops CropBox, so a crop asked for later (title bars hidden again) finds the shape not Focus's to
        // cut and gives cropping up, as before this rule (review-280 N2) until the app's region goes.
        if (shape) { Forget(); RestoreFrame(h); return true; }
        // CropBox is forgotten only once the region is really gone: until then a retry (Quit, the crash
        // handler) must still recognise it as ours.
        if (!WindowGuard.Releasing && !WindowGuard.BackgroundClears && !Native.IsHungAppWindow(h))
        {
            if (Native.SetWindowRgn(h, IntPtr.Zero, true) == 0) return false;
            Forget();
            RestoreFrame(h);
            return true;
        }
        if (_clearPending) return true;
        _clearPending = true;
        Interlocked.Increment(ref WindowGuard.PendingClears);
        try
        {
            new Thread(() =>
            {
                var cleared = false;
                try { if (StillSameWindow() && Native.SetWindowRgn(h, IntPtr.Zero, true) != 0) { Forget(); RestoreFrame(h); cleared = true; } }
                catch { }
                finally { EndClear(cleared); }
            }) { IsBackground = true, Name = "Focus clear crop" }.Start();
        }
        catch
        {
            EndClear(cleared: false);
            throw;
        }
        return true;
    }

    /// The crop removal is over (WindowGuard.ClearEnded, under its lock).
    internal void ClearDone() => _clearPending = false;

    /// Does DWM draw the window's frame now? Yes if it can't be asked.
    static bool FrameDrawn(IntPtr h) =>
        Native.DwmGetWindowAttribute(h, Native.DWMWA_NCRENDERING_ENABLED, out var on, sizeof(int)) != 0 || on != 0;

    /// Turn DWM's frame off (it's drawn now), remembering what to set back. A frame that was already off
    /// (the app's own choice) never gets here, so it's never touched. On for a window without a caption
    /// or thick frame: the app forced it on (DWMNCRP_ENABLED), so that's what goes back; otherwise the
    /// default.
    /// False when the record couldn't be saved with the change: the frame is set back as it was, like
    /// Add(mustSave), because after a hard kill the next start couldn't restore it.
    bool TurnFrameOff(IntPtr h)
    {
        var style = (long)Native.GetWindowLongPtr(h, Native.GWL_STYLE);
        var back = (style & (Native.WS_CAPTION | Native.WS_THICKFRAME)) == 0
            ? Native.DWMNCRP_ENABLED : Native.DWMNCRP_USEWINDOWSTYLE;
        var borders = Native.InvisibleBorders(h);
        var dpi = Native.GetDpiForWindow(h);
        if (!CropRules.MayTryFrameOff(_frameUnsavedAt, WindowGuard.LastSavedAt, Environment.TickCount64)) return false;
        if (Native.SetDwmFrame(h, Native.DWMNCRP_DISABLED) != 0) return false;
        FramePolicy = back;
        FrameBorders = borders;
        FrameBordersDpi = dpi;
        if (WindowGuard.Saved(this)) { _frameUnsavedAt = 0; return true; } // before the region: a crash from here on must turn the frame back on
        Store.Log($"frame off 0x{Hwnd:X}: record not saved, the frame set back and no crop (tried again after a save works, or in {CropRules.FrameRetryMs / 1000} s)");
        Native.SetDwmFrame(h, back);
        FramePolicy = null;
        FrameBorders = null;
        _frameUnsavedAt = Math.Max(1, Environment.TickCount64);
        return false;
    }
    long _frameUnsavedAt; // UI thread only

    /// DWM's frame back as it was, if Focus turned it off (ApplyCrop). Only for the window recorded.
    /// Talks only to DWM, so it's safe on the calling thread even for a hung app (Native.SetDwmFrame).
    /// Until it works the record stays (WindowGuard.Remove keeps it), so Quit's last pass and the next
    /// start try again; once it works, a record already given back goes.
    void RestoreFrame(IntPtr h)
    {
        if (FramePolicy is not { } back || !StillSameWindow() || Native.SetDwmFrame(h, back) != 0) return;
        FramePolicy = null;
        if (_settled && !WindowGuard.Releasing) WindowGuard.Remove(this);
    }

    /// Carry over Focus's frame change from an older record of the same window (WindowGuard.Add).
    internal void TakeFrameFrom(AttachedWindow old)
    {
        if (FramePolicy != null || old.FramePolicy == null) return;
        FramePolicy = old.FramePolicy;
        FrameBorders = old.FrameBorders;
        FrameBordersDpi = old.FrameBordersDpi;
    }

    void Forget()
    {
        DropCrop();
        _trustRegion = false;
        _regionRemoved = true;
    }

    void EndClear(bool cleared)
    {
        // Mid-crash (WindowGuard.Releasing): no lock (the crashing thread may hold Gate), no file IO, no WPF.
        // The record stays on disk for the next start (RestoreOrphans).
        if (WindowGuard.Releasing) { ClearDone(); Interlocked.Decrement(ref WindowGuard.PendingClears); return; }
        WindowGuard.ClearEnded(this); // only once given back: an attached window keeps its record
        Interlocked.Decrement(ref WindowGuard.PendingClears);
        // Only once the region is really gone: a failed removal on a hung window isn't retried by a re-crop.
        if (cleared) WindowGuard.ClearFinished?.Invoke(this);
    }

    /// Only hand back an owner that still exists and still belongs to the same app. If that fails and a Focus
    /// window still owns it, it's un-owned (OwnerRules.RetryUnowned).
    void RestoreOwner(IntPtr h)
    {
        var owner = new IntPtr(OriginalOwner);
        if (owner != IntPtr.Zero && (!Native.IsWindow(owner) || Native.GetPid(owner) != Pid)) owner = IntPtr.Zero;
        // It returns the owner it replaced. Zero: it failed, or there was none.
        var replaced = Native.SetWindowLongPtr(h, Native.GWLP_HWNDPARENT, owner) != IntPtr.Zero;
        try
        {
            if (OwnerRules.RetryUnowned(replaced, Live, WindowGuard.Releasing, () => HandsOff.WindowOrUnknown(new IntPtr(Hwnd)),
                    StillSameWindow, () => WindowGuard.OwnedByUs(new IntPtr(Hwnd))))
                Native.SetWindowLongPtr(h, Native.GWLP_HWNDPARENT, IntPtr.Zero);
        }
        catch { /* the rest of the give-back must still run; Quit checks the owner again (EnsureUnowned) */ }
    }

    /// The saved placement, set to post to the app's thread instead of waiting on it.
    Native.WINDOWPLACEMENT AsyncPlacement()
    {
        var wp = Placement;
        wp.length = System.Runtime.InteropServices.Marshal.SizeOf<Native.WINDOWPLACEMENT>();
        wp.flags |= Native.WPF_ASYNCWINDOWPLACEMENT;
        return wp;
    }
}

/// Thread-safe record of every window Focus has attached. The crash handlers read it from any
/// thread without touching WPF; the on-disk copy lets the next start recover after a hard kill.
public static class WindowGuard
{
    static readonly object Gate = new();
    static volatile AttachedWindow[] _snapshot = [];
    /// Every window Focus has made the owner of this run (the newest record for each HWND), whatever list
    /// its tab is in now. Remove (given back, or a newer attach of the same HWND replacing the record)
    /// doesn't forget it: only a window that's gone drops out (on the next Add). Quit's last pass
    /// (EnsureUnowned) checks each one really isn't owned by a Focus window any more before any is destroyed.
    static volatile AttachedWindow[] _owned = [];
    static readonly uint OurPid = (uint)Environment.ProcessId;
    static readonly string FilePath = Path.Combine(Store.Dir, "attached-windows.json");
    static readonly string LegacyFile = Path.Combine(Store.Dir, "attached-windows.txt");
    static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    /// True when the record is on disk. mustSave (a new attach): a record that couldn't be saved after a second
    /// try is taken back out of memory (the window isn't touched yet), and the caller must refuse the attach.
    /// Without it (records restore keeps for another try) the record stays in memory whatever the save did.
    /// The file reads (TryReadLate) and the wait between the two tries run outside Gate.
    public static bool Add(AttachedWindow w, bool mustSave = false)
    {
        TryReadLate();
        AttachedWindow? replaced = null, ownedBefore = null;
        var published = false;
        lock (Gate)
        {
            // A new attach isn't published while the late read is to come or running: published, the read would
            // count its window as held (InheritLate) and leave it as the last run left it, with w's state from
            // then (dead owner, hidden placement, no button). The save can't work then anyway. Unpublished, the
            // read gives the window back, and Publish captures it again.
            if (LateRecords.MayPublish(mustSave, LateSettled))
            {
                (replaced, ownedBefore) = Publish(w);
                published = true;
                if (Persist(1)) return true; // on the UI thread: the second try below is the only wait
                if (!mustSave) return false;
            }
        }
        Store.Log($"guard record 0x{w.Hwnd:X}: not saved, trying once more");
        Thread.Sleep(100); // a sharing violation (antivirus, backup) is usually over this soon
        TryReadLate(); // also waits for a late read another thread is running
        lock (Gate)
        {
            if (!published && LateSettled) { (replaced, ownedBefore) = Publish(w); published = true; }
            if (!published)
            {
                Store.Log($"guard record 0x{w.Hwnd:X}: attached-windows.json still not read, the attach refused");
                return false;
            }
            if (_snapshot.Contains(w) && Persist(1)) { Store.Log($"guard record 0x{w.Hwnd:X}: saved on the second try"); return true; }
            // Only in memory, a crash would leave the window hidden and owned by a dead Focus: no attach. The
            // records it replaced come back, unless a newer one of the same window came in meanwhile.
            var newer = _snapshot.Any(x => x.Hwnd == w.Hwnd && x != w);
            // Another save between the two tries may have put w on disk in its place, not given back. So its
            // give-back is saved again (SaveGivenBack). If it wasn't given back, this is false already.
            if (replaced != null) replaced.GivenSaved = false;
            _snapshot = [.. _snapshot.Where(x => x != w), .. (replaced != null && !newer ? [replaced] : Array.Empty<AttachedWindow>())];
            _owned = [.. _owned.Where(x => x != w), .. (ownedBefore != null && !_owned.Any(x => x.Hwnd == w.Hwnd && x != w) ? [ownedBefore] : Array.Empty<AttachedWindow>())];
            Store.Log($"guard record 0x{w.Hwnd:X}: not saved twice, record dropped and the attach refused");
            return false;
        }
    }

    /// Under Gate: put w in the snapshot, in place of any record of the same window (returned, for a rollback).
    static (AttachedWindow? Replaced, AttachedWindow? OwnedBefore) Publish(AttachedWindow w)
    {
        // Captured before the late read gave this very window back (it wasn't held, so its old record wasn't
        // taken over): w holds the last run's state (its region, so CanCrop false; hidden placement, dead owner,
        // no taskbar button). Captured again, here under Gate once the read is done: a crop removal it left
        // pending either still has its record (taken over just below) or has finished (no region now).
        if (w.BeforeLateRead && LateSettled)
        {
            if (LateRecords.CaptureAgain(w.BeforeLateRead, _lateTouched, w.Hwnd) && w.Live && !w.ViaHelper && w.StillSameWindow())
            {
                w.RetakeFrom(AttachedWindow.Capture(new IntPtr(w.Hwnd), new IntPtr(w.Host)));
                Store.Log($"guard record 0x{w.Hwnd:X}: captured again, the late read gave the window back first");
            }
            w.BeforeLateRead = false;
        }
        var replaced = _snapshot.FirstOrDefault(x => x.Hwnd == w.Hwnd && x != w);
        var ownedBefore = _owned.FirstOrDefault(x => x.Hwnd == w.Hwnd && x != w);
        // Re-attached while an older record's crop is still on it (its removal waits on a hung app, or it was
        // given back with the removal failed): the region is ours, so the new record must be able to remove
        // it (and to crop again), also after a crash.
        if (_snapshot.Any(x => x.Hwnd == w.Hwnd && x != w && TakesOverCrop(x, w))) TakeOverCrop(w);
        // Its frame may still be off from an older record (its clear pending, or its restore failed):
        // the new record must set it back, also after a kill.
        if (_snapshot.FirstOrDefault(x => x.Hwnd == w.Hwnd && x != w && x.FrameOff) is { } off) w.TakeFrameFrom(off);
        // The last run's record of it, read late and not dealt with yet (TryReadLate): its crop and frame too.
        // Not w itself: KeepForRetry re-adds the late records before they go (TryReadLate).
        if (_lateRecords.FirstOrDefault(x => x.Hwnd == w.Hwnd && x != w) is { } late) InheritLate(w, late);
        _snapshot = [.. _snapshot.Where(x => x.Hwnd != w.Hwnd), w];
        _owned = [.. _owned.Where(x => x.Hwnd != w.Hwnd && Native.IsWindow(new IntPtr(x.Hwnd))), w];
        return (replaced, ownedBefore);
    }

    /// Under Gate (Publish): does w take over old's crop? (CropRules.TakesOverCrop.) The region is read without
    /// waiting on the app.
    static bool TakesOverCrop(AttachedWindow old, AttachedWindow w)
    {
        if (old.ViaHelper || w.ViaHelper) return false;
        var box = default(Native.RECT);
        // Only a fresh capture: a record read back from disk with CanCrop false had disowned the region.
        var regionNow = w.Live && !w.CanCrop && Native.GetWindowRgnBox(new IntPtr(w.Hwnd), out box) != Native.RGN_ERROR;
        return CropRules.TakesOverCrop(old.ClearPending, old.Given, old.CanCrop, old.RegionRemoved,
            regionNow, regionNow && old.IsOurs(box));
    }

    static void TakeOverCrop(AttachedWindow w)
    {
        w.CanCrop = true;
        w.TrustRegion();
        Store.Log($"guard record 0x{w.Hwnd:X}: an older record's crop is still on it, taken over");
    }

    /// Forget a window that was given back (or destroyed). A record whose crop removal is still
    /// waiting on a hung app stays; it removes itself when done (Remove(AttachedWindow)).
    public static void Remove(IntPtr hwnd)
    {
        lock (Gate)
        {
            _snapshot = [.. _snapshot.Where(x => x.Hwnd != hwnd.ToInt64() || x.ClearPending || FrameLeft(x))];
            Persist();
        }
    }

    /// The window has a region of its own now: Focus never crops it again or removes that region,
    /// also after a crash.
    public static void Disown(AttachedWindow w)
    {
        // Crash handler: no locks, no file IO. In memory only; the record on disk still says CanCrop,
        // so after a crash the next start may remove that region (the one case it can't tell apart).
        if (Releasing) { w.CanCrop = false; w.DropCrop(); return; }
        lock (Gate)
        {
            if (!w.CanCrop) return;
            w.CanCrop = false;
            w.DropCrop();
            if (_snapshot.Contains(w)) Persist();
        }
        // The other half of "crop allowed again": until now silent, so a title bar (and DWM's shadow) left on by
        // it looked like the view's setting (owner glitch reports 2026-12-04).
        Store.Log($"crop given up 0x{w.Hwnd:X}: the window has a region of its own: {w.Foreign ?? "?"}");
    }

    /// The reverse of Disown (AttachedWindow.RecheckCanCrop): no region on the window now, so Focus may set one.
    /// Saved, so after a crash the next start removes the region Focus sets from here on.
    internal static void Reown(AttachedWindow w)
    {
        if (Releasing) return;
        lock (Gate)
        {
            if (w.CanCrop) return;
            w.CanCrop = true;
            w.DropCrop();
            if (_snapshot.Contains(w)) Persist();
        }
        Store.Log($"crop allowed again 0x{w.Hwnd:X}: its own region is gone");
    }

    /// Focus turned the window's frame off and couldn't set it back yet: the record stays for another
    /// try (RestoreFrame), unless the window is gone.
    static bool FrameLeft(AttachedWindow w) => w.FrameOff && w.StillSameWindow();

    /// A record changed (its frame turned off): saved now, so the next start can undo it after a crash.
    /// True only when it's on disk with the change.
    internal static bool Saved(AttachedWindow w)
    {
        if (Releasing) return false; // crash handler: no locks, no file IO
        lock (Gate) return _snapshot.Contains(w) && Persist();
    }

    /// A crop removal finished: the record goes if the window was given back. Under Gate, like the
    /// ClearPending check in Remove, so a give-back racing with it can't leave the record behind (each
    /// side otherwise could read the other's flag before it changed).
    internal static void ClearEnded(AttachedWindow w)
    {
        lock (Gate)
        {
            w.ClearDone();
            if (w.Settled) Remove(w); // not before its owner and placement are back (Release sets Settled last)
        }
    }

    /// Forget this record only (not a newer attach of the same window). Like Remove(hwnd), a record whose
    /// crop removal is still waiting on a hung app stays; it removes itself when done. Its give-back is saved.
    public static void Remove(AttachedWindow w)
    {
        lock (Gate)
        {
            if (!_snapshot.Contains(w)) return;
            if (w.ClearPending || FrameLeft(w))
            {
                // Quit and logoff keep every cropped window's record for a moment: ReleaseAll saves them once.
                if (!BackgroundClears) SaveGivenBack();
                return;
            }
            _snapshot = [.. _snapshot.Where(x => x != w)];
            Persist();
        }
    }

    /// Forget the record of a window known to be gone: its handle's pid isn't the recorded one. Another app's window,
    /// maybe a game's, may have the handle by now, so unlike Remove this asks about no window (Decision 18). No crop or
    /// frame is left to clean up, so the record goes even if ClearPending: that removal's ClearEnded then finds none.
    internal static void RemoveGone(AttachedWindow w)
    {
        if (Releasing) return; // crash handler: no locks, no file IO
        lock (Gate)
        {
            if (!_snapshot.Contains(w)) return;
            _snapshot = [.. _snapshot.Where(x => x != w)];
            Write(_ => !Releasing); // Persist would also write if a crash has started since
        }
    }

    /// Saves that the windows of the records kept for crop or frame clean-up were given back: otherwise, after a
    /// kill, the next start would show one its app has hidden since. Once per record, unless the save failed or
    /// wasn't safe (GivenRecords.MaySave). Then the next Remove of a kept record, or any other save, saves it.
    public static void SaveGivenBack()
    {
        if (Releasing) return; // crash handler: no locks, no file IO
        lock (Gate)
        {
            AttachedWindow[] unsaved = [.. _snapshot.Where(x => x.Settled && !x.GivenSaved)];
            if (unsaved.Length == 0 || !Write(MaySaveGiven)) return;
            foreach (var x in unsaved) x.GivenSaved = true;
        }
    }

    /// Under Gate. The owners are read without waiting on the apps.
    static bool MaySaveGiven(AttachedWindow[] all) =>
        !Releasing && GivenRecords.MaySave([.. all.Select(x => (x.Hwnd, x.Given, x.Settled))],
            _owned.Select(x => x.Hwnd), h => OwnedByUs(new IntPtr(h)));

    /// Record that a guarded window now belongs to another Focus window (a tab moved to another view,
    /// or a view's window was recreated), so a restore after a crash still recognises it.
    /// Returns false if the window isn't guarded, or if the file couldn't be written (the record in
    /// memory is still updated, and the next successful save carries the new host to disk).
    public static bool UpdateHost(IntPtr hwnd, IntPtr newHost)
    {
        lock (Gate)
        {
            var w = _snapshot.FirstOrDefault(x => x.Hwnd == hwnd.ToInt64());
            if (w == null) return false;
            // In place: the tab's Saved is this same object. The crash path never reads Host.
            w.Host = newHost.ToInt64();
            return Persist();
        }
    }

    /// The newest guard record for this window, if any (Add appends, so a newer attach comes last).
    public static AttachedWindow? Find(IntPtr hwnd)
    {
        lock (Gate) return _snapshot.LastOrDefault(x => x.Hwnd == hwnd.ToInt64());
    }

    /// The guarded windows recorded as owned by this Focus window.
    public static AttachedWindow[] HostedBy(IntPtr host) =>
        [.. _snapshot.Where(x => x.Host == host.ToInt64())];

    /// Crash path: give everything back using only Win32 calls. No locks, no WPF, no file IO
    /// (the next start skips windows that are no longer owned by the dead Focus window).
    /// Set once a crash handler starts; an attach racing with it gives its window straight back.
    public static volatile bool Releasing;

    /// Crop removals running on their own threads (AttachedWindow.ClearCrop).
    public static int PendingClears;
    /// One of them removed the region (on its thread): a crop held back meanwhile can be set now.
    public static Action<AttachedWindow>? ClearFinished;
    /// Quit or logoff: crops are removed on threads, so a busy app (not yet flagged hung) can't block
    /// the UI thread; ReleaseAll then waits a bounded time (WaitForClears).
    public static volatile bool BackgroundClears;
    /// While windows are being given back (quit, logoff, crash) a save is tried once: a retry mustn't delay them.
    internal static int SaveTries => Releasing || BackgroundClears ? 1 : SafeFile.WriteTries;

    /// Wait up to ms for crop removals running on their own threads. What's left, the next start does.
    public static void WaitForClears(int ms)
    {
        for (var i = 0; i < ms / 10 && Volatile.Read(ref PendingClears) > 0; i++) Thread.Sleep(10);
    }

    public static void EmergencyReleaseAll()
    {
        Releasing = true;
        Interlocked.MemoryBarrier(); // pairs with the fence in the WindowTab constructor
        StartLettingGo();
        ReleaseRemaining();
        // Give responsive apps up to a second to take their title bars back before the process dies;
        // a hung app's is removed by the next start.
        WaitForClears(1000);
        // Their taskbar buttons (only those given back now, not ones the user got back earlier), on the
        // taskbar worker: half a second at most (a hung Explorer).
        var since = Interlocked.Read(ref _lettingGoSince);
        TaskbarButtons.AddAll([.. _owned.Where(w => w.Given && w.GivenAt >= since && !w.HiddenByApp && w.StillSameWindow())
            .Select(w => (new IntPtr(w.Hwnd), w.HadTaskbarButton))], 500);
    }

    /// Quit or logoff, after every window is given back: ask once more for the taskbar button of each one
    /// given back while letting go, first giving windows given back hidden up to ms to show, then Explorer
    /// up to ms in all (TaskbarButtons.AddMany). Logged per window.
    public static void EnsureTaskbarButtons(Action<string> log, int ms)
    {
        try
        {
            var since = Interlocked.Read(ref _lettingGoSince);
            var mine = _owned.Where(w => w.Given && w.GivenAt >= since && !w.HiddenByApp && w.StillSameWindow()).ToList();
            for (var i = 0; i < ms / 20 && mine.Any(w => w.TaskbarPending && !Native.IsWindowVisible(new IntPtr(w.Hwnd))); i++)
                Thread.Sleep(20);
            var notes = TaskbarButtons.AddMany([.. mine.Select(w => (new IntPtr(w.Hwnd), w.HadTaskbarButton))], ms, waitBehind: true);
            for (var i = 0; i < mine.Count; i++)
            {
                mine[i].TaskbarNote = notes[i];
                log($"taskbar check: 0x{mine[i].Hwnd:X} {OwnerNow(new IntPtr(mine[i].Hwnd))}; {notes[i]}");
            }
        }
        catch (Exception ex) { log($"taskbar check failed: {ex.Message}"); }
    }

    /// Win32-only release of whatever is still recorded, then a check that nothing Focus ever owned is
    /// still owned by a Focus window (EnsureUnowned). Used by the crash path and as ReleaseAll's last pass.
    /// log: Quit and logoff only; the crash path passes null (no file IO there).
    public static void ReleaseRemaining(Action<string>? log = null)
    {
        foreach (var w in _snapshot)
        {
            try { w.Release(); } catch { /* keep going: one bad window mustn't strand the rest */ }
        }
        EnsureUnowned(log, IntPtr.Zero);
    }

    // When Quit, a logoff or the crash path started giving every window back (Environment.TickCount64).
    static long _lettingGoSince = long.MaxValue;
    /// Quit, logoff or a crash starts giving every window back: from now on EnsureUnowned shows a window
    /// given back but still hidden.
    public static void StartLettingGo() => Interlocked.Exchange(ref _lettingGoSince, Environment.TickCount64);

    /// A popped-out view's window is about to be destroyed: give back every window it still owns (a record
    /// replaced or missing), checked with GW_OWNER. Returns the windows it gave back.
    /// stillOwned gets the windows host still owns afterwards (an admin window with no helper to give it back):
    /// host must not be destroyed then, or Windows would leave them ownerless and maybe hidden.
    public static List<IntPtr> GiveBackOwnedBy(IntPtr host, Action<string> log, List<IntPtr> stillOwned) =>
        EnsureUnowned(log, host, stillOwned);

    /// Is h owned by a window of this process?
    internal static bool OwnedByUs(IntPtr h)
    {
        var owner = Native.GetWindow(h, Native.GW_OWNER);
        return owner != IntPtr.Zero && Native.GetPid(owner) == OurPid;
    }

    /// The owner afterwards, for the Quit log: "desktop", or the owner's handle and whose it is.
    public static string OwnerNow(IntPtr h)
    {
        if (!Native.IsWindow(h)) return "window gone";
        var owner = Native.GetWindow(h, Native.GW_OWNER);
        var shown = Native.IsWindowVisible(h) ? "shown" : "hidden";
        if (owner == IntPtr.Zero) return $"owner desktop, {shown}";
        return $"owner 0x{owner.ToInt64():X} ({(Native.GetPid(owner) == OurPid ? "FOCUS" : "its app")}), {shown}";
    }

    /// Before any Focus window is destroyed (host zero: all of them, at Quit, logoff or a crash; otherwise
    /// that one window): every window Focus ever owned (_owned), and any other app's window still owned by
    /// it, is given back. Checked with GetWindow(GW_OWNER), tried twice. Windows only clears the owner of
    /// another process's windows when their owner dies (it doesn't destroy them), so a window missed here
    /// would be left hidden, with no taskbar button: lost to the user. Entries whose window is gone or is
    /// another window now are dropped. Returns the windows given back: no longer owned, or an admin window
    /// whose give-back the helper has queued. One still owned otherwise goes to stillOwned, not the result.
    static List<IntPtr> EnsureUnowned(Action<string>? log, IntPtr host, List<IntPtr>? stillOwned = null)
    {
        var all = host == IntPtr.Zero;
        bool Ours(IntPtr h) => all ? OwnedByUs(h) : Native.GetWindow(h, Native.GW_OWNER) == host;
        var given = new List<IntPtr>();
        var dropped = new List<AttachedWindow>();
        var since = Interlocked.Read(ref _lettingGoSince);
        foreach (var w in _owned)
        {
            try
            {
                var h = new IntPtr(w.Hwnd);
                // Gone, or the HWND is another window now: a newer record (or the sweep below) covers it.
                if (!w.StillSameWindow()) { dropped.Add(w); continue; }
                if (Ours(h))
                {
                    log?.Invoke($"quit check: 0x{w.Hwnd:X} still owned by Focus, giving it back");
                    w.GiveBackAgain();
                    UnownOrRetry(h, log, Ours);
                    log?.Invoke($"quit check: 0x{w.Hwnd:X} {w.TaskbarNote}");
                    // Still owned (UIPI blocked the write, or no helper took an admin window's give-back): its
                    // tab and record must stay. The helper's own give-back is async, so queued counts as given.
                    if (OwnerRules.GivenBack(Ours(h), w.ViaHelper, w.Given)) given.Add(h);
                    else stillOwned?.Add(h);
                }
                // Given back while letting go but still hidden, and not by its app: show it where it is.
                else if (all && w.Given && !w.HiddenByApp && w.GivenAt >= since && !Native.IsWindowVisible(h))
                {
                    log?.Invoke($"quit check: 0x{w.Hwnd:X} given back but still hidden, showing it");
                    Native.ShowWindowAsync(h, Native.SW_SHOWNA);
                }
            }
            catch (Exception ex) { log?.Invoke($"quit check: 0x{w.Hwnd:X} failed: {ex.Message}"); }
        }
        // The crash path takes no locks: there the list is only read.
        if (dropped.Count > 0 && !Releasing)
            lock (Gate) _owned = [.. _owned.Where(x => !dropped.Contains(x))];
        // Not recorded at all (should never happen): un-owned, and shown only if its Focus owner was
        // minimized (Windows hid it along with its owner). Not for a merely hidden owner (a pop-out closed to
        // the tray, the main window): there the app may have hidden it itself. WebView2's popups are Focus's pages.
        try
        {
            // Not the dropped entries: their HWND may be another window now that Focus owns (a handle reused
            // mid-attach), which only this sweep can give back. Mid-crash they are still in _owned.
            var known = _owned.Where(x => !dropped.Contains(x)).Select(x => x.Hwnd).ToHashSet();
            var stray = new List<IntPtr>();
            Native.EnumWindows((h, _) =>
            {
                var pid = Native.GetPid(h);
                if (pid == OurPid || HandsOff.Pid(pid) || known.Contains(h.ToInt64())) return true;
                if (Ours(h)) stray.Add(h);
                return true;
            }, IntPtr.Zero);
            foreach (var h in stray)
            {
                var process = Native.GetProcessName(h);
                if (process.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase)) continue;
                var owner = Native.GetWindow(h, Native.GW_OWNER);
                var ownerDown = Native.IsIconic(owner);
                log?.Invoke($"quit check: unrecorded window 0x{h.ToInt64():X} [{process}] \"{Native.GetTitle(h)}\" owned by Focus, un-owning it");
                Native.SetWindowLongPtr(h, Native.GWLP_HWNDPARENT, IntPtr.Zero);
                Native.SetTransitionsDisabled(h, false);
                UnownOrRetry(h, log, Ours);
                if (ownerDown && !Native.IsWindowVisible(h)) Native.ShowWindowAsync(h, Native.SW_SHOWNA);
                // Unrecorded, so whether it had a button is unknown: the taskbar's own rule decides.
                if (!Releasing) log?.Invoke($"quit check: 0x{h.ToInt64():X} {TaskbarButtons.Add(h, hadButton: true)}");
                if (OwnerRules.GivenBack(Ours(h), viaHelper: false, given: false)) given.Add(h);
                else stillOwned?.Add(h);
            }
        }
        catch (Exception ex) { log?.Invoke($"quit check: window sweep failed: {ex.Message}"); }
        return given;
    }

    static void UnownOrRetry(IntPtr h, Action<string>? log, Func<IntPtr, bool> ours)
    {
        if (!ours(h)) { log?.Invoke($"quit check: 0x{h.ToInt64():X} {OwnerNow(h)}"); return; }
        Native.SetWindowLongPtr(h, Native.GWLP_HWNDPARENT, IntPtr.Zero);
        log?.Invoke($"quit check: 0x{h.ToInt64():X} retried: {OwnerNow(h)}");
    }

    /// How many windows are recorded, and how many Focus has owned this run (for the Quit log).
    public static (int Guarded, int EverOwned, int StillOwned) Counts()
    {
        var still = 0;
        foreach (var w in _owned)
            if (Native.IsWindow(new IntPtr(w.Hwnd)) && OwnedByUs(new IntPtr(w.Hwnd))) still++;
        return (_snapshot.Length, _owned.Length, still);
    }

    /// When attached-windows.json was last written (Environment.TickCount64; 0: not this run).
    internal static long LastSavedAt => Volatile.Read(ref _lastSavedAt);
    static long _lastSavedAt;

    static bool Persist(int tries = SafeFile.WriteTries) => Write(null, tries);

    /// mayWrite: asked once the records are turned into text, so any give-back that text holds had started by then.
    /// One that starts later (a crash on another thread) isn't in it. False: the file stays as it was.
    static bool Write(Func<AttachedWindow[], bool>? mayWrite, int tries = SafeFile.WriteTries)
    {
        // The start couldn't read the file: it may hold the last run's records of windows still hidden. Never
        // written over until a read works (TryReadLate, outside Gate).
        if (FileGate.Unread)
        {
            Store.Log("save attached windows skipped: attached-windows.json still can't be read, so it isn't written over");
            return false;
        }
        // The last run's records read late ride along until TryReadLate has dealt with them, so a crash meanwhile
        // still gives their windows back. A window this run holds a record of has the newer one (InheritLate).
        var all = LateRecords.ToSave(_snapshot, _carriedHidden, _lateRecords, x => x.Hwnd);
        try
        {
            if (!SafeFile.Write(() => JsonSerializer.Serialize(all, Json), () => mayWrite?.Invoke(all) != false,
                    json => SafeFile.WriteAtomic(FilePath, json, Math.Min(tries, SaveTries)))) return false;
            Volatile.Write(ref _lastSavedAt, Environment.TickCount64);
            return true;
        }
        catch (Exception ex) { Store.Log($"save attached windows failed: {ex.Message}"); return false; }
    }

    /// The start's rewrite of attached-windows.json failed, so it still holds the last run's records: written
    /// again a few times, soon, so a kill meanwhile doesn't have the next start go over them again. Stops once
    /// any save works (an attach or give-back saves too), or after about ten minutes.
    static void RewriteSoon()
    {
        int[] delaysMs = [1000, 3000, 10_000, 30_000, 60_000];
        var since = LastSavedAt;
        var tries = 0;
        System.Threading.Timer? timer = null;
        _rewriteTimer = timer = new System.Threading.Timer(_ =>
        {
            try
            {
                bool done;
                if (Releasing) done = true; // crash path: no locks, no file IO
                else if (LastSavedAt != since) done = true;
                else lock (Gate) done = Persist();
                tries++;
                if (done) { if (!Releasing) Store.Log($"attached-windows.json rewritten after the start (try {tries})"); }
                else if (tries >= 14) { Store.Log("attached-windows.json: still not rewritten after the start, left to the next save"); done = true; }
                if (done) timer?.Dispose();
                else timer?.Change(delaysMs[Math.Min(tries, delaysMs.Length - 1)], Timeout.Infinite);
            }
            catch (Exception ex) { Store.Log($"attached-windows.json rewrite failed: {ex.Message}"); timer?.Dispose(); }
        }, null, Timeout.Infinite, Timeout.Infinite);
        timer.Change(delaysMs[0], Timeout.Infinite);
    }
    static System.Threading.Timer? _rewriteTimer; // held, so it isn't collected before it's done

    /// An admin window from the last session (ViaHelper): Focus can't write to it (UIPI) and never cropped
    /// it. Focus's death set its owner to 0 (a helper still running gave it back already). Admin windows
    /// are never hidden by Focus, but Windows hides owned windows while their owner is minimized, so one can
    /// be left hidden: only the helper can show it (ViewManager.OfferHiddenAdminOrphans, then ShowOrphan).
    static void NoteAdminOrphan(AttachedWindow w)
    {
        var h = new IntPtr(w.Hwnd);
        var owner = Native.GetWindowLongPtr(h, Native.GWLP_HWNDPARENT);
        var hidden = !Native.IsWindowVisible(h);
        Store.Log($"restore orphan 0x{w.Hwnd:X}: admin window, {(owner == IntPtr.Zero ? "unowned" : $"owned by 0x{owner:X}")}, {(hidden ? "hidden" : "shown")}{(w.Given ? ", given back already" : "")}");
        if (hidden && owner == IntPtr.Zero && !w.Given)
            lock (HiddenAdmin) if (!HiddenAdmin.Any(x => Same(x.Window, w))) HiddenAdmin.Add(new() { Window = w, Since = DateTime.UtcNow });
    }

    /// A hidden admin window waiting for the helper's ShowOrphan. Since: when a start first found it hidden.
    /// Offers: starts that offered it without the user accepting (an accept resets it).
    public sealed class HiddenAdminRecord
    {
        public AttachedWindow Window { get; set; } = new();
        public DateTime Since { get; set; }
        public int Offers { get; set; }
    }

    /// Hidden admin windows still waiting for ShowOrphan, kept in their own file (hidden-admin-windows.json)
    /// across starts: a record goes when ShowOrphan said Ok, the window is shown (by its app or the user), owned
    /// or gone, or the record is too old to trust (TooOld). Never in _snapshot: nothing else may act on them.
    static readonly List<HiddenAdminRecord> HiddenAdmin = [];
    static readonly string HiddenAdminFile = Path.Combine(Store.Dir, "hidden-admin-windows.json");
    // The file is there but couldn't be read (held by antivirus or a backup, say): it is never written over
    // until a save manages to read it and merge its records in (SaveHiddenAdmin).
    static bool _hiddenAdminUnread;

    /// Focus checks a window only while it runs, so between runs its app (or the user, from the app's tray icon)
    /// may have shown it and hidden it again on purpose. A record this old, or offered at this many starts
    /// without an accept, is no longer trusted to be the crash's doing: it is dropped (logged).
    const int MaxDays = 7, MaxOffers = 5;
    static string? TooOld(HiddenAdminRecord r) =>
        DateTime.UtcNow - r.Since > TimeSpan.FromDays(MaxDays) ? $"recorded more than {MaxDays} days ago"
        : r.Offers >= MaxOffers ? $"offered at {r.Offers} starts without an accept" : null;

    static bool Same(AttachedWindow a, AttachedWindow b) => a.Hwnd == b.Hwnd && a.Pid == b.Pid && a.ProcessStart == b.ProcessStart;

    /// Why this window needs no showing any more, or null: gone, shown, or owned again (a tab, say).
    /// Unverifiable records (transient StartTimeToUndo failure) return null so they are retained without touching the window.
    static string? NotOrphan(AttachedWindow w) => w.CheckIdentity() switch
    {
        AttachedWindow.WindowIdentity.Different => "gone",
        AttachedWindow.WindowIdentity.Unverifiable => null,
        _ => NotOrphanState(new IntPtr(w.Hwnd)),
    };

    static string? NotOrphanState(IntPtr h) =>
        Native.IsWindowVisible(h) ? "shown (by its app or the user)"
        : Native.GetWindowLongPtr(h, Native.GWLP_HWNDPARENT) != IntPtr.Zero ? "owned now" : null;

    /// Earlier sessions' records, merged in (at start, and by a save after a failed read). Each still has to be
    /// the same window, hidden, unowned and not too old, or it is dropped (logged). False: the file couldn't be
    /// read (IO), so it stays as it is. One that doesn't parse is kept as .bad, then replaced.
    static bool LoadHiddenAdmin()
    {
        if (!File.Exists(HiddenAdminFile)) return true;
        HiddenAdminRecord?[]? saved;
        try { saved = JsonSerializer.Deserialize<HiddenAdminRecord?[]>(File.ReadAllText(HiddenAdminFile), Json); }
        catch (JsonException ex)
        {
            Store.Log($"hidden-admin-windows.json unreadable, kept as .bad: {ex.Message}");
            Store.KeepBadCopy(HiddenAdminFile);
            return true;
        }
        catch (Exception ex)
        {
            Store.Log($"hidden-admin-windows.json couldn't be read, left as it is: {ex.Message}");
            return false;
        }
        foreach (var r in saved ?? [])
        {
            if (r?.Window is not { } w) continue;
            var why = w.CheckIdentity() == AttachedWindow.WindowIdentity.Unverifiable
                ? TooOld(r)
                : NotOrphan(w) ?? TooOld(r);
            Store.Log($"hidden admin window 0x{w.Hwnd:X} from an earlier session: {(why != null ? $"{why}, record dropped" : $"still hidden, kept (since {r.Since:u}, offered {r.Offers}x)")}");
            if (why == null) lock (HiddenAdmin) if (!HiddenAdmin.Any(x => Same(x.Window, w))) HiddenAdmin.Add(r);
        }
        return true;
    }

    /// Under the HiddenAdmin lock. The file goes when no record is left. After a failed read the file is read
    /// (and merged) first; while it still can't be, nothing is written, so its records are never lost.
    /// False: nothing was written (the file still can't be read, or the write failed). Until a save works, the
    /// records ride along in attached-windows.json (CarryHidden), so a quit or crash meanwhile loses none.
    static bool SaveHiddenAdmin()
    {
        var ok = false;
        if (_hiddenAdminUnread && !LoadHiddenAdmin()) Store.Log("hidden admin windows: their file still can't be read, not saved");
        else
        {
            _hiddenAdminUnread = false;
            try
            {
                if (HiddenAdmin.Count == 0) { if (File.Exists(HiddenAdminFile)) File.Delete(HiddenAdminFile); }
                else SafeFile.WriteAtomic(HiddenAdminFile, JsonSerializer.Serialize(HiddenAdmin, Json), SaveTries);
                ok = true;
            }
            catch (Exception ex) { Store.Log($"save hidden admin windows failed: {ex.Message}"); }
        }
        CarryHidden(ok ? [] : [.. HiddenAdmin.Select(r => r.Window)]);
        return ok;
    }

    /// Hidden admin windows whose own file couldn't be written: Persist adds them to attached-windows.json. They are
    /// never in _snapshot, so nothing acts on them this run; the next start's RestoreOrphans reads them as ViaHelper
    /// records, which it only notes (NoteAdminOrphan, deduplicated), never gives back. Under the HiddenAdmin lock
    /// (then Gate: nothing takes them the other way round).
    static volatile AttachedWindow[] _carriedHidden = [];
    static void CarryHidden(AttachedWindow[] windows)
    {
        if (windows.Length == 0 && _carriedHidden.Length == 0) return;
        if (windows.Length == 0) Store.Log("hidden admin windows: their own file is written again, no longer kept in attached-windows.json");
        else if (windows.Length != _carriedHidden.Length) Store.Log($"hidden admin windows: {windows.Length} kept in attached-windows.json until their own file can be written");
        lock (Gate) { _carriedHidden = windows; Persist(); }
    }

    /// How many hidden admin windows wait for ShowOrphan, for the offer at start, the tray and settings.
    public static int HiddenAdminOrphanCount { get { lock (HiddenAdmin) return HiddenAdmin.Count; } }

    /// A copy: each record stays until HiddenAdminResolved (ShowOrphan's Ok) or PruneHiddenAdmin drops it.
    public static List<AttachedWindow> HiddenAdminOrphans() { lock (HiddenAdmin) return [.. HiddenAdmin.Select(r => r.Window)]; }

    /// The start's offer was made (accepted false: each record's count goes up), or the user accepted one
    /// (accepted true: the counts start again).
    public static void HiddenAdminOffered(bool accepted)
    {
        lock (HiddenAdmin)
        {
            if (HiddenAdmin.Count == 0) return;
            foreach (var r in HiddenAdmin) r.Offers = accepted ? 0 : r.Offers + 1;
            SaveHiddenAdmin();
        }
    }

    /// This window needs no showing any more (ShowOrphan's Ok, or it is shown, owned or gone): its record goes.
    public static void HiddenAdminResolved(AttachedWindow w, string why)
    {
        lock (HiddenAdmin)
        {
            if (HiddenAdmin.RemoveAll(x => Same(x.Window, w)) == 0) return;
            SaveHiddenAdmin();
        }
        Store.Log($"hidden admin window 0x{w.Hwnd:X}: {why}, record dropped");
    }

    /// Drops the records of windows that are gone, shown (by their app or the user) or owned now.
    /// Unverifiable records are retained and skipped. Returns how many are left.
    public static int PruneHiddenAdmin()
    {
        foreach (var w in HiddenAdminOrphans())
        {
            var identity = w.CheckIdentity();
            if (identity == AttachedWindow.WindowIdentity.Unverifiable) continue;
            var why = identity == AttachedWindow.WindowIdentity.Different ? "gone" : NotOrphanState(new IntPtr(w.Hwnd));
            if (why != null) HiddenAdminResolved(w, why);
        }
        return HiddenAdminOrphanCount;
    }

    /// After a crash or kill, windows we hid would stay hidden and owned by a dead window.
    /// Give back only windows that are provably the ones we attached and still owned by our old window.
    public static void RestoreOrphans()
    {
        try { if (File.Exists(LegacyFile)) File.Delete(LegacyFile); } catch { } // raw HWNDs: not safe to act on
        _hiddenAdminUnread = !LoadHiddenAdmin();
        try { RestoreFromFile(); }
        // This start's hidden admin windows join the earlier ones in their file before the offer.
        finally { lock (HiddenAdmin) SaveHiddenAdmin(); }
    }

    /// attached-windows.json couldn't be read at start (Unread): Persist leaves it alone until TryReadLate reads it.
    static readonly ReadGate FileGate = new();
    /// The last run's records, read late (after a failed read at start), while TryReadLate gives their windows
    /// back: each Persist writes them along, so a crash meanwhile leaves them to the next start.
    static volatile AttachedWindow[] _lateRecords = [];
    static volatile string? _unreadWhy;
    /// Held while a late read runs: a second caller waits for it (LateRecords.WaitFor), rather than capturing a
    /// window while windows are being given back. Re-entrant, for KeepForRetry's Add on the reading thread.
    static readonly object LateRead = new();
    /// When this thread (a UI thread) last gave up waiting for LateRead: the rest of its attach doesn't wait again.
    [ThreadStatic] static long _lateGaveUpAt;
    static volatile bool _lateReading;
    /// The windows the late read dealt with (given back, or their crop and frame undone). Null until it's done.
    static volatile IReadOnlySet<long>? _lateTouched;
    /// No late read to come or running: attached-windows.json was read (at start or late) and dealt with.
    internal static bool LateSettled => !FileGate.Unread && !_lateReading;

    /// While attached-windows.json can't be read (so no window can be added): the last read's error.
    public static string? UnreadReason => FileGate.Unread ? _unreadWhy ?? "unknown error" : null;
    /// Something the user should hear about (any thread). Set by ViewManager.
    public static Action<string>? Notice;

    static AttachedWindow[] ParseRecords(string text) =>
        [.. (JsonSerializer.Deserialize<AttachedWindow?[]>(text, Json) ?? []).OfType<AttachedWindow>()];

    /// The last run's record of a window this run holds a record of now: the newer record takes over Focus's
    /// crop (the region on it is the last run's: Capture saw one, so it said CanCrop false) and frame change.
    static void InheritLate(AttachedWindow w, AttachedWindow late)
    {
        if (w.ViaHelper || late.ViaHelper) return;
        if (late.CanCrop && !w.CanCrop)
        {
            w.CanCrop = true;
            w.TrustRegion();
        }
        w.TakeFrameFrom(late);
    }

    /// attached-windows.json couldn't be read at start: one more try, outside Gate (Add calls it first). Once
    /// it reads, its records get what the start gives them (GiveBackRecords), so a window the last run left
    /// hidden comes back now, and a window this run holds again keeps the old record's crop and frame state.
    /// Add calls it too; WindowTab calls it before Capture, so a window given back here is captured afterwards.
    /// While another thread runs it, this waits for that one to finish.
    public static void TryReadLate()
    {
        if (LateSettled) return;
        // The UI thread waits briefly (a hung app can hold the give-back for long): its attach is then refused,
        // since Add publishes nothing while the read is unsettled.
        var ui = System.Windows.Application.Current?.Dispatcher.CheckAccess() == true;
        var waitMs = LateRecords.WaitFor(ui, Environment.TickCount64 - _lateGaveUpAt);
        if (!Monitor.TryEnter(LateRead, waitMs))
        {
            if (ui) _lateGaveUpAt = Environment.TickCount64;
            Store.Log($"attached-windows.json late read still running after {waitMs} ms, not waiting longer");
            return;
        }
        var mine = false;
        // The windows this read really dealt with (crop removed, or given back), for Publish (CaptureAgain).
        var dealt = new HashSet<long>();
        try
        {
            if (!FileGate.Unread) return; // read meanwhile (waited for), or this thread's own read (KeepForRetry)
            _lateReading = mine = true;
            var r = SafeFile.Read(FilePath, ParseRecords);
            if (r.Outcome == ReadOutcome.Unreadable) { _unreadWhy = r.Error; return; }
            if (r.Outcome == ReadOutcome.Bad)
            {
                Store.Log($"attached-windows.json read at last but doesn't parse, kept as .bad: {r.Error}");
                Store.KeepBadCopy(FilePath);
            }
            else if (r.Outcome == ReadOutcome.Missing) Store.Log("attached-windows.json gone before it could be read");
            var read = r.Outcome == ReadOutcome.Ok
                ? r.Value!.Select(w => (Window: w, Identity: w.CheckIdentity()))
                    .Where(x => x.Identity != AttachedWindow.WindowIdentity.Different).ToArray()
                : [];
            AttachedWindow[] rest;
            lock (Gate)
            {
                FileGate.MayWrite(() => r.Outcome);
                var held = _snapshot.Select(x => x.Hwnd).ToHashSet();
                var ever = _owned.Select(x => x.Hwnd).ToHashSet();
                var left = new List<AttachedWindow>();
                foreach (var (w, identity) in read)
                {
                    if (identity == AttachedWindow.WindowIdentity.Unverifiable)
                    {
                        if (!held.Contains(w.Hwnd)) left.Add(w);
                        continue;
                    }
                    switch (LateRecords.FateOf(w.Hwnd, held, ever))
                    {
                        case LateRecords.Fate.Inherit: InheritLate(_snapshot.First(x => x.Hwnd == w.Hwnd), w); break;
                        case LateRecords.Fate.Finish: w.MarkGiven(); left.Add(w); break;
                        default: left.Add(w); break;
                    }
                }
                _lateRecords = rest = [.. left];
                Persist(); // all of it on disk before any window is touched
            }
            Store.Log($"attached-windows.json read at last: {read.Length} of the last run's records, {read.Length - rest.Length} taken over by this run's, the rest handled as at start");
            bool HeldNow(AttachedWindow w) => _snapshot.Any(x => x.Hwnd == w.Hwnd);
            var (failed, cropLeft, given) = GiveBackRecords(rest, HeldNow, dealt);
            lock (HiddenAdmin) SaveHiddenAdmin();
            // The records kept for another try go back in before the late ones are let go, so they are
            // never only in memory.
            KeepForRetry(rest, failed, cropLeft, HeldNow);
            lock (Gate) { _lateRecords = []; Persist(); }
            if (given > 0)
                Notice?.Invoke($"Focus gave back {(given == 1 ? "a window" : $"{given} windows")} its last run left hidden. It couldn't read its records at start.");
        }
        catch (Exception ex) { Store.Log($"attached-windows.json late read failed: {ex}"); }
        finally
        {
            if (mine)
            {
                if (!FileGate.Unread) _lateTouched = dealt;
                _lateReading = false;
            }
            Monitor.Exit(LateRead);
        }
    }

    static void RestoreFromFile()
    {
        // A sharing violation (antivirus, backup, indexer) is retried; an IO error never counts as bad JSON.
        var r = SafeFile.Read(FilePath, ParseRecords, tries: 4, waitMs: 250);
        lock (Gate) FileGate.Started(r.Outcome);
        if (r.Outcome == ReadOutcome.Missing) return;
        if (r.Outcome == ReadOutcome.Unreadable)
        {
            Store.Log($"attached-windows.json couldn't be read after 4 tries, left as it is and not written over until it can be read: {r.Error}");
            _unreadWhy = r.Error;
            return;
        }
        var saved = r.Value;
        if (r.Outcome == ReadOutcome.Bad)
        {
            Store.Log($"attached-windows.json unreadable, kept as .bad: {r.Error}");
            Store.KeepBadCopy(FilePath);
        }
        var (giveBackFailed, cropLeft, _) = GiveBackRecords(saved ?? [], _ => false);
        // This start's hidden admin windows are on disk before the only other record of them goes. If their own
        // file can't be written, the save rewrote attached-windows.json with just them (CarryHidden): this run's
        // other records are done with, so the next start doesn't restore them twice. Then it isn't deleted.
        // Nothing to carry (no hidden admin window in memory; a locked file's own records stay in it): deleted
        // all the same, or the next start would restore this run's other records again.
        bool wrote;
        lock (HiddenAdmin) wrote = SaveHiddenAdmin() || HiddenAdmin.Count == 0;
        // The records kept for another try go in first (each Add rewrites the file with this run's records),
        // so they are never only in memory. Then the file holds just them, or goes if there are none. A failed
        // rewrite leaves it as it was (it still holds them) and is tried again soon (StartRecords.AfterRestore).
        KeepForRetry(saved ?? [], giveBackFailed, cropLeft, _ => false);
        StartRecords.FileStep step;
        lock (Gate) step = StartRecords.AfterRestore(wrote, _snapshot.Length, () => Persist());
        if (step == StartRecords.FileStep.Delete) { try { File.Delete(FilePath); } catch { } }
        else if (step == StartRecords.FileStep.KeepStale) RewriteSoon();
        else if (step == StartRecords.FileStep.KeepForHiddenAdmin)
            Store.Log("attached-windows.json kept: it holds the hidden admin windows until their own file can be written");
    }

    /// What the start does with the last run's records (also TryReadLate, for a file read late): each crop
    /// is removed and each window still owned by the dead Focus, or left unowned and hidden, is given back.
    /// skip: a window this run holds now (attached during a late read), left alone. given: windows given back.
    /// dealt: gets each window whose crop was removed (confirmed) or that was given back (its state changed here).
    static (List<AttachedWindow> Failed, List<AttachedWindow> CropLeft, int Given) GiveBackRecords(IEnumerable<AttachedWindow> saved,
        Func<AttachedWindow, bool> skip, ISet<long>? dealt = null)
    {
        var given = 0;
        // Kept for another try (Quit's last pass, or the next start): records whose give-back threw, and
        // ones whose crop is still there (removal threw, or still waiting on a hung app).
        var giveBackFailed = new List<AttachedWindow>();
        var cropLeft = new List<AttachedWindow>();
        foreach (var w in saved)
        {
            try
            {
                if (skip(w)) continue;
                var identity = w.CheckIdentity();
                if (identity == AttachedWindow.WindowIdentity.Different) continue;
                if (identity == AttachedWindow.WindowIdentity.Unverifiable)
                {
                    Store.Log($"restore orphan 0x{w.Hwnd:X}: process start time unreadable, keeping record without touching window");
                    giveBackFailed.Add(w);
                    continue;
                }
                if (w.ViaHelper) { NoteAdminOrphan(w); continue; }
                // A crop is removed whoever owns the window now: it may have been given back already
                // (by the crash handler) with its title bar still cut away. Its own try: a failure here
                // mustn't skip the give-back below.
                // dealt: only once the region is really gone (not handed to a thread of its own, or disowned).
                try
                {
                    if (!w.ClearCrop()) { Store.Log($"restore orphan {w.Hwnd}: clear crop failed"); cropLeft.Add(w); }
                    else if (w.RegionRemoved) dealt?.Add(w.Hwnd);
                }
                catch (Exception ex) { Store.Log($"restore orphan {w.Hwnd}: clear crop failed: {ex.Message}"); cropLeft.Add(w); }
                // Still owned by our dead window, or unowned and hidden: when a cross-thread owner dies
                // (any hard kill of Focus, whichever view window was the host), Windows sets the owner
                // to 0, so a stale Host is covered here too. Pid + start time already prove it's the same window.
                var h = new IntPtr(w.Hwnd);
                // Show/hide animations back on even when the give-back below is skipped (a hard kill leaves
                // the visible tab's window unowned and shown, so it never reaches Release).
                Native.SetTransitionsDisabled(h, false);
                var owner = Native.GetWindowLongPtr(h, Native.GWLP_HWNDPARENT).ToInt64();
                if (owner != w.Host && !(owner == 0 && !Native.IsWindowVisible(h)))
                {
                    // Shown and unowned: Windows cleared the owner when Focus died (a hard kill). It may
                    // still have no taskbar button.
                    if (owner == 0) Store.Log($"restore orphan 0x{w.Hwnd:X}: unowned and shown; {TaskbarButtons.Add(h, w.HadTaskbarButton)}");
                    continue;
                }
                if (!w.Given) given++;
                w.Release();
                dealt?.Add(w.Hwnd);
                Store.Log($"restore orphan 0x{w.Hwnd:X}: given back; {OwnerNow(h)}; {w.TaskbarNote}");
            }
            catch (Exception ex) { Store.Log($"restore orphan {w.Hwnd} failed: {ex.Message}"); giveBackFailed.Add(w); }
        }
        return (giveBackFailed, cropLeft, given);
    }

    /// Records kept for another try after GiveBackRecords (Quit's last pass, or the next start).
    static void KeepForRetry(IEnumerable<AttachedWindow> saved, List<AttachedWindow> giveBackFailed, List<AttachedWindow> cropLeft, Func<AttachedWindow, bool> skip)
    {
        // A kept crop-only record is given back already (or is the user's window now), so a later Release
        // only removes the crop. Known leftover, harmless and cleaned up by the next start: a pending
        // clear that finishes just before MarkGiven leaves its record behind. A newer attach of the same
        // window replaces the record and takes its crop over (Publish).
        foreach (var w in saved)
        {
            if (skip(w)) continue; // held again this run: its newer record took this one's state over (InheritLate)
            if (giveBackFailed.Contains(w)) { Add(w); continue; }
            if (!w.ClearPending && !cropLeft.Contains(w) && !FrameLeft(w)) continue;
            w.MarkGiven();
            Add(w);
        }
    }
}
