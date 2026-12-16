using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace Focus.Tests;

/// Empty state refresh: cobalt two-pane Focus mark at 48 px and a "Create new view" button when no views exist.
public class EmptyStateTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XName Auto = XName.Get("AutomationProperties.Name");

    static string RawXaml(string file, [CallerFilePath] string me = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", file));

    static XElement Xaml(string file, [CallerFilePath] string me = "") =>
        XDocument.Parse(RawXaml(file, me)).Root!;

    static XElement Named(XElement root, string name) =>
        root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void Empty_state_uses_new_cobalt_two_pane_mark_without_old_icon_colours()
    {
        var raw = RawXaml("ViewWindow.xaml");
        Assert.DoesNotContain("#FFC53D", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("#4F8BFF", raw, StringComparison.OrdinalIgnoreCase);

        var hint = Named(Xaml("ViewWindow.xaml"), "EmptyHint");
        var icon = hint.Element(P + "Viewbox");
        Assert.NotNull(icon);
        Assert.Equal("48", (string?)icon.Attribute("Width"));
        Assert.Equal("48", (string?)icon.Attribute("Height"));

        var fills = icon.Descendants(P + "Rectangle").Select(r => (string?)r.Attribute("Fill")).ToList();
        Assert.Contains("#2563EB", fills);
        Assert.Contains("#FFFFFF", fills);
        Assert.Contains("#87A9F4", fills);
    }

    [Fact]
    public void No_views_empty_state_has_Create_new_view_button_wired_to_NewView()
    {
        var panel = Named(Xaml("ViewWindow.xaml"), "NoViewsButtons");
        Assert.Equal("Collapsed", (string?)panel.Attribute("Visibility"));

        var button = Assert.Single(panel.Descendants(P + "Button"));
        Assert.Equal("Create new view", (string?)button.Attribute(Auto));
        Assert.Contains(button.Descendants(P + "TextBlock"), t => (string?)t.Attribute("Text") == "Create new view");
        Assert.Contains(button.Descendants(P + "TextBlock"), t => (string?)t.Attribute("Text") == "\uE710");

        var handler = (string?)button.Attribute("Click");
        Assert.False(string.IsNullOrWhiteSpace(handler));

        var code = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains($"void {handler}(object sender, RoutedEventArgs e) => _views.NewView();", code);
    }

    [Fact]
    public void UpdateEmpty_toggles_NoViewsButtons_and_EmptyButtons_for_null_workspace()
    {
        var body = SourceText.Body(SourceText.Read("ViewWindow.xaml.cs"), "void UpdateEmpty()");
        Assert.Contains("_ws == null", body);
        Assert.Contains("\"No views yet\"", body);
        Assert.Contains("\"This view is empty\"", body);
        Assert.Contains("NoViewsButtons.Visibility =", body);
        Assert.Contains("EmptyButtons.Visibility =", body);
    }
}
