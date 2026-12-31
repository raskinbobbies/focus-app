using System.Xml.Linq;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// ViewWindow's top-left view switcher hosts inline compact [● Name] pills (ViewStripPanel),
/// a compact overflow/menu button (Pill), and an inline RenameBox that replaces ViewPillsBar while renaming.
public class ViewPillLayoutTests
{
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    static XElement Named(XElement root, string name) =>
        root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void InlineViewPills_AndCompactMenuButton_ShareViewPillsAreaWithRenameBox()
    {
        var doc = XDocument.Parse(Read("ViewWindow.xaml")).Root!;
        var area = Named(doc, "ViewPillsArea");
        var bar = Named(area, "ViewPillsBar");
        var strip = Named(bar, "ViewStripPanel");
        var pill = Named(bar, "Pill");
        var label = Named(pill, "PillLabel");
        var renameBox = Named(area, "RenameBox");

        Assert.Equal("168", (string?)area.Attribute("MinWidth"));
        Assert.Equal("Transparent", (string?)area.Attribute("Background"));
        Assert.Equal("Horizontal", (string?)bar.Attribute("Orientation"));
        Assert.Equal("Horizontal", (string?)strip.Attribute("Orientation"));
        Assert.Null(pill.Attribute("Width"));
        Assert.Equal("28", (string?)pill.Attribute("MinWidth"));
        Assert.Equal("168", (string?)renameBox.Attribute("Width"));
        Assert.Equal("168", (string?)renameBox.Attribute("MinWidth"));
        Assert.Equal("28", (string?)renameBox.Attribute("Height"));
        Assert.Equal("Left", (string?)renameBox.Attribute("HorizontalAlignment"));
        Assert.Equal("Collapsed", (string?)renameBox.Attribute("Visibility"));
        Assert.Equal("Collapsed", (string?)label.Attribute("Visibility"));

        var vw = Read("ViewWindow.xaml.cs");
        var beginRename = Body(vw, "void BeginRename(bool byKeyboard)");
        Assert.Contains("ViewPillsBar.Visibility = Visibility.Hidden;", beginRename);
        Assert.DoesNotContain("ViewPillsBar.Visibility = Visibility.Collapsed;", beginRename);
        var endRename = Body(vw, "void EndRename(bool commit)");
        Assert.Contains("RefreshViewStrip();", endRename);
        Assert.True(endRename.IndexOf("RefreshViewStrip();", StringComparison.Ordinal)
            < endRename.IndexOf("ViewPillsBar.Visibility = Visibility.Visible;", StringComparison.Ordinal));

        var chevron = pill.Descendants(P + "TextBlock").Single(t => (string?)t.Attribute("Text") == "\uE70D");
        Assert.Equal("10", (string?)chevron.Attribute("FontSize"));

        var allNames = doc.Descendants().Select(e => (string?)e.Attribute(X + "Name")).ToHashSet();
        Assert.DoesNotContain("ViewStripRow", allNames);
        Assert.DoesNotContain("PillDot", allNames);
        Assert.DoesNotContain("PillName", allNames);
        Assert.DoesNotContain("PillStepOut", allNames);

        // Ghost menu chevron at rest (Transparent bg/border, Padding 0); Tag="Badged" adds Subtle + Stroke + Padding.
        Assert.Equal("28", (string?)pill.Attribute("Height"));
        var pillBd = Named(pill, "Bd");
        Assert.Equal("Transparent", (string?)pillBd.Attribute("Background"));
        Assert.Equal("Transparent", (string?)pillBd.Attribute("BorderBrush"));
        Assert.Equal("0", (string?)pillBd.Attribute("Padding"));
        var badgedTrigger = pill.Descendants(P + "Trigger").Single(t => (string?)t.Attribute("Property") == "Tag" && (string?)t.Attribute("Value") == "Badged");
        Assert.Contains(badgedTrigger.Elements(P + "Setter"), s => (string?)s.Attribute("Property") == "Background" && (string?)s.Attribute("Value") == "{DynamicResource Subtle}");
        Assert.Contains(badgedTrigger.Elements(P + "Setter"), s => (string?)s.Attribute("Property") == "BorderBrush" && (string?)s.Attribute("Value") == "{DynamicResource Stroke}");
        Assert.Contains(badgedTrigger.Elements(P + "Setter"), s => (string?)s.Attribute("Property") == "Padding" && (string?)s.Attribute("Value") == "8,0,7,0");

        // All 6 top-bar icon buttons share IconBtn at 28x28 / 14px (no heavy RoundIconBtn in TopRow).
        var topRow = Named(doc, "TopRow");
        Assert.DoesNotContain(topRow.Descendants(), e => ((string?)e.Attribute("Style"))?.Contains("RoundIconBtn") == true);
        foreach (var btnName in new[] { "BackButton", "SearchButton", "AddButton", "LaunchpadButton", "PopButton", "OverviewButton" })
        {
            var btn = Named(topRow, btnName);
            Assert.Equal("{StaticResource IconBtn}", (string?)btn.Attribute("Style"));
            Assert.Equal("28", (string?)btn.Attribute("Width"));
            Assert.Equal("28", (string?)btn.Attribute("Height"));
            Assert.Equal("14", (string?)btn.Attribute("FontSize"));
        }

        // Hairline 1x16 Stroke dividers separate Views|Nav, Nav|Tabs (inside left StackPanel) and ChromeCluster|Caption.
        static bool IsHairline(XElement e) => e.Name == P + "Border"
            && (string?)e.Attribute("Width") == "1" && (string?)e.Attribute("Height") == "16"
            && (string?)e.Attribute("Background") == "{DynamicResource Stroke}";
        var leftCluster = area.Parent!;
        var leftChildren = leftCluster.Elements().ToList();
        Assert.True(IsHairline(leftChildren[leftChildren.IndexOf(area) + 1]));
        Assert.True(IsHairline(leftChildren[^1]));
        var chromeCluster = Named(topRow, "ChromeCluster");
        Assert.True(IsHairline(chromeCluster.Elements().Last()));
    }
}
