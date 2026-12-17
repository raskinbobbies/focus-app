using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Pins how the overview is wired: no frame-by-frame DWM thumbnail zoom (no flicker), immediate exit on Esc /
/// close button / empty space / ToggleOverview, no empty-size or redundant Draw(), and tiles read ShownRules.LayoutOf.
public class OverviewZoomWiringTests
{
    static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");

    static string Read(string file)
    {
        var code = File.ReadAllText(Path.Combine(Src(), file)).ReplaceLineEndings("\n");
        code = Regex.Replace(code, @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Replace(code, @"(?m)^\s*//.*$|\s//.*$", "");
    }

    static string Body(string code, string start)
    {
        int at = code.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at >= 0, "not found: " + start);
        int open = code.IndexOf('{', at), depth = 0;
        for (int i = open; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return code[(open + 1)..i];
        }
        throw new InvalidOperationException("unbalanced: " + start);
    }

    static int Count(string code, string s) => code.Split(s).Length - 1;

    [Fact]
    public void No_frame_by_frame_dwm_zoom_loop_and_places_at_identity()
    {
        var code = Read("OverviewWindow.cs");
        Assert.DoesNotContain("CompositionTarget.Rendering", code);
        Assert.DoesNotContain("ZoomOut", code);
        Assert.DoesNotContain("OnFrame", code);
        Assert.DoesNotContain("DispatcherTimer", code);
        Assert.DoesNotContain("_landing", code);
        var place = Body(code, "void PlaceLive()");
        Assert.Contains("OvCamera.Identity.Map(", place);
        Assert.Contains("_thumbs.Place(", place);
        Assert.DoesNotContain("Register", place);
    }

    [Fact]
    public void Immediate_exit_on_Esc_close_button_empty_space_and_toggle()
    {
        var code = Read("OverviewWindow.cs");
        Assert.Contains("PreviewKeyDown +=", code);
        Assert.DoesNotContain("\n        KeyDown +=", code);
        Assert.Contains("ToolTip = \"Close overview (Esc)\"", code);
        Assert.Contains("AutomationProperties.SetName(closeBtn, \"Close overview\");", code);
        Assert.Contains("closeBtn.Click += (_, e) => { e.Handled = true; Close(); };", code);
        Assert.Contains("SourceInitialized += (_, _) => { CoverHost(); BringToForeground(); };", code);
        Assert.Contains("Loaded += (_, _) => { BringToForeground(); Draw(); };", code);

        var fg = Body(code, "void BringToForeground()");
        Assert.Contains("Native.SetForegroundWindow(hwnd);", fg);
        Assert.Contains("Activate();", fg);
        Assert.Contains("Focus();", fg);

        var press = Body(code, "bool Press(OvKey key, string? typed)");
        Assert.Contains("if (act == OvAct.Close) { Close(); return true; }", press);
        Assert.DoesNotContain("_landing", press);

        var click = Body(code, "void Click(Point p)");
        Assert.Contains("else Close();", click);
        Assert.DoesNotContain("_landing", click);

        var land = Body(code, "void Land(Workspace? view, Guid? pane)");
        Assert.Contains("Close();", land);
        Assert.DoesNotContain("Zoom(", land);

        var toggle = Body(Read("ViewManager.Overview.cs"), "public void ToggleOverview(string how)");
        Assert.StartsWith("if (OverviewWindow.Current is { } open)", toggle.Trim());
        Assert.Contains("if (!open.Leaving) open.Close();", toggle);
    }

    [Fact]
    public void Draw_skips_empty_size_and_unchanged_state_before_disposing_thumbs()
    {
        var draw = Body(Read("OverviewWindow.cs"), "void Draw()");
        int sizeGuard = draw.IndexOf("if (!(w > 0 && h > 0)) return;", StringComparison.Ordinal);
        int dedupGuard = draw.IndexOf("if (!OverviewKeys.ShouldDraw(_lastDraw, w, h, dpi.DpiScaleX, dpi.DpiScaleY, _filter, _stateVersion, out var key)) return;", StringComparison.Ordinal);
        int dispose = draw.IndexOf("_thumbs?.Dispose();", StringComparison.Ordinal);
        Assert.True(sizeGuard > 0 && dedupGuard > sizeGuard && dispose > dedupGuard,
            "Draw must guard empty size and unchanged state before disposing OverviewThumbs");
    }

    [Fact]
    public void ShouldDraw_rejects_empty_or_non_finite_size_and_duplicate_inputs()
    {
        Assert.False(OverviewKeys.ShouldDraw(null, 0, 800, 1, 1, "", 0, out _));
        Assert.False(OverviewKeys.ShouldDraw(null, 1200, 0, 1, 1, "", 0, out _));
        Assert.False(OverviewKeys.ShouldDraw(null, -10, 800, 1, 1, "", 0, out _));
        Assert.False(OverviewKeys.ShouldDraw(null, double.NaN, 800, 1, 1, "", 0, out _));
        Assert.False(OverviewKeys.ShouldDraw(null, 1200, double.PositiveInfinity, 1, 1, "", 0, out _));

        Assert.True(OverviewKeys.ShouldDraw(null, 1200, 800, 1, 1, "", 0, out var first));
        Assert.False(OverviewKeys.ShouldDraw(first, 1200, 800, 1, 1, "", 0, out _));
        Assert.True(OverviewKeys.ShouldDraw(first, 1280, 800, 1, 1, "", 0, out _));
        Assert.True(OverviewKeys.ShouldDraw(first, 1200, 900, 1, 1, "", 0, out _));
        Assert.True(OverviewKeys.ShouldDraw(first, 1200, 800, 1.25, 1.25, "", 0, out _));
        Assert.True(OverviewKeys.ShouldDraw(first, 1200, 800, 1, 1, "work", 0, out _));
        Assert.True(OverviewKeys.ShouldDraw(first, 1200, 800, 1, 1, "", 1, out _));
    }

    [Fact]
    public void The_switch_happens_once_closed_with_the_pane_picked()
    {
        var code = Read("OverviewWindow.cs");
        Assert.Contains("if (view != null) _landed = () => _pick(view, pane);", Body(code, "void Land(Workspace? view, Guid? pane)"));
        var closed = Body(code, "protected override void OnClosed(");
        Assert.True(closed.IndexOf("base.OnClosed(e);", StringComparison.Ordinal) < closed.IndexOf("landed?.Invoke();", StringComparison.Ordinal));
        Assert.Contains("Land(view, OverviewZoom.LandPane(land!.Value, ShownRules.LayoutOf(view)));", Body(code, "void Click(Point p)"));
        Assert.Contains("w.LandOnPane(p);", Read("ViewManager.Overview.cs"));
        Assert.Contains("if (SplitTree.Contains(ShownLayout(), pane)) FocusPane(pane);", Read("ViewWindow.PaneStrips.cs"));
    }

    [Fact]
    public void A_switch_to_another_app_during_a_landing_drops_the_view_switch()
    {
        var code = Read("OverviewWindow.cs");
        var at = code.IndexOf("Deactivated +=", StringComparison.Ordinal);
        Assert.True(at >= 0);
        Assert.Equal(1, Count(code, "Deactivated +="));
        var handler = code[at..code.IndexOf('\n', at)];
        Assert.Contains("{ if (!_closed && !_leaving && !_closingView) { _landed = null; Close(); } }", handler);
        // _landed is set only by a landing and cleared only on a deactivate and once it has run.
        Assert.Equal(1, Count(code, "_landed = () =>"));
        Assert.Equal(2, Count(code, "_landed = null;"));
    }

    [Fact]
    public void Tiles_read_the_tree_each_view_is_shown_with()
    {
        var draw = Body(Read("OverviewWindow.cs"), "void DrawView(");
        Assert.Contains("var shown = ShownRules.LayoutOf(view);", draw);
        Assert.Contains("SplitTree.Layout(shown,", draw);
        Assert.Contains("OverviewZoom.PaneTab(shown, view.FocusedPane, view.ActiveTab, view.PaneShown, view.Tabs,", draw);
        Assert.DoesNotContain("view.Layout", draw);
    }
}
