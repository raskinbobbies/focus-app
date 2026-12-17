using System.Xml.Linq;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// The view switcher pill in ViewWindow.xaml keeps a fixed width so scrolling the mouse wheel
/// over it never shifts it out from under the pointer or jitters the tab strip beside it.
public class ViewPillLayoutTests
{
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    static XElement Named(XElement root, string name) =>
        root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void ViewPill_HasFixedWidth_AndEllipsizedThreeColumnLayout()
    {
        var doc = XDocument.Parse(Read("ViewWindow.xaml")).Root!;
        var pill = Named(doc, "Pill");
        var renameBox = Named(doc, "RenameBox");

        Assert.Equal("168", (string?)pill.Attribute("Width"));
        Assert.Equal("Stretch", (string?)pill.Attribute("HorizontalContentAlignment"));
        Assert.Equal("168", (string?)renameBox.Attribute("Width"));
        Assert.Equal("168", (string?)renameBox.Attribute("MinWidth"));

        var presenter = pill.Descendants(P + "ContentPresenter").Single();
        Assert.Equal("Stretch", (string?)presenter.Attribute("HorizontalAlignment"));

        var grid = pill.Element(P + "Grid");
        Assert.NotNull(grid);
        var widths = grid!.Element(P + "Grid.ColumnDefinitions")!
            .Elements(P + "ColumnDefinition")
            .Select(c => (string?)c.Attribute("Width") ?? "")
            .ToArray();
        Assert.Equal(["Auto", "*", "Auto"], widths);

        var dot = Named(grid, "PillDot");
        var name = Named(grid, "PillName");
        var stepOut = Named(grid, "PillStepOut");
        var chevron = grid.Elements(P + "TextBlock").Single(t => (string?)t.Attribute("Text") == "\uE70D");

        Assert.Equal("0", (string?)dot.Attribute("Grid.Column"));
        Assert.Equal("1", (string?)name.Attribute("Grid.Column"));
        Assert.Equal("CharacterEllipsis", (string?)name.Attribute("TextTrimming"));
        Assert.Equal("1", (string?)stepOut.Attribute("Grid.Column"));
        Assert.Equal("CharacterEllipsis", (string?)stepOut.Attribute("TextTrimming"));
        Assert.Equal("2", (string?)chevron.Attribute("Grid.Column"));
    }
}
