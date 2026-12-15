using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Settings' file in the tests: only ever in a temp folder the test set, never the real settings.json. These
/// tests only give Focus.SettingsDir a value and ask for the path; no file is read or written.
public class SettingsPathTests
{
    const string Key = "Focus.SettingsDir";

    static string PathWith(object? dir)
    {
        var before = AppContext.GetData(Key);
        AppContext.SetData(Key, dir);
        try { return Settings.DefaultPath(); }
        finally { AppContext.SetData(Key, before); }
    }

    [Fact]
    public void ThrowsWithNoFolderSet()
    {
        Assert.Throws<InvalidOperationException>(() => PathWith(null));
        Assert.Throws<InvalidOperationException>(() => PathWith(""));
        Assert.Throws<InvalidOperationException>(() => PathWith(42));
    }

    [Fact]
    public void ThrowsForAFolderOutsideTheTempFolder()
    {
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        Assert.Throws<InvalidOperationException>(() => PathWith(Path.GetDirectoryName(temp)));
        Assert.Throws<InvalidOperationException>(() => PathWith(temp + "Other"));
        Assert.Throws<InvalidOperationException>(() => PathWith(Path.Combine(temp, "..", "Focus")));
    }

    [Fact]
    public void GivesSettingsJsonInTheTempFolderSet()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FocusTests-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(Path.Combine(Path.GetFullPath(dir), "settings.json"), PathWith(dir));
        Assert.False(Directory.Exists(dir)); // asking for the path makes nothing
    }
}
