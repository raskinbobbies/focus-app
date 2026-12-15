using FocusApp;
using Xunit;

namespace Focus.Tests;

public class ThemeRuleTests
{
    [Theory]
    // Match Windows follows the Windows app theme.
    [InlineData(Appearance.MatchWindows, true, false, ThemeMode.Light)]
    [InlineData(Appearance.MatchWindows, false, false, ThemeMode.Dark)]
    // Light and Dark win over Windows, whichever way it is set.
    [InlineData(Appearance.Light, true, false, ThemeMode.Light)]
    [InlineData(Appearance.Light, false, false, ThemeMode.Light)]
    [InlineData(Appearance.Dark, true, false, ThemeMode.Dark)]
    [InlineData(Appearance.Dark, false, false, ThemeMode.Dark)]
    // High contrast wins over every setting.
    [InlineData(Appearance.MatchWindows, true, true, ThemeMode.HighContrast)]
    [InlineData(Appearance.MatchWindows, false, true, ThemeMode.HighContrast)]
    [InlineData(Appearance.Light, true, true, ThemeMode.HighContrast)]
    [InlineData(Appearance.Light, false, true, ThemeMode.HighContrast)]
    [InlineData(Appearance.Dark, true, true, ThemeMode.HighContrast)]
    [InlineData(Appearance.Dark, false, true, ThemeMode.HighContrast)]
    public void ModeFollowsHighContrastThenSettingThenWindows(Appearance setting, bool windowsLight, bool highContrast, ThemeMode want) =>
        Assert.Equal(want, ThemeRule.Mode(setting, windowsLight, highContrast));

    [Theory]
    [InlineData(true, ThemeMode.Light)]
    [InlineData(false, ThemeMode.Dark)]
    public void UnknownSettingMatchesWindows(bool windowsLight, ThemeMode want) =>
        Assert.Equal(want, ThemeRule.Mode((Appearance)42, windowsLight, false));

    [Theory]
    [InlineData(Appearance.MatchWindows, false, WebScheme.Auto)]
    [InlineData(Appearance.Light, false, WebScheme.Light)]
    [InlineData(Appearance.Dark, false, WebScheme.Dark)]
    [InlineData(Appearance.MatchWindows, true, WebScheme.Auto)]
    [InlineData(Appearance.Light, true, WebScheme.Auto)]
    [InlineData(Appearance.Dark, true, WebScheme.Auto)]
    public void WebPagesFollowTheSettingButNotInHighContrast(Appearance setting, bool highContrast, WebScheme want) =>
        Assert.Equal(want, ThemeRule.Web(setting, highContrast));

    [Theory]
    [InlineData("Dark", Appearance.Dark)]
    [InlineData("light", Appearance.Light)]
    [InlineData("MatchWindows", Appearance.MatchWindows)]
    [InlineData("Sepia", Appearance.MatchWindows)] // a later build's choice
    [InlineData("2", Appearance.MatchWindows)]     // a number, not a name
    [InlineData("", Appearance.MatchWindows)]
    [InlineData(null, Appearance.MatchWindows)]
    public void ParseFallsBackToMatchWindows(string? name, Appearance want) =>
        Assert.Equal(want, ThemeRule.Parse(name));
}
