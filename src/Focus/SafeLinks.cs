namespace FocusApp;

/// Which links and paths Focus will act on (pure, unit-tested; no WPF).
public static class SafeLinks
{
    /// An http or https address: the only kind a web page may open in a new web tab, and the only kind a
    /// saved web tab comes back with (besides a blank page). javascript:, file:, data: and custom protocols are refused.
    public static bool IsWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    /// Any URI targeting an Office protocol scheme (ms-excel:, ms-word:, ms-powerpoint:), regardless of
    /// payload validity. WebView2 navigation handlers must cancel these before validation so malformed or
    /// rejected Office URIs can never fall through to WebView2's built-in external protocol handler.
    public static bool IsOfficeProtocolScheme(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.TrimStart();
        if (trimmed.StartsWith("ms-excel:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ms-word:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ms-powerpoint:", StringComparison.OrdinalIgnoreCase))
            return true;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var u)
            && u.Scheme is "ms-excel" or "ms-word" or "ms-powerpoint";
    }

    /// A safe Microsoft Office protocol URI (ms-excel:, ms-word:, ms-powerpoint:) that a built-in web tab
    /// may hand to the shell (e.g. SharePoint's "Open in Desktop App"). Strictly parses either a direct https://
    /// payload or pipe-delimited command segments (requiring at least one valid https:// |u| document target),
    /// rejecting control characters, leading/trailing whitespace or quotes, UNC paths, file:, and non-https URLs.
    public static bool IsOfficeProtocolUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (char.IsWhiteSpace(url[0]) || char.IsWhiteSpace(url[^1])) return false;
        foreach (var ch in url)
            if (char.IsControl(ch) || ch == '"') return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme is not ("ms-excel" or "ms-word" or "ms-powerpoint")) return false;
        var colon = url.IndexOf(':');
        if (colon < 0 || colon == url.Length - 1) return false;
        var rest = url[(colon + 1)..];
        if (string.IsNullOrWhiteSpace(rest)) return false;

        if (!rest.Contains('|'))
            return IsStrictHttpsUrl(rest);

        var parts = rest.Split('|');
        if (parts.Length < 3 || parts.Length % 2 == 0) return false;
        if (!IsAsciiLetters(parts[0])) return false;

        var hasHttpsTarget = false;
        for (var i = 1; i < parts.Length; i += 2)
        {
            var descriptor = parts[i];
            var value = parts[i + 1];
            if (!IsAsciiLetters(descriptor)) return false;
            if (HasEdgeWhitespaceOrQuote(value)) return false;
            var cleaned = value.Trim().Trim('"', '\'').Trim();
            if (cleaned.Length == 0 || IsUncPath(cleaned) || cleaned.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return false;

            if (descriptor.Equals("u", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsStrictHttpsUrl(value)) return false;
                hasHttpsTarget = true;
            }
            else if (descriptor.Equals("s", StringComparison.OrdinalIgnoreCase)
                || descriptor.Equals("p", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsStrictHttpsUrl(value)) return false;
            }
            else
            {
                if (cleaned.StartsWith('\\') || cleaned.StartsWith('/')) return false;
                if (cleaned.Contains(':') && !IsStrictHttpsUrl(value)) return false;
            }
        }
        return hasHttpsTarget;
    }

    static bool IsAsciiLetters(string s)
    {
        if (s.Length == 0) return false;
        foreach (var ch in s)
            if (!char.IsAsciiLetter(ch)) return false;
        return true;
    }

    static bool HasEdgeWhitespaceOrQuote(string s) =>
        s.Length == 0 || char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1])
        || s[0] is '"' or '\'' || s[^1] is '"' or '\'' || s.Contains('"');

    static bool IsStrictHttpsUrl(string value)
    {
        if (HasEdgeWhitespaceOrQuote(value)) return false;
        if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Contains('\\') || IsUncPath(value)) return false;
        return Uri.TryCreate(value, UriKind.Absolute, out var target)
            && target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && !target.IsUnc
            && !string.IsNullOrEmpty(target.Host);
    }

    /// An http(s) URL hosted on SharePoint, OneDrive, or Microsoft 365 / Office web apps (where clicking a
    /// document link often triggers a slower Office desktop launch or download).
    public static bool IsSharePointUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return false;
        var host = u.Host;
        return IsHostOrSubdomain(host, "sharepoint.com")
            || host.EndsWith(".sharepoint.us", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".sharepoint.de", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".sharepoint.cn", StringComparison.OrdinalIgnoreCase)
            || host.Equals("onedrive.live.com", StringComparison.OrdinalIgnoreCase)
            || IsHostOrSubdomain(host, "officeapps.live.com")
            || IsHostOrSubdomain(host, "office.com")
            || IsHostOrSubdomain(host, "microsoft365.com");
    }

    static bool IsHostOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || (host.Length > domain.Length
            && host.EndsWith(domain, StringComparison.OrdinalIgnoreCase)
            && host[host.Length - domain.Length - 1] == '.');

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
