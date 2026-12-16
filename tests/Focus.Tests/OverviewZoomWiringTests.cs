using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Focus.Tests;

/// Pins how the overview's zoom is wired (fractal PR 9b), by reading the source with comments stripped and line endings
/// normalised: frames only move pictures already registered, nothing runs once closed, animations off is instant, and
/// the tiles read the tree each view is shown with.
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
    public void A_frame_only_moves_registered_pictures()
    {
        var code = Read("OverviewWindow.cs");
        var frame = Body(code, "void OnFrame(");
        // Only these calls, so no Draw, DrawSoon, Register or capture can slip in (review-257 L1).
        string[] allowed = ["if", "var", "StopZoom", "OverviewZoom.Step", "Screen", "ApplyCamera", "PlaceLive", "Close"];
        var calls = Regex.Matches(frame, @"([A-Za-z_][\w.]*)\s*\(").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Empty(calls.Except(allowed));
        Assert.DoesNotContain("Draw", frame);
        Assert.Contains("PlaceLive();", frame);
        Assert.DoesNotContain("Register", frame);
        Assert.DoesNotContain("Draw(", frame);
        Assert.DoesNotContain("Capture", frame);
        var place = Body(code, "void PlaceLive()");
        Assert.Contains("_thumbs.Place(", place);
        Assert.DoesNotContain("Register", place);
        Assert.DoesNotContain("Register", Body(code, "void Zoom("));
        Assert.DoesNotContain("Register", Body(code, "void StopZoom()"));
    }

    [Fact]
    public void Frames_are_hooked_only_while_a_zoom_runs_and_never_once_closed()
    {
        var code = Read("OverviewWindow.cs");
        Assert.Equal(1, Count(code, "CompositionTarget.Rendering +="));
        Assert.Equal(1, Count(code, "CompositionTarget.Rendering -="));
        Assert.Contains("if (!_zooming) CompositionTarget.Rendering += OnFrame;", Body(code, "void Zoom("));
        Assert.Contains("if (_zooming) CompositionTarget.Rendering -= OnFrame;", Body(code, "void StopZoom()"));
        Assert.StartsWith("if (_closed) { StopZoom(); return; }", Body(code, "void OnFrame(").Trim());
        var closed = Body(code, "protected override void OnClosed(");
        var stop = closed.IndexOf("StopZoom();", StringComparison.Ordinal);
        Assert.True(stop >= 0, "OnClosed must stop the zoom");
        Assert.True(stop < closed.IndexOf("_thumbs?.Dispose();", StringComparison.Ordinal));
        Assert.DoesNotContain("DispatcherTimer", code);
    }

    [Fact]
    public void Animations_off_lands_and_opens_at_once()
    {
        var code = Read("OverviewWindow.cs");
        var land = Body(code, "void Land(Workspace? view, Guid? pane)");
        Assert.Contains("if (!OverviewZoom.Animates(SystemParameters.ClientAreaAnimation, tile, Screen())) { Close(); return; }", land);
        Assert.True(land.IndexOf("Close();", StringComparison.Ordinal) < land.IndexOf("Zoom(", land.IndexOf("Close();", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.Contains("!OverviewZoom.Animates(SystemParameters.ClientAreaAnimation, tile, Screen())) return;", Body(code, "void ZoomOut()"));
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
    public void Keys_and_clicks_wait_while_a_landing_zooms()
    {
        var code = Read("OverviewWindow.cs");
        var press = Body(code, "bool Press(OvKey key, string? typed)");
        var guard = press.IndexOf("if (_landing) return true;", StringComparison.Ordinal);
        Assert.True(guard >= 0, "Press must wait during a landing");
        Assert.True(guard < press.IndexOf("OverviewKeys.Press(", StringComparison.Ordinal));
        var click = Body(code, "void Click(Point p)").Trim();
        Assert.StartsWith("if (_closed || _leaving || _landing) return;", click);
        Assert.StartsWith("if (_closed || _leaving || _landing) return;", Body(code, "void Land(Workspace? view, Guid? pane)").Trim());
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
