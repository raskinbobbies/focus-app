using FocusApp;
using Xunit;

namespace Focus.Tests;

/// The quick switcher's settings rows (SettingsIndex.Best), and the split view's taskbar preview gate (read from the source).
public class SwitcherSettingsTests
{
    static List<string> Ids(string q) => SettingsIndex.Best(q).Select(h => h.Entry.Id).ToList();
    static string Title(SettingHit h) => h.Entry.Title;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a")]
    [InlineData(" s ")]
    [InlineData("zzzqx")]
    public void Nothing_for_a_blank_one_character_or_unknown_query(string? q) => Assert.Empty(SettingsIndex.Best(q));

    [Theory]
    [InlineData("dark", "Looks")]
    [InlineData("hands off", "HandsOffRows")]
    [InlineData("start with", "Startup")]
    public void The_meant_setting_comes_first(string q, string id) => Assert.Equal(id, Ids(q)[0]);

    [Fact]
    public void Every_settings_title_finds_it_first()
    {
        foreach (var e in SettingsIndex.All) Assert.Equal(e.Title, Title(SettingsIndex.Best(e.Title)[0]));
    }

    [Fact]
    public void Title_matches_come_before_the_others_and_at_most_five_show()
    {
        Assert.True(SettingsIndex.Search("view").Count > SettingsIndex.SwitcherRows);
        var hits = SettingsIndex.Best("view");
        Assert.Equal(SettingsIndex.SwitcherRows, hits.Count);
        var inTitle = hits.Select(h => h.Entry.Title.Contains("view", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(inTitle.OrderByDescending(x => x), inTitle);
    }

    [Fact]
    public void Each_panes_window_is_captured_and_drawn_only_after_the_gate()
    {
        var src = SourceText.Read("ViewWindow.Thumbnail.cs");
        var capture = SourceText.Body(src, "async Task CaptureShown(");
        Assert.True(capture.IndexOf("case WindowTab win when Capturable(win):", StringComparison.Ordinal) is var gate && gate >= 0
            && gate < capture.IndexOf("IconicBitmaps.CaptureAsync(", StringComparison.Ordinal));
        var compose = SourceText.Body(src, "BitmapSource? Compose(");
        Assert.Contains("var noPicture = tab is WindowTab win ? NoPicture(win) : null;", compose);
        Assert.Contains("if (noPicture == null && _frames.TryGetValue(tab, out var f))", compose);
    }
}
