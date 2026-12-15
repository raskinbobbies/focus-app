using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace FocusApp;

/// The overlay shown at an edge of the screen while any window is being dragged: the right edge unless
/// settings say left, top or bottom (6a; top and bottom lay the targets in a row).
/// One target per focus view, plus "New view". It never takes focus or mouse input:
/// hit-testing is done against the cursor position, because the dragged window owns the mouse.
/// Looks (docs/UI_PLAN.md item 11): theme tokens, radius 12; the hot target fades in its view's colour.
/// It slides in over 160 ms while Ui.Animate; hiding is instant, so a drop is never held up.
public sealed class DropStrip : Window
{
    readonly StackPanel _panel = new() { Margin = new Thickness(8) };
    // The margin leaves room for the shadow (MenuShadow: blur 16, 4 down), so it fades out before the
    // window's edge; ShowAt offsets the window by it, keeping the visible strip 24 px from the screen edge.
    static readonly Thickness ShadowRoom = new(16, 16, 16, 20);
    readonly Grid _root = new() { Margin = ShadowRoom, RenderTransform = new TranslateTransform() };
    readonly List<(Border Box, Border Hot, Workspace? Target)> _targets = new();
    int _hover = -1;
    List<Workspace> _shown = new(); // what ShowAt last listed, to rebuild on a high-contrast switch
    StripEdge _edge; // read from settings as the strip appears, so a mid-drag rebuild stays where it is

    /// Set for a window Focus won't take (build plan 2i): the strip says why in place of its header, and its
    /// targets are dimmed and never highlight. Kept across mid-drag rebuilds; set again for each drag.
    public string? Refusal { get; set; }

    static readonly Duration ShowTime = new(TimeSpan.FromMilliseconds(160)), FadeTime = new(TimeSpan.FromMilliseconds(120));
    static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    const uint SWP_NOSIZE = 0x1;
    static readonly FontFamily Font =new("Segoe UI Variable Text, Segoe UI");

    public DropStrip()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Theme.Track(this);
        // High contrast on or off mid-drag: rebuild the targets with the other hot colours.
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
        Closed += (_, _) => SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
        // Follows Windows' "Animation effects" live, like the control styles (Theme/Controls.xaml).
        SetResourceReference(Ui.AnimateProperty, SystemParameters.ClientAreaAnimationKey);

        // The shadow is behind the strip, not on it: an effect on the strip would blur its text.
        var shadow = new Border { CornerRadius = new CornerRadius(12) };
        shadow.SetResourceReference(Border.BackgroundProperty, "Surface");
        shadow.SetResourceReference(EffectProperty, "MenuShadow");
        var strip = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = _panel };
        strip.SetResourceReference(Border.BackgroundProperty, "Surface");
        strip.SetResourceReference(Border.BorderBrushProperty, "Stroke");
        _root.Children.Add(shadow);
        _root.Children.Add(strip);
        Content = _root;
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            var ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE,
                new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
        };
    }

    bool Animate => Ui.GetAnimate(this);

    void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast) || !IsVisible) return;
        Native.GetCursorPos(out var p);
        ShowAt(_shown, p);
    }

    public void ShowAt(IEnumerable<Workspace> workspaces, Native.POINT cursor)
    {
        _shown = workspaces.ToList();
        if (!IsVisible) _edge = Settings.Current.StripPosition;
        // Rebuilt mid-drag: the hovered target (if it is still offered) stays hot, without a second fade.
        // A fresh drag (the strip hidden by Finish or CancelDrag) starts with nothing hot.
        var wasHovering = IsVisible && _hover >= 0;
        var hovered = wasHovering ? _targets[_hover] : default;
        _panel.Children.Clear();
        _targets.Clear();
        _hover = -1;
        var header = new TextBlock
        {
            Text = Refusal ?? "Drop into Focus view", FontFamily = Font, FontSize = 11, FontWeight = FontWeights.SemiBold,
            MaxWidth = 200, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        };
        header.SetResourceReference(TextBlock.ForegroundProperty, Refusal != null ? "Fg" : "Muted");
        _panel.Children.Add(header);
        foreach (var ws in _shown) AddTarget(ws.Name, ws);
        AddTarget("New view", null);
        if (Refusal != null) foreach (var t in _targets) t.Box.Opacity = 0.4;
        else if (wasHovering)
        {
            _hover = _targets.FindIndex(t => t.Target == hovered.Target);
            if (_hover >= 0) _targets[_hover].Hot.Opacity = 1;
        }

        Lay(across: _edge is StripEdge.Top or StripEdge.Bottom);

        // Onto the cursor's monitor first, so the strip takes that monitor's DPI before it's measured and
        // placed (as QuickSwitcher.Place does); else a row measured at 100% would overflow a 200% screen.
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        var work = Native.WorkAreaAt(cursor);
        if (Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST) != Native.MonitorFromPoint(cursor, Native.MONITOR_DEFAULTTONEAREST))
            Native.SetWindowPos(hwnd, IntPtr.Zero, work.Left, work.Top, 0, 0, SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);

        // Rebuilt mid-drag (a view added or closed) while already shown: no second slide-in.
        if (!IsVisible) SlideIn();
        Show();
        UpdateLayout();
        // Place in physical pixels on that monitor, inset from the edge so the cursor reaches a target
        // before it triggers Windows edge-snapping.
        Native.GetWindowRect(hwnd, out var me);
        if (_panel.Orientation == Orientation.Horizontal && me.Width > work.Width - 48)
        {
            // Too many views for a row on this screen: a column, still at the top or bottom.
            Lay(across: false);
            UpdateLayout();
            Native.GetWindowRect(hwnd, out me);
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        int X(double v) => (int)Math.Round(v * dpi.DpiScaleX);
        int Y(double v) => (int)Math.Round(v * dpi.DpiScaleY);
        var midX = work.Left + (work.Width - me.Width) / 2;
        var midY = work.Top + (work.Height - me.Height) / 2 + Y((ShadowRoom.Bottom - ShadowRoom.Top) / 2); // the strip, not its shadow
        var (x, y) = _edge switch
        {
            StripEdge.Left => (work.Left + 24 - X(ShadowRoom.Left), midY),
            StripEdge.Top => (midX, work.Top + 24 - Y(ShadowRoom.Top)),
            StripEdge.Bottom => (midX, work.Bottom - me.Height - 24 + Y(ShadowRoom.Bottom)),
            _ => (work.Right - me.Width - 24 + X(ShadowRoom.Right), midY),
        };
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, me.Width, me.Height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    /// The header and targets in a column (left, right) or a row (top, bottom).
    void Lay(bool across)
    {
        _panel.Orientation = across ? Orientation.Horizontal : Orientation.Vertical;
        foreach (FrameworkElement c in _panel.Children)
            c.Margin = c is TextBlock ? (across ? new Thickness(4, 0, 10, 0) : new Thickness(4, 0, 4, 6))
                : across ? new Thickness(3, 0, 3, 0) : new Thickness(0, 3, 0, 3);
    }

    /// 160 ms ease-out: opacity 0 → 1 and 8 px in from the screen edge. Targets are hit-tested where they
    /// are drawn (PointToScreen includes the slide), so a drop during it lands on what the user sees.
    void SlideIn()
    {
        var slide = (TranslateTransform)_root.RenderTransform;
        AnimationTimeline? fade = null, move = null;
        if (Animate)
        {
            var from = _edge is StripEdge.Right or StripEdge.Bottom ? 8 : -8; // in from the strip's own edge
            fade = new DoubleAnimation(0, 1, ShowTime) { EasingFunction = EaseOut };
            move = new DoubleAnimation(from, 0, ShowTime) { EasingFunction = EaseOut };
        }
        var across = _edge is StripEdge.Top or StripEdge.Bottom;
        _root.BeginAnimation(OpacityProperty, fade);
        slide.BeginAnimation(TranslateTransform.XProperty, across ? null : move);
        slide.BeginAnimation(TranslateTransform.YProperty, across ? move : null);
    }

    /// A target: the view's colour dot, name and tab count, or an Add glyph and "New view". Its hot layer is
    /// the same row on the view's colour (Accent for New view), faded in over the idle one.
    void AddTarget(string label, Workspace? ws)
    {
        // High contrast: Muted is GrayText, too faint on the targets' Control fill, so the count uses Fg.
        var idle = new Border { CornerRadius = new CornerRadius(8), Child = Row(label, ws, "Fg", SystemParameters.HighContrast ? "Fg" : "Muted") };
        idle.SetResourceReference(Border.BackgroundProperty, "Subtle");

        Border hot;
        if (SystemParameters.HighContrast)
        {
            // The system's highlight pair, as menus use.
            hot = new Border { Child = Row(label, ws, "MenuHoverFg", "MenuHoverMuted") };
            hot.SetResourceReference(Border.BackgroundProperty, "MenuHover");
        }
        else if (ws == null)
        {
            // Content on Accent: white on the light Accent, near-black on the pale dark one.
            hot = new Border { Child = Row(label, ws, "Content", "Content") };
            hot.SetResourceReference(Border.BackgroundProperty, "Accent");
        }
        else
        {
            // Every palette colour (ViewColours) is dark enough for white text.
            hot = new Border { Background = ViewBrush(ws.Colour), Child = Row(label, ws, Brushes.White, Brushes.White) };
        }
        hot.CornerRadius = new CornerRadius(8);
        hot.Opacity = 0;

        var box = new Border { MinWidth = 170, Child = new Grid { Children = { idle, hot } } };
        _panel.Children.Add(box);
        _targets.Add((box, hot, ws));
    }

    /// One target's content. fg and muted are each a token key or a brush.
    static DockPanel Row(string label, Workspace? ws, object fg, object muted)
    {
        static T Paint<T>(T t, object colour) where T : TextBlock
        {
            if (colour is string key) t.SetResourceReference(TextBlock.ForegroundProperty, key);
            else t.Foreground = (Brush)colour;
            return t;
        }
        var row = new DockPanel { Margin = new Thickness(14, 12, 14, 12) };
        if (ws != null)
        {
            var dot = new Ellipse { Width = 10, Height = 10, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = ViewBrush(ws.Colour) };
            // On the view's own colour the dot would vanish: ring it in the text colour.
            if (fg is Brush ring) { dot.Stroke = ring; dot.StrokeThickness = 1.5; }
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);
            var count = Paint(new TextBlock
            {
                Text = ws.TabCount.ToString(), FontSize = 12, FontFamily = Font,
                Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = ws.TabCount == 1 ? "1 tab" : $"{ws.TabCount} tabs",
            }, muted);
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
        }
        else
        {
            var add = Paint(new TextBlock { Text = "", FontSize = 12, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }, fg);
            add.SetResourceReference(TextBlock.FontFamilyProperty, "Glyphs");
            DockPanel.SetDock(add, Dock.Left);
            row.Children.Add(add);
        }
        row.Children.Add(Paint(new TextBlock
        {
            Text = label, FontSize = 13, FontFamily = Font,
            MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        }, fg));
        return row;
    }

    static Brush? ViewBrush(string? hex) =>
        hex != null && new BrushConverter().ConvertFromString(hex) is Brush b ? b : null;

    int HitTest(Native.POINT p)
    {
        for (var i = 0; i < _targets.Count; i++)
        {
            var b = _targets[i].Box;
            var tl = b.PointToScreen(new Point(0, 0));
            var br = b.PointToScreen(new Point(b.ActualWidth, b.ActualHeight));
            if (p.X >= tl.X && p.X < br.X && p.Y >= tl.Y && p.Y < br.Y) return i;
        }
        return -1;
    }

    public void UpdateHover(Native.POINT p)
    {
        var i = Refusal != null ? -1 : HitTest(p);
        if (i == _hover) return;
        if (_hover >= 0) Fade(_targets[_hover].Hot, 0);
        if (i >= 0) Fade(_targets[i].Hot, 1);
        _hover = i;
    }

    /// The hot layer to opacity `to`: the 120 ms hover fade while Ui.Animate, else at once.
    void Fade(Border hot, double to)
    {
        hot.BeginAnimation(OpacityProperty, Animate ? new DoubleAnimation(to, FadeTime) : null);
        if (!Animate) hot.Opacity = to;
    }

    /// Hit: the cursor is over a target (Target: its view, or null for New view). OnStrip: over the strip
    /// itself, a target or not (its header, the gaps between targets).
    public (bool Hit, bool OnStrip, Workspace? Target) Finish(Native.POINT p)
    {
        var i = HitTest(p);
        var on = i >= 0 || Over(p);
        _hover = -1;
        Hide();
        return (i >= 0, on, i < 0 ? null : _targets[i].Target);
    }

    bool Over(Native.POINT p)
    {
        if (!IsVisible || PresentationSource.FromVisual(_root) == null) return false;
        var tl = _root.PointToScreen(new Point(0, 0));
        var br = _root.PointToScreen(new Point(_root.ActualWidth, _root.ActualHeight));
        return p.X >= tl.X && p.X < br.X && p.Y >= tl.Y && p.Y < br.Y;
    }
}
