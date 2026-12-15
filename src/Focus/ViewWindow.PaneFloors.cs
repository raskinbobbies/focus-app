using System.Windows.Media;

namespace FocusApp;

/// "Grow the pane" (owner 2026-12-04): an app whose minimum size is more than its pane keeps a bigger window and reaches
/// over a divider, a neighbour's strip or the view's edge. Focus then remembers that size as the window's floor and lays
/// the panes out again with it (SplitTree.Layout grows the pane where its neighbours can spare it), so the app lines up
/// with its pane and its strip shows. Floors live in memory only, per window, and only grow; the saved ratios are the
/// user's own (a floor never writes the tree). Measured from EdgeBlockers' own read after a placement: no new call on
/// the window, never for an admin window (no read), and a Hands off window has no read (its blockers are gone).
partial class ViewWindow
{
    readonly Dictionary<IntPtr, (PaneFloor Floor, int Grows)> _appFloors = [];
    bool _floorLayoutQueued, _floorAfterDrag;

    /// Each pane's floor: the floor of the window shown in it. Floors of windows no view in this window holds any more
    /// (closed, released, moved to a view shown elsewhere) go first; a view switch keeps them (review-272 Low 3).
    /// Null with none, which is today's layout.
    IReadOnlyDictionary<Guid, PaneFloor>? PaneFloors()
    {
        if (_appFloors.Count == 0) return null;
        var held = _views.Views.Where(v => _views.HostWindowOf(v) == this).SelectMany(v => v.Tabs).OfType<WindowTab>()
            .Select(t => t.Hwnd).ToHashSet();
        foreach (var h in _appFloors.Keys.Where(h => !held.Contains(h)).ToList()) _appFloors.Remove(h);
        var layout = ShownLayout();
        var floors = new Dictionary<Guid, PaneFloor>();
        foreach (var t in ShownWindowsHere())
            if (!t.PoppedOut && !t.Saved.ViaHelper && _appFloors.TryGetValue(t.Hwnd, out var f))
                floors[ShownRules.PaneOf(layout, t.PaneId)] = f.Floor;
        return floors.Count == 0 ? null : floors;
    }

    /// After win went into body: when it kept a bigger window than asked, its floor grows and the panes are laid out
    /// once more (queued, one at a time). A floor that didn't grow asks nothing, so an app the view can't fit doesn't
    /// loop. During a divider drag the layout waits for the drag's end.
    void NoteFloor(WindowTab win, PxRect body)
    {
        if (_asked is not { } a || win.Saved.ViaHelper || EdgesFor(win).FreshRect(win.Hwnd) is not { } n) return;
        if (PanePlacement.FloorFor(body, StripPx(), a.Rect, new PxRect(n.Left, n.Top, n.Right, n.Bottom),
                VisualTreeHelper.GetDpi(this).DpiScaleX) is not { } seen) return;
        var had = _appFloors.TryGetValue(win.Hwnd, out var old);
        var (floor, grew) = PanePlacement.Grow(had ? old.Floor : null, seen);
        if (!grew) return;
        if (had && old.Grows >= PanePlacement.MaxFloorGrows) // bounded: an app that keeps growing stops here
        {
            if (old.Grows > PanePlacement.MaxFloorGrows) return; // said once (review-272 Low 4)
            _appFloors[win.Hwnd] = (old.Floor, old.Grows + 1);
            Store.Log($"pane floor [{win.Process}]: not grown again after {PanePlacement.MaxFloorGrows} times, it kept {seen.Width:0}x{seen.Height:0} DIPs");
            return;
        }
        _appFloors[win.Hwnd] = (floor, old.Grows + 1);
        Store.Log($"pane floor [{win.Process}]: {floor.Width:0}x{floor.Height:0} DIPs, the pane grows to fit it");
        if (_drag != null) _floorAfterDrag = true;
        else QueueFloorLayout();
    }

    void QueueFloorLayout()
    {
        if (_floorLayoutQueued) return;
        _floorLayoutQueued = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _floorLayoutQueued = false;
            if (_drag != null) { _floorAfterDrag = true; return; }
            LayoutPaneStrips();
            PositionActiveWindow();
        });
    }

    /// A divider drag ended: a floor seen during it is laid out now.
    void FloorAfterDrag()
    {
        if (!_floorAfterDrag) return;
        _floorAfterDrag = false;
        QueueFloorLayout();
    }
}
