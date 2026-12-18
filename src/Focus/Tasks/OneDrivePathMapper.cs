using System.IO;
using Microsoft.Win32;

namespace FocusApp.Tasks;

/// How a local OneDrive / SharePoint mount matches an Office https:// document URL.
public enum OneDriveMountKind
{
    /// Matches an exact https:// origin and UrlNamespace path segment prefix.
    UrlPrefix,
    /// Fallback for OneDrive for Business URLs: https://*.sharepoint.*/personal/<user>/Documents/<rel>.
    CommercialFallback,
    /// Fallback for personal OneDrive URLs: https://d.docs.live.net/<cid>/<rel>.
    PersonalFallback,
}

/// One local OneDrive / SharePoint sync root discovered from Windows Registry or environment variables.
/// ExpectedAccount optionally pins a CommercialFallback (UrlNamespace, UserEmail, host, or tenant) or
/// PersonalFallback (required Personal account CID) so env-var fallbacks never cross accounts.
public sealed record OneDriveMount(
    string UrlNamespace,
    string MountPoint,
    OneDriveMountKind Kind = OneDriveMountKind.UrlPrefix,
    string? ExpectedAccount = null);

/// Maps Office document paths and OneDrive/SharePoint https:// URLs to existing local synced file paths.
/// Resolve() and IsHydratedAttributes() are pure for unit testing; ReadLocalMounts() reads HKCU + env.
public static class OneDrivePathMapper
{
    const FileAttributes RecallOnOpenAttr = (FileAttributes)0x00040000;
    const FileAttributes RecallOnDataAccessAttr = (FileAttributes)0x00400000;

    static readonly char[] InvalidPathChars = Path.GetInvalidPathChars();

    static readonly string[] CommercialPersonalHostSuffixes =
    [
        "-my.sharepoint.com",
        "-my.sharepoint.us",
        "-my.sharepoint.de",
        "-my.sharepoint.cn",
    ];

    /// True when file attributes represent a regular, locally hydrated file (not a directory and not a
    /// OneDrive Files On-Demand cloud-only placeholder: Offline, RecallOnOpen, or RecallOnDataAccess).
    public static bool IsHydratedAttributes(FileAttributes attrs) =>
        attrs != (FileAttributes)(-1)
        && (attrs & FileAttributes.Directory) == 0
        && (attrs & (FileAttributes.Offline | RecallOnOpenAttr | RecallOnDataAccessAttr)) == 0;

    /// True when path exists on disk as a regular, locally hydrated file (not a dehydrated OneDrive placeholder).
    public static bool IsLocalHydratedFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            return IsHydratedAttributes(File.GetAttributes(path));
        }
        catch
        {
            return false;
        }
    }

    /// Resolves a local file path or OneDrive/SharePoint https:// URL to an existing local path, or null if
    /// cloud-only / unmapped / missing / unsafe.
    public static string? Resolve(
        string? pathOrUrl,
        IReadOnlyList<OneDriveMount>? mounts,
        Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(pathOrUrl) || fileExists == null) return null;
        var trimmed = pathOrUrl.Trim();
        if (ContainsControlChar(trimmed)) return null;

        if (!IsHttpOrHttps(trimmed))
        {
            if (!IsRootedLocalPath(trimmed)) return null;
            return SafeExists(fileExists, trimmed) ? trimmed : null;
        }

        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        if (mounts == null || mounts.Count == 0) return null;

        if (!TryParseSafeHttpsUrl(trimmed, out var urlOrigin, out var urlHost, out var urlSegments))
            return null;

        // 1. Explicit UrlPrefix mounts, longest prefix (most segments) first.
        var prefixMatches = new List<(int SegmentCount, string MountPoint, string[] RelSegments)>();
        foreach (var m in mounts)
        {
            if (m.Kind != OneDriveMountKind.UrlPrefix) continue;
            if (!IsRootedLocalPath(m.MountPoint)) continue;
            if (!TryParseSafeHttpsUrl(m.UrlNamespace, out var mOrigin, out _, out var mSegments)) continue;
            if (!string.Equals(urlOrigin, mOrigin, StringComparison.OrdinalIgnoreCase)) continue;
            if (urlSegments.Length <= mSegments.Length) continue;
            if (!HasSegmentPrefix(urlSegments, mSegments)) continue;
            prefixMatches.Add((mSegments.Length, m.MountPoint, urlSegments[mSegments.Length..]));
        }

        prefixMatches.Sort((a, b) => b.SegmentCount.CompareTo(a.SegmentCount));
        foreach (var (_, mountPoint, relSegments) in prefixMatches)
        {
            if (TryCombineContained(mountPoint, relSegments) is { } candidate && SafeExists(fileExists, candidate))
                return candidate;
        }

        // 2. Commercial fallback (%OneDriveCommercial% / Business UserFolder):
        //    https://<tenant>-my.sharepoint.*/personal/<user>/Documents/<rel...>
        if (TryExtractCommercialPersonalDocuments(urlHost, urlSegments) is { } commercial)
        {
            var hasBusinessUrlPrefix = HasBusinessUrlPrefixMount(mounts);
            foreach (var m in mounts)
            {
                if (m.Kind != OneDriveMountKind.CommercialFallback || !IsRootedLocalPath(m.MountPoint)) continue;
                if (!string.IsNullOrWhiteSpace(m.ExpectedAccount))
                {
                    if (!MatchesCommercialAccount(m.ExpectedAccount, urlHost, commercial.Tenant, commercial.PersonalUser))
                        continue;
                }
                else if (hasBusinessUrlPrefix)
                {
                    // Conflicting Business registry mount exists: never blindly map another account/user to env root.
                    continue;
                }

                if (TryCombineContained(m.MountPoint, commercial.RelativeSegments) is { } candidate && SafeExists(fileExists, candidate))
                    return candidate;
            }
        }

        // 3. Personal fallback (%OneDrive% / Personal UserFolder):
        //    https://d.docs.live.net/<cid>/<rel...>
        //    Requires a verified Personal CID match — never blindly maps another account's CID.
        if (TryExtractPersonalLiveDocs(urlHost, urlSegments) is { } personal)
        {
            foreach (var m in mounts)
            {
                if (m.Kind != OneDriveMountKind.PersonalFallback || !IsRootedLocalPath(m.MountPoint)) continue;
                if (string.IsNullOrWhiteSpace(m.ExpectedAccount)) continue;
                if (!string.Equals(personal.Cid, m.ExpectedAccount.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (TryCombineContained(m.MountPoint, personal.RelativeSegments) is { } candidate && SafeExists(fileExists, candidate))
                    return candidate;
            }
        }

        return null;
    }

    /// Reads local OneDrive & SharePoint sync mounts from HKCU and environment variables. Never throws.
    public static IReadOnlyList<OneDriveMount> ReadLocalMounts()
    {
        var mounts = new List<OneDriveMount>();
        var seenPrefix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCommercial = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPersonal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? personalCid = null;
        string? personalUserFolder = null;
        var hasBusinessRegistryMount = false;

        void AddPrefix(string? urlNamespace, string? mountPoint)
        {
            if (string.IsNullOrWhiteSpace(urlNamespace) || string.IsNullOrWhiteSpace(mountPoint)) return;
            var ns = urlNamespace.Trim();
            var mp = mountPoint.Trim();
            if (!IsRootedLocalPath(mp)) return;
            if (seenPrefix.Add(ns + "\0" + mp))
                mounts.Add(new OneDriveMount(ns, mp, OneDriveMountKind.UrlPrefix));
        }

        void AddCommercial(string? mountPoint, string? expectedAccount)
        {
            if (string.IsNullOrWhiteSpace(mountPoint)) return;
            var mp = mountPoint.Trim();
            if (!IsRootedLocalPath(mp)) return;
            var acct = string.IsNullOrWhiteSpace(expectedAccount) ? null : expectedAccount.Trim();
            if (seenCommercial.Add(mp + "\0" + (acct ?? "")))
                mounts.Add(new OneDriveMount("", mp, OneDriveMountKind.CommercialFallback, acct));
        }

        void AddPersonal(string? mountPoint, string? expectedCid)
        {
            if (string.IsNullOrWhiteSpace(mountPoint) || string.IsNullOrWhiteSpace(expectedCid)) return;
            var mp = mountPoint.Trim();
            var cid = expectedCid.Trim();
            if (!IsRootedLocalPath(mp)) return;
            if (seenPersonal.Add(mp + "\0" + cid))
                mounts.Add(new OneDriveMount("", mp, OneDriveMountKind.PersonalFallback, cid));
        }

        if (OperatingSystem.IsWindows())
        {
            var scopeMountCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // OneDrive Accounts (Business1..N and Personal).
            try
            {
                using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
                if (accounts != null)
                {
                    foreach (var acctName in accounts.GetSubKeyNames())
                    {
                        try
                        {
                            using var acct = accounts.OpenSubKey(acctName);
                            if (acct == null) continue;
                            var userFolder = acct.GetValue("UserFolder") as string;
                            var urlNamespace = acct.GetValue("UrlNamespace") as string;
                            var serviceEndpoint = acct.GetValue("ServiceEndpointUri") as string;
                            var userEmail = acct.GetValue("UserEmail") as string;

                            if (!string.IsNullOrWhiteSpace(urlNamespace))
                                AddPrefix(urlNamespace, userFolder);

                            if (acctName.StartsWith("Business", StringComparison.OrdinalIgnoreCase))
                            {
                                var derived = TryDeriveDocumentsNamespace(serviceEndpoint);
                                if (derived != null)
                                    AddPrefix(derived, userFolder);

                                var hasNamespace = !string.IsNullOrWhiteSpace(urlNamespace) || derived != null;
                                if (hasNamespace)
                                    hasBusinessRegistryMount = true;

                                if (!string.IsNullOrWhiteSpace(userEmail))
                                {
                                    AddCommercial(userFolder, userEmail);
                                    hasBusinessRegistryMount = true;
                                }

                                try
                                {
                                    using var scopeCache = acct.OpenSubKey("ScopeIdToMountPointPathCache");
                                    if (scopeCache != null)
                                    {
                                        foreach (var valName in scopeCache.GetValueNames())
                                            if (scopeCache.GetValue(valName) is string mp && !string.IsNullOrWhiteSpace(mp))
                                                scopeMountCache.TryAdd(valName, mp.Trim());
                                    }
                                }
                                catch { }
                            }
                            else if (acctName.Equals("Personal", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!string.IsNullOrWhiteSpace(userFolder))
                                    personalUserFolder = userFolder.Trim();
                                var cid = acct.GetValue("cid") as string;
                                if (!string.IsNullOrWhiteSpace(cid))
                                {
                                    personalCid = cid.Trim();
                                    AddPrefix($"https://d.docs.live.net/{personalCid}", userFolder);
                                    AddPersonal(userFolder, personalCid);
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // SharePoint document libraries & OneDrive sync roots (canonical Windows location).
            try
            {
                using var providers = Registry.CurrentUser.OpenSubKey(@"Software\SyncEngines\Providers\OneDrive");
                if (providers != null)
                {
                    foreach (var subName in providers.GetSubKeyNames())
                    {
                        try
                        {
                            using var sub = providers.OpenSubKey(subName);
                            if (sub == null) continue;
                            var ns = sub.GetValue("UrlNamespace") as string;
                            var mp = sub.GetValue("MountPoint") as string;
                            if (string.IsNullOrWhiteSpace(mp) && scopeMountCache.TryGetValue(subName, out var cachedMp))
                                mp = cachedMp;
                            AddPrefix(ns, mp);
                            if (IsBusinessPersonalNamespace(ns))
                                hasBusinessRegistryMount = true;
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        // Environment variable fallbacks: only when verified (Personal CID) or when no conflicting Business
        // registry mount exists, so we never cross-match a same-named file from another OneDrive account.
        try
        {
            var commercialEnv = Environment.GetEnvironmentVariable("OneDriveCommercial");
            var oneDriveEnv = Environment.GetEnvironmentVariable("OneDrive");
            if (!string.IsNullOrWhiteSpace(personalCid))
                AddPersonal(oneDriveEnv, personalCid);

            if (!hasBusinessRegistryMount)
            {
                if (!string.IsNullOrWhiteSpace(commercialEnv))
                {
                    AddCommercial(commercialEnv, expectedAccount: null);
                }
                else if (!string.IsNullOrWhiteSpace(oneDriveEnv)
                    && !string.Equals(oneDriveEnv.Trim(), personalUserFolder, StringComparison.OrdinalIgnoreCase))
                {
                    // Some corporate machines only set %OneDrive% for their commercial folder.
                    AddCommercial(oneDriveEnv, expectedAccount: null);
                }
            }
        }
        catch { }

        return mounts;
    }

    static bool HasBusinessUrlPrefixMount(IReadOnlyList<OneDriveMount> mounts)
    {
        foreach (var m in mounts)
            if (m.Kind == OneDriveMountKind.UrlPrefix && IsBusinessPersonalNamespace(m.UrlNamespace))
                return true;
        return false;
    }

    static bool IsBusinessPersonalNamespace(string? urlNamespace)
    {
        if (string.IsNullOrWhiteSpace(urlNamespace)) return false;
        if (!TryParseSafeHttpsUrl(urlNamespace, out _, out var host, out var segs)) return false;
        return TryExtractCommercialTenant(host) != null
            && segs.Length >= 2
            && string.Equals(segs[0], "personal", StringComparison.OrdinalIgnoreCase);
    }

    static bool MatchesCommercialAccount(string expectedAccount, string urlHost, string urlTenant, string urlPersonalUser)
    {
        var exp = expectedAccount.Trim();
        if (exp.Length == 0) return false;

        if (exp.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseSafeHttpsUrl(exp, out _, out var expHost, out var expSegs)) return false;
            if (!string.Equals(urlHost, expHost, StringComparison.OrdinalIgnoreCase)) return false;
            if (expSegs.Length >= 2 && string.Equals(expSegs[0], "personal", StringComparison.OrdinalIgnoreCase))
                return string.Equals(urlPersonalUser, expSegs[1], StringComparison.OrdinalIgnoreCase);
            return true;
        }

        if (exp.Contains('@'))
        {
            var slug = exp.Replace('@', '_').Replace('.', '_');
            return string.Equals(urlPersonalUser, slug, StringComparison.OrdinalIgnoreCase);
        }

        if (exp.Contains('.'))
            return string.Equals(urlHost, exp, StringComparison.OrdinalIgnoreCase);

        return string.Equals(urlTenant, exp, StringComparison.OrdinalIgnoreCase);
    }

    static string? TryDeriveDocumentsNamespace(string? serviceEndpointUri)
    {
        if (string.IsNullOrWhiteSpace(serviceEndpointUri)) return null;
        if (!Uri.TryCreate(serviceEndpointUri.Trim(), UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/_api", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/_api".Length];
        if (!path.StartsWith("/personal/", StringComparison.OrdinalIgnoreCase)) return null;
        var baseUrl = $"{uri.Scheme}://{uri.Authority}{path}";
        return path.EndsWith("/Documents", StringComparison.OrdinalIgnoreCase) ? baseUrl : $"{baseUrl}/Documents";
    }

    static bool TryParseSafeHttpsUrl(string raw, out string origin, out string host, out string[] segments)
    {
        origin = "";
        host = "";
        segments = [];
        if (string.IsNullOrWhiteSpace(raw) || ContainsControlChar(raw)) return false;
        // Reject raw traversal or backslash sequences before Uri canonicalization hides them.
        if (HasRawTraversal(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(uri.Host)) return false;

        origin = uri.IsDefaultPort
            ? $"https://{uri.Host.ToLowerInvariant()}"
            : $"https://{uri.Host.ToLowerInvariant()}:{uri.Port}";
        host = uri.Host.ToLowerInvariant();

        var rawParts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var decoded = new string[rawParts.Length];
        for (var i = 0; i < rawParts.Length; i++)
        {
            string part;
            try { part = Uri.UnescapeDataString(rawParts[i]); }
            catch (UriFormatException) { return false; }

            if (!IsSafePathSegment(part)) return false;
            decoded[i] = part;
        }
        segments = decoded;
        return true;
    }

    static bool HasRawTraversal(string raw)
    {
        var queryIdx = raw.IndexOfAny(['?', '#']);
        var beforeQuery = queryIdx >= 0 ? raw[..queryIdx] : raw;
        if (beforeQuery.Contains('\\')) return true;
        var schemeEnd = beforeQuery.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return true;
        var pathStart = beforeQuery.IndexOf('/', schemeEnd + 3);
        if (pathStart < 0) return false;
        var rawPath = beforeQuery[pathStart..];
        foreach (var rawSeg in rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg is "." or "..") return true;
        }
        return false;
    }

    static bool IsSafePathSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment) || segment is "." or "..") return false;
        foreach (var c in segment)
            if (c is '/' or '\\' or ':' or '\0' || char.IsControl(c)) return false;
        return true;
    }

    static bool HasSegmentPrefix(string[] full, string[] prefix)
    {
        for (var i = 0; i < prefix.Length; i++)
            if (!string.Equals(full[i], prefix[i], StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    static string? TryExtractCommercialTenant(string host)
    {
        foreach (var suffix in CommercialPersonalHostSuffixes)
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length)
                return host[..^suffix.Length];
        return null;
    }

    static (string Tenant, string PersonalUser, string[] RelativeSegments)? TryExtractCommercialPersonalDocuments(string host, string[] segments)
    {
        if (TryExtractCommercialTenant(host) is not { Length: > 0 } tenant) return null;
        // /personal/<user>/Documents/<file...>
        if (segments.Length < 4) return null;
        if (!string.Equals(segments[0], "personal", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(segments[1])) return null;
        if (!string.Equals(segments[2], "Documents", StringComparison.OrdinalIgnoreCase)) return null;
        return (tenant, segments[1], segments[3..]);
    }

    static (string Cid, string[] RelativeSegments)? TryExtractPersonalLiveDocs(string host, string[] segments)
    {
        if (!string.Equals(host, "d.docs.live.net", StringComparison.OrdinalIgnoreCase)) return null;
        // /<cid>/<file...>
        if (segments.Length < 2 || string.IsNullOrWhiteSpace(segments[0])) return null;
        return (segments[0], segments[1..]);
    }

    static string? TryCombineContained(string mountPoint, string[] relativeSegments)
    {
        if (relativeSegments.Length == 0) return null;
        try
        {
            var normalizedMount = Path.GetFullPath(mountPoint.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var candidate = normalizedMount;
            foreach (var seg in relativeSegments)
            {
                if (!IsSafePathSegment(seg)) return null;
                candidate = Path.Combine(candidate, seg);
            }
            var fullCandidate = Path.GetFullPath(candidate);
            var mountPrefix = normalizedMount + Path.DirectorySeparatorChar;
            if (!fullCandidate.StartsWith(mountPrefix, StringComparison.OrdinalIgnoreCase)
                || fullCandidate.Length <= mountPrefix.Length)
                return null;
            return IsRootedLocalPath(fullCandidate) ? fullCandidate : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    static bool IsHttpOrHttps(string value) =>
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// Strict drive-letter local path check matching Task's IsLocalFullPath:
    /// requires X:\... or X:/..., length 3..1024, no control chars or invalid path chars,
    /// and rejects http(s)://, UNC (\\server\share\...), and device/extended-length (\\?\...) paths.
    internal static bool IsRootedLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Trim();
        if (p.Length < 3 || p.Length > TaskProtocol.MaxLocalPathLength) return false;
        if (IsHttpOrHttps(p)) return false;
        if (!char.IsAsciiLetter(p[0]) || p[1] != ':' || (p[2] != '\\' && p[2] != '/')) return false;
        if (ContainsControlChar(p) || p.IndexOfAny(InvalidPathChars) >= 0) return false;
        return true;
    }

    static bool ContainsControlChar(string value)
    {
        foreach (var c in value)
            if (c is '\0' or '\r' or '\n' || char.IsControl(c)) return true;
        return false;
    }

    static bool SafeExists(Func<string, bool> fileExists, string path)
    {
        try { return fileExists(path); }
        catch { return false; }
    }
}
