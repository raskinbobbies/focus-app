using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusApp;

/// Dragging tabs between the tab areas (Decision 1). A tab bar runs the drag (TabListBase) and asks this
/// window where the cursor is: over a shown area, an accent line marks where the tabs land; over the edge
/// of the content area, a drop zone stands in for each hidden (empty) area, and letting go there makes that
/// area with the tabs. A drag of a picked tab carries the whole selection, in order.
public partial class ViewWindow : ITabDragHost
{
    // The drop zones, by area, while a drag is under way. Popups, so they show over an attached app window
    // or web page (which are windows of their own, above any WPF drawn in the content area).
    readonly Dictionary<TabArea, (Popup Popup, Border Card)> _zones = [];
    TabArea? _litZone;
    // Where the last DragOver would drop: the drag (and its zones) ends just before Drop runs.
    (TabArea Area, TabBase? Before)? _dropSpot;

    IReadOnlyList<TabBase> ITabDragHost.DragTabs(TabBase tab) => MenuTabs(tab);

    void ITabDragHost.DragZones(bool show)
    {
        foreach (var bar in Bars) bar.HideMark();
        foreach (var z in _zones.Values) z.Popup.IsOpen = false;
        _zones.Clear();
        _litZone = null;
        _tabDrag = show; // the sidebar stays open (or closed) through it
        HidePaneDrop(close: true);
        HideViewStripDropHighlight();
        if (show) { HideViewStripPeek(); _stripDropTarget = null; (_dropSpot, _paneSpot) = (null, null); }
        else Dispatcher.BeginInvoke(() => { if (!_tabDrag) _stripDropTarget = null; });
        if (!show || _ws == null || !Host.IsVisible || _strips.Count > 0) return; // split: the panes take drops (PaneDrag)
        double w = Host.ActualWidth, h = Host.ActualHeight, band = 44;
        bool top = _top.IsEmpty, bottom = _bottom.IsEmpty;
        if (top) AddZone(TabArea.Top, "Drop here for a top strip", new Rect(0, 0, w, band));
        if (bottom) AddZone(TabArea.Bottom, "Drop here for a bottom strip", new Rect(0, h - band, w, band));
        // The sidebar's band runs between the top and bottom ones.
        double y0 = top ? band : 0, y1 = bottom ? h - band : h;
        if (_left.IsEmpty && y1 - y0 > 40) AddZone(TabArea.Left, "Drop here for a sidebar", new Rect(0, y0, band, y1 - y0));
    }

    void AddZone(TabArea area, string label, Rect r)
    {
        var text = new TextBlock { Text = label, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI") };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        if (area == TabArea.Left) text.LayoutTransform = new RotateTransform(-90);
        var card = new Border { Width = r.Width, Height = r.Height, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Child = text, Opacity = 0.85, IsHitTestVisible = false };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Stroke");
        var popup = new Popup { Child = card, AllowsTransparency = true, Focusable = false, IsHitTestVisible = false,
            PlacementTarget = Host, Placement = PlacementMode.Relative, HorizontalOffset = r.X, VerticalOffset = r.Y };
        _zones[area] = (popup, card);
        popup.IsOpen = true;
    }

    /// Light the zone under the cursor (accent border, solid) and dim the rest.
    void LightZone(TabArea? area)
    {
        if (_litZone == area) return;
        _litZone = area;
        foreach (var (a, z) in _zones)
        {
            z.Card.SetResourceReference(Border.BorderBrushProperty, a == area ? "Accent" : "Stroke");
            z.Card.BorderThickness = new Thickness(a == area ? 2 : 1);
            z.Card.Opacity = a == area ? 1 : 0.85;
        }
    }

    /// Where letting go at p puts the tabs: an area and the tab they land in front of (null: the end).
    /// One tab over its own area isn't asked here (it moves live), so that area is skipped for it.
    (TabArea Area, TabBase? Before)? SpotAt(IReadOnlyList<TabBase> tabs, Native.POINT p)
    {
        (TabArea, TabBase?)? spot = null;
        foreach (var bar in Bars)
        {
            if (spot == null && !(tabs.Count == 1 && tabs[0].Area == bar.Area) && bar.MarkAt(p, tabs, out var before))
                spot = (bar.Area, before);
            else bar.HideMark();
        }
        TabArea? zone = null;
        if (spot == null && _zones.Count > 0)
        {
            // Where each band really is on screen: WPF nudges a popup back onto the screen if it would stick out.
            var at = new Point(p.X, p.Y);
            foreach (var (a, z) in _zones)
                if (z.Card.IsVisible && new Rect(z.Card.PointToScreen(new Point()),
                        z.Card.PointToScreen(new Point(z.Card.ActualWidth, z.Card.ActualHeight))).Contains(at)) zone = a;
            if (zone is { } area) spot = (area, null);
        }
        LightZone(zone);
        return _dropSpot = spot;
    }

    bool ITabDragHost.DragOver(IReadOnlyList<TabBase> tabs, Native.POINT? p)
    {
        if (p is { } at && _ws != null)
        {
            if (ViewStripDropAt(tabs, at))
            {
                HidePaneDrop(close: false);
                _paneSpot = null;
                foreach (var bar in Bars) bar.HideMark();
                LightZone(null);
                _dropSpot = null;
                return true;
            }
            ClearViewStripDropTarget();
            DragOverSide(); // over the rail: it opens, to drop between its rows
            return PaneSpotAt(tabs, at) || SpotAt(tabs, at) != null;
        }
        ClearViewStripDropTarget();
        HidePaneDrop(close: false);
        _paneSpot = null;
        foreach (var bar in Bars) bar.HideMark();
        LightZone(null);
        return false;
    }

    /// Each tab goes in front of the marked tab in turn (or to the end), so they arrive together and keep
    /// their order. One tab dragged there is shown after the drop, like a browser; a selection keeps the shown tab.
    void ITabDragHost.Drop(IReadOnlyList<TabBase> tabs, Native.POINT p)
    {
        if (DropOnViewStrip(tabs)) return;
        if (DropOnPane(tabs) || _ws is not { } ws || _dropSpot is not { } spot) return;
        _dropSpot = null;
        var (area, before) = spot;
        var moving = tabs.Where(ws.Tabs.Contains).ToList();
        foreach (var t in moving)
        {
            var index = before == null ? int.MaxValue
                : ws.Tabs.Where(o => o.Area == area && o != t).ToList().IndexOf(before);
            MoveTab(t, area, index < 0 ? int.MaxValue : index);
        }
        if (area == TabArea.Left) foreach (var g in moving.Select(t => t.Group).Distinct()) _left.Unfold(g);
        if (moving is [var one] && _active != one) Dispatcher.BeginInvoke(() =>
        {
            if (_ws == ws && ws.Tabs.Contains(one)) Select(one, cause: "drag");
        }, DispatcherPriority.Background);
    }

    /// A sidebar group was folded: its tabs are out of sight, so they leave the selection (#85 review).
    void UnpickGroup(TabGroup g)
    {
        foreach (var t in _picked.Where(t => t.Area == TabArea.Left && t.Group == g).ToList()) SetPicked(t, false);
        if (_anchor is { Area: TabArea.Left } a && a.Group == g) _anchor = null;
    }
}
