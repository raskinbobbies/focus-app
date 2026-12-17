namespace FocusApp;

/// Which links and paths Focus will act on (pure, unit-tested; no WPF).
public static class SafeLinks
{
    /// An http or https address: the only kind a web page may open in a new web tab, and the only kind a
    /// saved web tab comes back with (besides a blank page). javascript:, file:, data: and custom protocols are refused.
    public static bool IsWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    /// A safe Microsoft Office protocol URI (ms-excel:, ms-word:, ms-powerpoint:) that a built-in web tab
    /// may hand to the shell (e.g. SharePoint's "Open in Desktop App"). Rejects empty payloads, control
    /// characters, and UNC or file: targets (NTLM credential leak risk).
    public static bool IsOfficeProtocolUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        foreach (var ch in url)
            if (char.IsControl(ch)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme is not ("ms-excel" or "ms-word" or "ms-powerpoint")) return false;
        var colon = url.IndexOf(':');
        if (colon < 0 || colon == url.Length - 1) return false;
        var rest = url[(colon + 1)..];
        if (string.IsNullOrWhiteSpace(rest)) return false;
        if (IsUncPath(rest)) return false;
        foreach (var part in rest.Split('|'))
            if (IsUncPath(part) || part.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// An http(s) URL hosted on SharePoint or OneDrive (where clicking a document link often triggers a slower
    /// Office desktop launch or download).
    public static bool IsSharePointUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return false;
        var host = u.Host;
        return host.Equals("sharepoint.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".sharepoint.us", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".sharepoint.de", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".sharepoint.cn", StringComparison.OrdinalIgnoreCase)
            || host.Equals("onedrive.live.com", StringComparison.OrdinalIgnoreCase);
    }

    /// What a saved web tab may come back with after a restart: an http(s) page, or a new tab's blank page.
    public static bool IsRestorableWebUrl(string? url) =>
        IsWebUrl(url) || string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase);

    /// A network path (\\server\share\…, //server/…, \\?\UNC\…). Opening one makes Windows try to sign in
    /// to that host with the user's NTLM credentials, so a saved one is never reopened.
    public static bool IsUncPath(string path) =>
        // After \\?\ or \\.\ only a drive (\\?\C:\...) is local. Anything else counts as network: UNC\...,
        // GLOBALROOT\Device\Mup\... and \Device\LanmanRedirector\... reach shares too (a volume GUID or a
        // device is refused as well, which only costs a rare local path).
        (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            ? !IsDrive(path.AsSpan(4))
            : path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
        || Uri.TryCreate(path, UriKind.Absolute, out var u) && u.IsUnc;

    /// "X:" alone or followed by a separator.
    static bool IsDrive(ReadOnlySpan<char> s) =>
        s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':' && (s.Length == 2 || s[2] is '\\' or '/');
}

/// A countdown that can be paused and resumed with the time it had left (pure; the toast's timer).
/// Times are Environment.TickCount64 milliseconds.
public sealed class Countdown
{
    long _deadline;
    long? _pausedLeft;

    public bool Paused => _pausedLeft != null;

    public void Start(long now, long ms)
    {
        _deadline = now + ms;
        _pausedLeft = null;
    }

    /// Milliseconds left (frozen while paused), never below 0.
    public long Left(long now) => _pausedLeft ?? Math.Max(0, _deadline - now);

    public void Pause(long now) => _pausedLeft ??= Left(now);

    /// Carry on from where it was paused; returns the milliseconds left.
    public long Resume(long now)
    {
        if (_pausedLeft is { } left)
        {
            _deadline = now + left;
            _pausedLeft = null;
        }
        return Left(now);
    }
}
