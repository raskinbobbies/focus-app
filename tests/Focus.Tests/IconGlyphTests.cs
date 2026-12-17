using System.Text.RegularExpressions;
using Xunit;

namespace Focus.Tests;

/// Controls batch D (owner, 2026-12-04; updated 2026-12-18): E8A7 (Pop out) means popped out and nothing else.
/// An app with no icon shows Multitask (E737), and giving a window back is Go (E8AD, diagonal up-right arrow), not Unpin.
public class IconGlyphTests
{
    static string Xaml(string file) =>
        Regex.Replace(File.ReadAllText(Path.Combine(Path.GetDirectoryName(Me())!, "..", "..", "src", "Focus", file)).Replace("\r\n", "\n"),
            "<!--.*?-->", "", RegexOptions.Singleline);

    static string Me([System.Runtime.CompilerServices.CallerFilePath] string me = "") => me;

    [Fact]
    public void AppFallbackIsNotThePopOutGlyph()
    {
        var models = SourceText.Read("Models.cs");
        Assert.Contains("FallbackGlyph => IsEmail ? \"\\uE715\" : \"\\uE737\";", models);
        Assert.DoesNotContain("uE8A7", models, StringComparison.OrdinalIgnoreCase);
        var closed = SourceText.Read("ClosedTab.cs");
        Assert.Contains("IsApp ? \"\\uE737\"", closed);
        Assert.DoesNotContain("uE8A7", closed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\uE8A7", closed);
    }

    [Fact]
    public void PopOutGlyphOnlyMarksAPoppedOutTabAndTheViewButton()
    {
        foreach (var f in new[] { "App.xaml", "TabBar.xaml" })
        {
            var x = Xaml(f);
            Assert.Matches(@"x:Name=""Popped""\s+Text=""&#xE8A7;""", x);
            Assert.Single(Regex.Matches(x, "&#xE8A7;"));
        }
        Assert.Contains("PopButton.Content = shared ? \"\" : \"\";", SourceText.Read("ViewWindow.xaml.cs"));
    }

    [Fact]
    public void GiveBackUsesDiagonalUpRightArrow()
    {
        var app = Xaml("App.xaml");
        Assert.Matches(@"x:Name=""GiveBack""[^>]*Content=""&#xE8AD;""", app);
        Assert.DoesNotContain("E77A", app, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CloseBtnAndTaskAskUseFluentGlyphs()
    {
        var app = Xaml("App.xaml");
        Assert.Matches(@"x:Key=""CloseBtn""[^>]*>[\s\S]*?Content""\s+Value=""&#xE8BB;""", app);
        var ask = Xaml(@"Tasks\TaskAskWindow.xaml");
        Assert.Contains("&#xE70D;", ask);
        Assert.DoesNotContain("▾", ask);
    }

    [Fact]
    public void ChromePopOutButtonSaysItPopsOutTheView()
    {
        var vw = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("\"Pop out this view: give it its own window\"", vw);
        Assert.Contains("shared ? \"Pop out this view\" : \"Pop back in this view\"", vw);
    }
}
