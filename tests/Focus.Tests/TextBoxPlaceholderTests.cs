using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace Focus.Tests;

/// <summary>
/// Placeholders come from the shared TextBox templates (<c>local:Placeholder.Text</c> in <c>Theme/Controls.xaml</c>),
/// never from a TextBlock laid over a TextBox by hand: hand-placed overlays drifted off the caret (same fix as Task
/// PR #222). <c>PART_ContentHost</c> takes no Margin because WPF TextBox forwards Padding to it directly.
/// </summary>
public class TextBoxPlaceholderTests
{
    static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XNamespace Local = "clr-namespace:FocusApp";

    static string SrcDir([CallerFilePath] string me = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus"));

    static XElement TextBoxTemplate(string styleKey)
    {
        var doc = XDocument.Load(Path.Combine(SrcDir(), "Theme", "Controls.xaml"));
        var style = doc.Root!.Elements(P + "Style")
            .Single(s => (string?)s.Attribute("TargetType") == "TextBox" && (string?)s.Attribute(X + "Key") == styleKey);
        return style.Descendants(P + "ControlTemplate").Single();
    }

    static XElement Named(XElement root, string name) =>
        root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    [Theory]
    [InlineData("BareField")]
    [InlineData("Field")]
    public void TextBox_template_aligns_placeholder_with_content_host(string styleKey)
    {
        var template = TextBoxTemplate(styleKey);
        var host = Named(template, "PART_ContentHost");
        var hint = Named(template, "Placeholder");

        // TextBox forwards its Padding to PART_ContentHost (a ScrollViewer): a Margin here would double it.
        Assert.Null(host.Attribute("Margin"));
        Assert.Equal("{TemplateBinding Padding}", (string?)hint.Attribute("Margin"));
        Assert.Equal("2,0", (string?)hint.Attribute("Padding"));
        Assert.Same(host.Parent, hint.Parent);

        // Alignment and typography mirror the TextBox so caret and placeholder sit at the exact same pixel.
        Assert.Null(host.Attribute("VerticalAlignment"));
        Assert.Equal("{TemplateBinding HorizontalContentAlignment}", (string?)hint.Attribute("HorizontalAlignment"));
        Assert.Equal("{TemplateBinding VerticalContentAlignment}", (string?)hint.Attribute("VerticalAlignment"));
        Assert.Equal("{DynamicResource Muted}", (string?)hint.Attribute("Foreground"));
        Assert.Contains("local:Placeholder.Text", (string?)hint.Attribute("Text") ?? "");
        Assert.Equal("False", (string?)hint.Attribute("IsHitTestVisible"));
        Assert.Equal("Collapsed", (string?)hint.Attribute("Visibility"));
        foreach (var font in new[] { "FontFamily", "FontSize", "FontWeight", "FontStyle", "FontStretch" })
            Assert.Equal($"{{TemplateBinding {font}}}", (string?)hint.Attribute(font));

        // Triggers: show placeholder when Text is empty, center PART_ContentHost when VerticalContentAlignment is Center.
        var triggers = template.Descendants(P + "Trigger").ToList();
        Assert.Contains(triggers, t =>
            (string?)t.Attribute("Property") == "Text" && (string?)t.Attribute("Value") == "" &&
            t.Elements(P + "Setter").Any(s =>
                (string?)s.Attribute("TargetName") == "Placeholder" &&
                (string?)s.Attribute("Property") == "Visibility" &&
                (string?)s.Attribute("Value") == "Visible"));
        Assert.Contains(triggers, t =>
            (string?)t.Attribute("Property") == "VerticalContentAlignment" && (string?)t.Attribute("Value") == "Center" &&
            t.Elements(P + "Setter").Any(s =>
                (string?)s.Attribute("TargetName") == "PART_ContentHost" &&
                (string?)s.Attribute("Property") == "VerticalAlignment" &&
                (string?)s.Attribute("Value") == "Center"));
    }

    [Fact]
    public void No_xaml_overlays_a_placeholder_TextBlock_over_a_TextBox()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(SrcDir(), "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            var doc = XDocument.Load(file);
            foreach (var panel in doc.Descendants(P + "Grid"))
            {
                var children = panel.Elements().ToList();
                if (!children.Any(c => c.Name == P + "TextBox")) continue;
                foreach (var tb in children.Where(c => c.Name == P + "TextBlock" && (string?)c.Attribute("IsHitTestVisible") == "False"))
                {
                    // Skip icon glyphs (e.g. search magnifying glass) and QuickSwitcher's TypeHint (shown only while Filter is hidden).
                    if ((string?)tb.Attribute("FontFamily") == "{StaticResource Glyphs}") continue;
                    if ((string?)tb.Attribute(X + "Name") == "TypeHint") continue;
                    offenders.Add($"{Path.GetRelativePath(SrcDir(), file)}: {(string?)tb.Attribute(X + "Name") ?? (string?)tb.Attribute("Text")}");
                }
            }
        }
        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("SettingsWindow.xaml", "SearchBox", "Search settings")]
    [InlineData("SettingsWindow.xaml", "AppName", "App name, e.g. notepad.exe")]
    [InlineData("SettingsWindow.xaml", "HandsOffName", "Exe name, e.g. MapleStory.exe")]
    [InlineData("QuickSwitcher.xaml", "Filter", "Switch to a view or tab, or type a new name")]
    [InlineData("Tasks/TaskNoteWindow.xaml", "NoteBox", "Next step…")]
    public void Input_boxes_use_the_attached_Placeholder_property(string relativePath, string boxName, string expectedText)
    {
        var doc = XDocument.Load(Path.Combine(SrcDir(), relativePath));
        var box = doc.Descendants(P + "TextBox").Single(b => (string?)b.Attribute(X + "Name") == boxName);
        Assert.Equal(expectedText, (string?)box.Attribute(Local + "Placeholder.Text"));
    }

    [Fact]
    public void Placeholder_helper_sets_AutomationProperties_HelpText_without_clobbering_existing_help()
    {
        var code = SourceText.Read(Path.Combine("Theme", "Placeholder.cs"));
        Assert.Contains("DependencyProperty.RegisterAttached", code);
        Assert.Contains("AutomationProperties.GetHelpText(box)", code);
        Assert.Contains("AutomationProperties.SetHelpText(box,", code);
    }
}
