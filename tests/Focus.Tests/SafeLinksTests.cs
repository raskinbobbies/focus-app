using FocusApp;
using Xunit;

namespace Focus.Tests;

public class SafeLinksTests
{
    [Theory]
    [InlineData("https://example.com/", true)]
    [InlineData("http://example.com/a?b=c", true)]
    [InlineData("HTTPS://EXAMPLE.COM", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("file:///C:/Windows/notepad.exe", false)]
    [InlineData("data:text/html,hi", false)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData("mailto:a@b.c", false)]
    [InlineData("about:blank", false)]
    [InlineData("example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyHttpAndHttpsAreWebUrls(string? url, bool expected) => Assert.Equal(expected, SafeLinks.IsWebUrl(url));

    [Theory]
    [InlineData("https://example.com/", true)]
    [InlineData("about:blank", true)]
    [InlineData("about:settings", false)]
    [InlineData("file:///C:/x.html", false)]
    [InlineData("javascript:void(0)", false)]
    public void RestoredWebTabsAreHttpOrBlank(string url, bool expected) => Assert.Equal(expected, SafeLinks.IsRestorableWebUrl(url));

    [Theory]
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/sites/Team/Shared%20Documents/Q4.xlsx", true)]
    [InlineData("ms-word:ofe|u|https://contoso.sharepoint.com/sites/Team/Report.docx", true)]
    [InlineData("ms-powerpoint:ofv|u|https://contoso.sharepoint.com/sites/Team/Deck.pptx", true)]
    [InlineData("MS-EXCEL:ofe|u|https://contoso.sharepoint.com/Book.xlsx", true)]
    [InlineData("ms-excel:https://contoso.sharepoint.com/Book.xlsx", true)]
    [InlineData("ms-excel:", false)]
    [InlineData("ms-excel:   ", false)]
    [InlineData(@"ms-excel:ofe|u|\\evil\share\book.xlsx", false)]
    [InlineData("ms-excel:ofe|u|//evil/share/book.xlsx", false)]
    [InlineData("ms-excel://evil/share/book.xlsx", false)]
    [InlineData("ms-excel:ofe|u|file://evil/share/book.xlsx", false)]
    [InlineData("ms-excel:ofe|u|file:///C:/book.xlsx", false)]
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/book.xlsx\r\n", false)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData("ms-officecmd:open", false)]
    [InlineData("https://contoso.sharepoint.com/Book.xlsx", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlySafeOfficeProtocolUrlsAreAllowed(string? url, bool expected) =>
        Assert.Equal(expected, SafeLinks.IsOfficeProtocolUrl(url));

    [Theory]
    [InlineData("https://contoso.sharepoint.com/sites/Team/Book.xlsx", true)]
    [InlineData("https://contoso-my.sharepoint.com/personal/me/Doc.docx", true)]
    [InlineData("https://contoso.sharepoint.us/sites/Team/Book.xlsx", true)]
    [InlineData("https://onedrive.live.com/edit.aspx", true)]
    [InlineData("https://evilsharepoint.com/Book.xlsx", false)]
    [InlineData("https://example.com/Book.xlsx", false)]
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/Book.xlsx", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SharePointUrlsAreRecognised(string? url, bool expected) =>
        Assert.Equal(expected, SafeLinks.IsSharePointUrl(url));

    [Theory]
    [InlineData(@"\\server\share\book.xlsx", true)]
    [InlineData(@"\\?\UNC\server\share\book.xlsx", true)]
    [InlineData("//server/share/book.xlsx", true)]
    [InlineData("file://server/share/book.xlsx", true)]
    [InlineData(@"\\?\C:\Users\me\book.xlsx", false)]
    [InlineData(@"\\.\C:\Users\me\book.xlsx", false)]
    [InlineData(@"\\?\unc\server\share", true)]
    [InlineData(@"\\.\UNC\server\share", true)]
    [InlineData(@"\\server\share", true)]
    [InlineData(@"\?\", false)]
    [InlineData(@"\\?\", true)]
    [InlineData(@"\\.\", true)]
    [InlineData(@"\\?\C:", false)]
    [InlineData(@"\\?\d:/docs/a.docx", false)]
    [InlineData(@"\\?\GLOBALROOT\Device\Mup\server\share\book.xlsx", true)]
    [InlineData(@"\\.\GLOBALROOT\Device\LanmanRedirector\server\share\book.xlsx", true)]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-0000-0000-000000000000}\book.xlsx", true)]
    [InlineData(@"\\?\CC\book.xlsx", true)]
    [InlineData(@"C:\Users\me\book.xlsx", false)]
    [InlineData("D:/docs/report.docx", false)]
    [InlineData("https://contoso.sharepoint.com/book.xlsx", false)]
    public void NetworkPathsAreUnc(string path, bool expected) => Assert.Equal(expected, SafeLinks.IsUncPath(path));
}

public class CountdownTests
{
    [Fact]
    public void RunsDownFromStart()
    {
        var c = new Countdown();
        c.Start(now: 1000, ms: 10_000);
        Assert.Equal(10_000, c.Left(1000));
        Assert.Equal(4_000, c.Left(7000));
        Assert.Equal(0, c.Left(20_000));
    }

    [Fact]
    public void PauseFreezesAndResumeKeepsTheRemainingTime()
    {
        var c = new Countdown();
        c.Start(0, 10_000);
        c.Pause(3_000);
        Assert.True(c.Paused);
        Assert.Equal(7_000, c.Left(60_000)); // frozen while paused
        Assert.Equal(7_000, c.Resume(60_000)); // not the full 10 s again
        Assert.False(c.Paused);
        Assert.Equal(5_000, c.Left(62_000));
    }

    [Fact]
    public void PausingTwiceKeepsTheFirstPause()
    {
        var c = new Countdown();
        c.Start(0, 10_000);
        c.Pause(2_000);
        c.Pause(9_000);
        Assert.Equal(8_000, c.Resume(9_000));
    }

    [Fact]
    public void ResumeWithoutPauseChangesNothing()
    {
        var c = new Countdown();
        c.Start(0, 10_000);
        Assert.Equal(6_000, c.Resume(4_000));
    }

    [Fact]
    public void StartingAgainClearsAPause()
    {
        var c = new Countdown();
        c.Start(0, 10_000);
        c.Pause(1_000);
        c.Start(5_000, 4_000);
        Assert.False(c.Paused);
        Assert.Equal(2_000, c.Left(7_000));
    }
}
