using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace FocusApp;

/// Dividers and Close pane's Undo (fractal PR 4b). A thumb sits in each gap between panes: a drag moves a ghost line,
/// the release sets the ratio (DividerRules), a double-click goes back to half and half. The ghost is WPF, so it shows
/// over strips, gaps and empty panes, and app windows stay above it. With one pane there are no thumbs.
partial class ViewWindow
{
    readonly List<Thumb> _dividers = new();
    Border? _ghost;
    // The divider being dragged and the tree it started on: a release on another tree changes nothing.
    (SplitNode Tree, Divider Divider)? _drag;

    DipRect HostDip() => new(0, 0, Host.ActualWidth, Host.ActualHeight);

    /// One thumb per divider, at the divider's pixel rect (DividerRules.Dividers) in the content area's DIPs.
    void LayoutDividers(IReadOnlyList<Divider> all, Point tl, double dpi)
    {
        while (_dividers.Count > all.Count)
        {
            PaneLayer.Children.Remove(_dividers[^1]);
            _dividers.RemoveAt(_dividers.Count - 1);
        }
        while (_dividers.Count < all.Count) _dividers.Add(NewDivider());
        for (var i = 0; i < all.Count; i++)
        {
            var (t, d) = (_dividers[i], all[i]);
            t.Tag = d;
            t.Cursor = d.Dir == SplitDir.Horizontal ? Cursors.SizeWE : Cursors.SizeNS;
            Canvas.SetLeft(t, (d.Rect.Left - tl.X) / dpi);
            Canvas.SetTop(t, (d.Rect.Top - tl.Y) / dpi);
            t.Width = d.Rect.Width / dpi;
            t.Height = d.Rect.Height / dpi;
        }
    }

    Thumb NewDivider()
    {
        var face = new FrameworkElementFactory(typeof(Border));
        face.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        // Focusable: a Thumb isn't by default, so the arrow keys below and the focus light would never run (sweep2 4).
        var t = new Thumb { Template = new ControlTemplate(typeof(Thumb)) { VisualTree = face }, Background = Brushes.Transparent,
            Focusable = true, IsTabStop = true };
        AutomationProperties.SetName(t, "Pane divider");
        t.ToolTip = "Drag, or use the arrow keys, to resize the panes. Double-click for half and half.";
        void Lit() { if (t.IsMouseOver || t.IsKeyboardFocused) t.SetResourceReference(BackgroundProperty, "Stroke"); else t.Background = Brushes.Transparent; }
        t.MouseEnter += (_, _) => Lit();
        t.MouseLeave += (_, _) => Lit();
        t.GotKeyboardFocus += (_, _) => Lit();
        t.LostKeyboardFocus += (_, _) => Lit();
        // From the keyboard: each arrow press is one release (DividerRules.KeyDelta), so the tree is written per step.
        t.KeyDown += (_, e) =>
        {
            // An arrow across the split does nothing, and keeps the keyboard here (no move to a nearby strip).
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) e.Handled = true;
            if (_drag != null || t.Tag is not Divider d
                || DividerRules.KeyDelta(d.Dir, e.Key.ToString(), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) is not { } delta) return;
            e.Handled = true;
            SetLayout(DividerRules.Release(ShownLayout(), ShownLayout(), d.Path, HostDip(), delta, PaneFloors()));
        };
        t.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2 || t.Tag is not Divider d) return;
            e.Handled = true; // no drag
            SetLayout(DividerRules.Reset(ShownLayout(), d.Path, HostDip()));
        };
        t.DragStarted += (_, _) =>
        {
            if (ShownLayout() is not Split tree || t.Tag is not Divider d) return;
            _drag = (tree, d);
            MoveGhost(0);
        };
        t.DragDelta += (_, e) => { if (_drag is { } g) MoveGhost(Along(g.Divider, e.HorizontalChange, e.VerticalChange)); };
        t.DragCompleted += (_, e) =>
        {
            var drag = _drag;
            _drag = null;
            if (_ghost != null) _ghost.Visibility = Visibility.Collapsed;
            if (drag is { } g && !e.Canceled)
                SetLayout(DividerRules.Release(ShownLayout(), g.Tree, g.Divider.Path, HostDip(), Along(g.Divider, e.HorizontalChange, e.VerticalChange), PaneFloors()));
            FloorAfterDrag(); // a floor seen during the drag is laid out now (ViewWindow.PaneFloors)
        };
        PaneLayer.Children.Add(t);
        return t;
    }

    static double Along(Divider d, double dx, double dy) => d.Dir == SplitDir.Vertical ? dy : dx;

    void MoveGhost(double delta)
    {
        if (_drag is not { } g || DividerRules.Drag(g.Tree, g.Divider.Path, HostDip(), delta, PaneFloors()) is not { } at) return;
        if (_ghost == null)
        {
            _ghost = new Border { IsHitTestVisible = false, Opacity = 0.7 };
            _ghost.SetResourceReference(Border.BackgroundProperty, "Accent");
            Panel.SetZIndex(_ghost, 1); // over strips added after it (review-259 Nit 1)
            PaneLayer.Children.Add(_ghost);
        }
        Canvas.SetLeft(_ghost, at.Ghost.X);
        Canvas.SetTop(_ghost, at.Ghost.Y);
        _ghost.Width = at.Ghost.Width;
        _ghost.Height = at.Ghost.Height;
        _ghost.Visibility = Visibility.Visible;
    }

    /// A divider moved: the view's tree changes (only while Split panes shows it), is saved, and the panes are laid out.
    void SetLayout(SplitNode tree)
    {
        if (_ws is not { } ws || !Settings.Current.SplitPanes || ws.Layout is not Split || Equals(tree, ws.Layout)) return;
        ws.Layout = tree;
        _views.Save();
        LayoutPaneStrips();
        PositionActiveWindow();
    }

    /// Close pane's Undo toast (PaneUndo): the pane comes back with its tabs, unless the panes changed since. The toast
    /// can move to another window (KeepToast, HandToastTo), so the view's own window runs the Undo; when the view is
    /// gone or not shown, a shown window says so (review-259 Low 2).
    void OfferPaneUndo(Workspace ws, PaneClose<TabBase>? closed)
    {
        if (closed == null) return;
        ShowToast(PaneUndo.Closed, "Undo", () =>
        {
            var host = _views.Views.Contains(ws) ? _views.HostWindowOf(ws) : null;
            if (host is { IsVisible: true } && host.View == ws) host.UndoPaneClose(ws, closed);
            else _views.ViewWindows.FirstOrDefault(w => w.IsVisible)?.ShowToast(PaneUndo.Away);
        });
    }

    void UndoPaneClose(Workspace ws, PaneClose<TabBase> closed)
    {
        if (ws != _ws || !Settings.Current.SplitPanes) { ShowToast(PaneUndo.Away); return; }
        (SplitNode Layout, Guid Focused, TabBase? Active)? done;
        _syncingStrips = true; // the strips refilter as tabs move back: that is no pick
        try { done = PaneUndo.Undo(closed, ws.Layout, ws.FocusedPane, _active, ws.PaneShown, ws.Tabs, t => t.PaneId, (t, p) => t.PaneId = p); }
        finally { _syncingStrips = false; }
        if (done is not { } d) { ShowToast(PaneUndo.Changed); return; }
        ws.Layout = d.Layout;
        ws.FocusedPane = d.Focused;
        _views.Save();
        BuildPanes();
        if (d.Active == null) ShowNothing();
        else if (d.Active != _active) Select(d.Active, remember: false, "pane close undone");
        SyncPaneStrips();
        Resume(); // hides what no pane shows now, and lays out the rest
    }
}
