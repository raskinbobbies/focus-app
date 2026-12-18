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
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/Book.xlsx", true)]
    [InlineData("ms-word:ofe|u|https://contoso.sharepoint.com/Report.docx", true)]
    [InlineData("ms-powerpoint:ofv|u|https://contoso.sharepoint.com/Deck.pptx", true)]
    [InlineData("MS-EXCEL:ofe|u|https://contoso.sharepoint.com/Book.xlsx", true)]
    [InlineData("ms-excel:", true)]
    [InlineData("ms-word:   ", true)]
    [InlineData(" ms-excel:ofe|u|https://contoso.sharepoint.com/Book.xlsx", true)]
    [InlineData(@"ms-excel:ofe|u|\\evil\share\book.xlsx", true)]
    [InlineData("ms-word:ofe|u|file:///C:/doc.docx", true)]
    [InlineData("ms-powerpoint:ofe|u|http://attacker.com/deck.pptx", true)]
    [InlineData("ms-excel:\"quoted\"", true)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData("ms-officecmd:open", false)]
    [InlineData("https://contoso.sharepoint.com/ms-excel:Book.xlsx", false)]
    [InlineData("ms-excel", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AnyOfficeProtocolSchemeIsRecognisedRegardlessOfPayload(string? url, bool expected) =>
        Assert.Equal(expected, SafeLinks.IsOfficeProtocolScheme(url));

    [Theory]
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/sites/Team/Shared%20Documents/Q4.xlsx", true)]
    [InlineData("ms-word:ofe|u|https://contoso.sharepoint.com/sites/Team/Report.docx", true)]
    [InlineData("ms-powerpoint:ofv|u|https://contoso.sharepoint.com/sites/Team/Deck.pptx", true)]
    [InlineData("ms-powerpoint:nft|u|https://contoso.sharepoint.com/sites/Team/Template.potx|s|https://contoso.sharepoint.com/sites/Team/", true)]
    [InlineData("ms-word:ofe|u|https://contoso.sharepoint.com/sites/Team/Bob's%20Report.docx", true)]
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/Book.xlsx|a|App", true)]
    [InlineData("MS-EXCEL:ofe|u|https://contoso.sharepoint.com/Book.xlsx", true)]
    [InlineData("ms-excel:https://contoso.sharepoint.com/Book.xlsx", true)]
    [InlineData("ms-excel:", false)]
    [InlineData("ms-excel:   ", false)]
    [InlineData(" ms-excel:ofe|u|https://contoso.sharepoint.com/Book.xlsx", false)]
    [InlineData("ms-excel:ofe|u|https://contoso.sharepoint.com/Book.xlsx ", false)]
    [InlineData("ms-excel: https://contoso.sharepoint.com/Book.xlsx", false)]
    [InlineData("ms-word:ofe|u| https://contoso.sharepoint.com/Report.docx", false)]
    [InlineData("ms-word:ofe|u|\"https://contoso.sharepoint.com/Report.docx\"", false)]
    [InlineData("ms-word:ofe|u|'https://contoso.sharepoint.com/Report.docx'", false)]
    [InlineData("ms-excel:\"https://contoso.sharepoint.com/Book.xlsx\"", false)]
    [InlineData(@"ms-excel:ofe|u|\\evil\share\book.xlsx", false)]
    [InlineData(@"ms-word:ofe|u| \\attacker\share\doc.docx", false)]
    [InlineData(@"ms-word:ofe|u| ""\\attacker\share\doc.docx""", false)]
    [InlineData(@"ms-word:ofe|u| '\\attacker\share\doc.docx'", false)]
    [InlineData("ms-excel:ofe|u|//evil/share/book.xlsx", false)]
    [InlineData("ms-excel://evil/share/book.xlsx", false)]
    [InlineData("ms-excel:ofe|u|file://evil/share/book.xlsx", false)]
    [InlineData("ms-word:ofe|u| file://evil/share/doc.docx", false)]
    [InlineData("ms-excel:ofe|u|file:///C:/book.xlsx", false)]
    [InlineData("ms-word:ofe|u| file:///C:/doc.docx", false)]
    [InlineData("ms-word:ofe|u|http://attacker.com/webdav/doc.docx", false)]
    [InlineData("ms-excel:http://attacker.com/webdav/book.xlsx", false)]
    [InlineData("ms-word:ofe|u|https://contoso.sharepoint.com/doc.docx|s|http://attacker.com/webdav/", false)]
    [InlineData(@"ms-word:ofe|u|https://contoso.sharepoint.com/doc.docx|s|\\attacker\share", false)]
    [InlineData(@"ms-word:ofe|u|https://contoso.sharepoint.com/doc.docx|p|C:\Users\me", false)]
    [InlineData(@"ms-word:ofe|u|https://contoso.sharepoint.com/doc.docx|x|\\attacker\share", false)]
    [InlineData("ms-word:ofe|u|https://contoso.sharepoint.com/doc.docx|x|file:///C:/doc.docx", false)]
    [InlineData("ms-word:ofe|a|App", false)]
    [InlineData("ms-word:ofe|u|", false)]
    [InlineData("ms-word:ofe|u|https://", false)]
    [InlineData(@"ms-word:ofe|u|https://\\evil\share\doc.docx", false)]
    [InlineData("ms-word:ofe|u|https://contoso.sharepoint.com/doc.docx|", false)]
    [InlineData("ms-excel:ofe", false)]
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
    [InlineData("https://officeapps.live.com/op/view.aspx", true)]
    [InlineData("https://excel.officeapps.live.com/x/_layouts/xlviewerinternal.aspx", true)]
    [InlineData("https://office.com/", true)]
    [InlineData("https://www.office.com/launch/excel", true)]
    [InlineData("https://microsoft365.com/", true)]
    [InlineData("https://www.microsoft365.com/launch/excel", true)]
    [InlineData("https://m365.microsoft365.com/docs", true)]
    [InlineData("https://evilsharepoint.com/Book.xlsx", false)]
    [InlineData("https://evilofficeapps.live.com/op/view.aspx", false)]
    [InlineData("https://eviloffice.com/launch/excel", false)]
    [InlineData("https://evilmicrosoft365.com/launch/excel", false)]
    [InlineData("https://office.com.evil.example/launch/excel", false)]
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
