using System.Text.Json.Serialization;

namespace FocusApp;

/// What kind of target a Launchpad tile opens.
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LaunchpadAppKind
{
    Exe,
    Lnk,
    Folder,
    DefaultBrowser
}

/// One pinned tile on the Empty-View Launchpad.
public sealed record LaunchpadApp(
    string Id,
    string Name,
    string Target,
    LaunchpadAppKind Kind = LaunchpadAppKind.Exe,
    string[]? ExpectedProcesses = null);

/// One bookmark or folder read from the default Chromium browser's Bookmarks Bar.
public sealed record BookmarkNode(
    string Title,
    string? Url,
    IReadOnlyList<BookmarkNode>? Children = null)
{
    public bool IsFolder => Children != null;
}

/// Result of reading the default browser's Bookmarks Bar.
public sealed record BrowserBookmarksResult(
    string? BrowserName,
    string? ProgId,
    string? BookmarksPath,
    IReadOnlyList<BookmarkNode> Items,
    bool Supported,
    string? Error = null);

/// Where a Chromium-family browser stores its User Data / Bookmarks file.
public sealed record ChromiumBrowserSpec(
    string BrowserName,
    string RelativeDataPath,
    bool UseLocalAppData,
    bool FlatProfile);

/// Metadata read from a Windows `.lnk` shortcut without interactive resolution or network probing.
public sealed record ShellLinkInfo(
    string TargetPath,
    string Arguments,
    string WorkingDirectory,
    string IconLocation);
