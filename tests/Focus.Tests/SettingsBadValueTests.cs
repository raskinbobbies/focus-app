using FocusApp;
using Xunit;

namespace Focus.Tests;

/// One wrong-typed value in settings.json is left out; everything else in it is still read.
public class SettingsBadValueTests
{
    [Theory]
    [InlineData("\"SaveBackgroundPower\": \"yes\"")]
    [InlineData("\"SaveBackgroundPower\": null")]
    [InlineData("\"SaveBackgroundPower\": { \"a\": 1 }")]
    public void OneBadValueKeepsTheListsAndTheOtherSettings(string bad)
    {
        var s = Settings.Parse($$"""
            { {{bad}}, "NewWindowsJoin": false, "HandsOffApps": ["game.exe"], "HandsOffDefaults": 1, "IgnoredApps": ["notepad"] }
            """);
        Assert.Equal(new[] { "game.exe" }, s.HandsOffApps.ToArray());
        Assert.Single(s.IgnoredApps);
        Assert.False(s.NewWindowsJoin);
        Assert.True(s.SaveBackgroundPower); // the default
    }

    [Fact]
    public void SeveralBadValuesAreAllLeftOut()
    {
        var s = Settings.Parse("""
            { "SaveBackgroundPower": 3, "NewWindowsJoin": "no", "SplitPanes": false, "HandsOffApps": ["game.exe"], "HandsOffDefaults": 1 }
            """);
        Assert.Equal(new[] { "game.exe" }, s.HandsOffApps.ToArray());
        Assert.False(s.SplitPanes);
        Assert.True(s.NewWindowsJoin);
    }

    [Fact]
    public void NotJsonStillThrows() => Assert.ThrowsAny<System.Text.Json.JsonException>(() => Settings.Parse("{ nope"));
}
