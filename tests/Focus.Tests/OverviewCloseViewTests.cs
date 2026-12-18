using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Close-view button on each tile in the All Views overview (OverviewWindow).
public class OverviewCloseViewTests
{
    static string Src([CallerFilePath] string me = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus"));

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

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(5, true)]
    public void CanCloseView_allows_closing_whenever_at_least_one_view_exists(int totalViews, bool expected) =>
        Assert.Equal(expected, OverviewKeys.CanCloseView(totalViews));

    [Fact]
    public void ToggleOverview_wires_CloseViewNow_into_OverviewWindow()
    {
        var open = Body(Read("ViewManager.Overview.cs"), "public void ToggleOverview(string how)");
        var call = open[open.IndexOf("OverviewWindow.Open(", StringComparison.Ordinal)..];
        Assert.Contains("CloseViewNow);", call);
    }

    [Fact]
    public void DrawView_places_close_button_in_labelRect_outside_thumbnail_tile()
    {
        var code = Read("OverviewWindow.cs");
        var draw = Body(code, "void DrawView(");
        Assert.Contains("var labelRect = new OvRect(tile.X, tile.Y - LabelH, tile.W, LabelH);", draw);
        Assert.Contains("Put(Header(view), labelRect);", draw);

        var header = Body(code, "FrameworkElement Header(Workspace view)");
        Assert.Contains("if (_close == null || _all.Count < 1) return name;", header);
        Assert.Contains("ToolTip = \"Close view\"", header);
        Assert.Contains("Focusable = false", header);
        Assert.Contains("close.SetResourceReference(StyleProperty, \"TabCloseBtn\");", header);
        Assert.Contains("AutomationProperties.SetName(close, $\"Close {view.Name}\");", header);
        Assert.Contains("close.MouseLeftButtonUp += (_, e) => e.Handled = true;", header);
        Assert.Contains("close.Click += (_, e) => { e.Handled = true; CloseView(view); };", header);
        Assert.DoesNotContain("Land(", header);
    }

    [Fact]
    public void Closing_view_never_triggers_Land_and_suppresses_Deactivated_synchronously()
    {
        var code = Read("OverviewWindow.cs");
        Assert.Contains("MouseLeftButtonUp += (_, e) => { if (!FromCloseButton(e.OriginalSource)) Click(e.GetPosition(_stage)); };", code);
        Assert.Contains("Deactivated += (_, _) => { if (!_closed && !_leaving && !_closingView) { _landed = null; Close(); } };", code);

        var closeView = Body(code, "void CloseView(Workspace view)");
        Assert.StartsWith("if (_closed || _leaving || _close == null || _all.Count < 1) return;", closeView.Trim());
        Assert.Contains("_closingView = true;", closeView);
        Assert.Contains("try { _close(view); }", closeView);
        Assert.Contains("finally { _closingView = false; }", closeView);
        Assert.Contains("if (!_closed && !_leaving && _all.Count == 0) { Close(); return; }", closeView);
        Assert.Contains("if (!_closed && !_leaving && _host.IsVisible && !IsActive) Activate();", closeView);
        Assert.DoesNotContain("Land(", closeView);

        var onViews = Body(code, "void OnViews(");
        Assert.Contains("if (_all.Count == 0 && !_leaving) { Close(); return; }", onViews);
    }
}
