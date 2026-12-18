using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace FocusApp.Updates;

/// SemVer 2.0.0 release version with optional v/V prefix, +build metadata stripped, and prerelease ordering.
public sealed class ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
{
    readonly string[] _preParts;

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string? PreRelease { get; }

    public ReleaseVersion(int major, int minor, int patch, string? preRelease = null)
    {
        if (major < 0 || minor < 0 || patch < 0)
            throw new ArgumentOutOfRangeException(nameof(major), "Version components must be non-negative.");
        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = string.IsNullOrEmpty(preRelease) ? null : preRelease;
        _preParts = PreRelease == null ? [] : PreRelease.Split('.');
    }

    public static bool TryParse(string? text, out ReleaseVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        if (s.Length == 0) return false;

        string core;
        string? pre = null;
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            core = s[..dash];
            pre = s[(dash + 1)..];
            if (pre.Length == 0) return false;
            var preParts = pre.Split('.');
            foreach (var part in preParts)
            {
                if (part.Length == 0) return false;
                foreach (var c in part)
                {
                    if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '-'))
                        return false;
                }
            }
        }
        else
        {
            core = s;
        }

        var parts = core.Split('.');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return false;

        version = new ReleaseVersion(major, minor, patch, pre);
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        if (_preParts.Length == 0 && other._preParts.Length == 0) return 0;
        if (_preParts.Length == 0) return 1;
        if (other._preParts.Length == 0) return -1;

        var len = Math.Min(_preParts.Length, other._preParts.Length);
        for (var i = 0; i < len; i++)
        {
            var a = _preParts[i];
            var b = other._preParts[i];
            var aNum = IsAllDigits(a);
            var bNum = IsAllDigits(b);
            if (aNum && bNum)
            {
                c = CompareNumericStrings(a, b);
                if (c != 0) return c;
            }
            else if (aNum != bNum)
            {
                // SemVer 2.0.0 §11.4.3: numeric identifiers always have lower precedence than non-numeric.
                return aNum ? -1 : 1;
            }
            else
            {
                c = string.CompareOrdinal(a, b);
                if (c != 0) return c;
            }
        }
        return _preParts.Length.CompareTo(other._preParts.Length);
    }

    static bool IsAllDigits(string s)
    {
        foreach (var c in s)
            if (c < '0' || c > '9') return false;
        return s.Length > 0;
    }

    static int CompareNumericStrings(string a, string b)
    {
        var aTrim = a.TrimStart('0');
        var bTrim = b.TrimStart('0');
        var c = aTrim.Length.CompareTo(bTrim.Length);
        return c != 0 ? c : string.CompareOrdinal(aTrim, bTrim);
    }

    public bool Equals(ReleaseVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, PreRelease);

    public override string ToString() => PreRelease == null
        ? $"v{Major}.{Minor}.{Patch}"
        : $"v{Major}.{Minor}.{Patch}-{PreRelease}";

    public static bool operator <(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) < 0;
    public static bool operator <=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) > 0;
    public static bool operator >=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) >= 0;
    public static bool operator ==(ReleaseVersion? a, ReleaseVersion? b) => EqualityComparer<ReleaseVersion>.Default.Equals(a, b);
    public static bool operator !=(ReleaseVersion? a, ReleaseVersion? b) => !(a == b);
}

/// Reads the running Focus build's version from assembly metadata.
public static class AppVersion
{
    public const string FallbackTag = "v0.1.0";
    static readonly ReleaseVersion FallbackVersion = new(0, 1, 0);

    public static string CurrentTag => Current().ToString();

    public static ReleaseVersion Current(Assembly? assembly = null)
    {
        var asm = assembly ?? typeof(AppVersion).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return FromInformationalVersion(info, asm.GetName().Version).Version;
    }

    public static (string Tag, ReleaseVersion Version) FromInformationalVersion(string? infoVersion, Version? fallbackAssemblyVersion = null)
    {
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var cleaned = infoVersion.Trim();
            var plus = cleaned.IndexOf('+');
            if (plus >= 0) cleaned = cleaned[..plus];
            if (ReleaseVersion.TryParse(cleaned, out var parsed) && parsed != null)
                return (parsed.ToString(), parsed);
        }

        if (fallbackAssemblyVersion is { } v && (v.Major > 0 || v.Minor > 0 || v.Build > 0))
        {
            var ver = new ReleaseVersion(v.Major, v.Minor, Math.Max(0, v.Build));
            return (ver.ToString(), ver);
        }

        return (FallbackTag, FallbackVersion);
    }
}

public sealed record ReleaseInfo(
    string Tag,
    ReleaseVersion Version,
    string AssetFileName,
    Uri AssetDownloadUrl,
    Uri? ChecksumsDownloadUrl,
    Uri? ReleasePageUrl = null);

public enum UpdateCheckStatus { UpToDate, UpdateAvailable, Failed }

public sealed record UpdateCheckResult(UpdateCheckStatus Status, ReleaseInfo? Release = null, string? Error = null);

public sealed record UpdateDownloadResult(bool Success, string? StagedDir = null, string? Error = null);

public interface IUpdateClient
{
    Task<UpdateCheckResult> CheckLatestAsync(ReleaseVersion currentVersion, CancellationToken ct = default);
    Task<UpdateDownloadResult> DownloadAndVerifyAsync(ReleaseInfo release, IProgress<double>? progress = null, CancellationToken ct = default);
}

/// Checks GitHub Releases for Focus and downloads + SHA-256 verifies Focus-win-x64.zip.
public sealed class GitHubReleaseUpdater : IUpdateClient, IDisposable
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/raskinbobbies/focus-app/releases?per_page=100";
    public const string ExpectedAssetFileName = "Focus-win-x64.zip";
    public const string ChecksumsFileName = "SHA256SUMS.txt";
    public const string UserAgent = "FocusApp";
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    public const int MaxRedirects = 5;
    const int MaxChecksumsBytes = 64 * 1024;

    readonly HttpClient _http;
    readonly TimeSpan _checkTimeout;
    readonly TimeSpan _downloadTimeout;
    readonly string? _tempRootOverride;
    bool _disposed;

    public GitHubReleaseUpdater()
        : this(new SocketsHttpHandler { AllowAutoRedirect = false }, CheckTimeout, DownloadTimeout, null)
    {
    }

    internal GitHubReleaseUpdater(
        HttpMessageHandler handler,
        TimeSpan? checkTimeout = null,
        TimeSpan? downloadTimeout = null,
        string? tempRootOverride = null)
    {
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _checkTimeout = checkTimeout ?? CheckTimeout;
        _downloadTimeout = downloadTimeout ?? DownloadTimeout;
        _tempRootOverride = tempRootOverride;
    }

    public static bool IsTrustedAssetUrl(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        var host = uri.Host;
        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/raskinbobbies/focus-app/", StringComparison.OrdinalIgnoreCase);

        return string.Equals(host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSafeAssetFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..")) return false;
        return string.Equals(fileName, ExpectedAssetFileName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParseExpectedSha256(string checksumsText, string fileName, out byte[] hash)
    {
        hash = [];
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(fileName)) return false;

        using var reader = new StringReader(checksumsText);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var sep = trimmed.IndexOfAny([' ', '\t']);
            if (sep != 64) continue;

            var hex = trimmed[..64];
            var rest = trimmed[64..].TrimStart(' ', '\t');
            if (rest.StartsWith('*')) rest = rest[1..];
            if (!string.Equals(rest, fileName, StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                hash = Convert.FromHexString(hex);
                return hash.Length == 32;
            }
            catch (FormatException)
            {
                return false;
            }
        }
        return false;
    }

    public async Task<UpdateCheckResult> CheckLatestAsync(ReleaseVersion currentVersion, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_checkTimeout);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");

            await using var stream = await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: linked.Token).ConfigureAwait(false);

            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate);

            JsonElement? bestRelease = null;
            ReleaseVersion? bestVersion = null;
            string? bestTag = null;

            foreach (var candidate in doc.RootElement.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object) continue;
                if (candidate.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True) continue;
                if (!candidate.TryGetProperty("tag_name", out var tagProp) || tagProp.ValueKind != JsonValueKind.String) continue;

                var candidateTag = tagProp.GetString();
                if (string.IsNullOrWhiteSpace(candidateTag) || !ReleaseVersion.TryParse(candidateTag, out var candidateVersion) || candidateVersion == null)
                    continue;

                if (bestVersion == null || candidateVersion > bestVersion)
                {
                    bestVersion = candidateVersion;
                    bestTag = candidateTag;
                    bestRelease = candidate;
                }
            }

            if (bestRelease is not { } rel || bestVersion == null || bestTag == null || bestVersion <= currentVersion)
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate);

            if (!rel.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");

            Uri? assetUrl = null;
            string? assetName = null;
            Uri? checksumsUrl = null;

            foreach (var asset in assetsProp.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                if (!asset.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) continue;
                if (!asset.TryGetProperty("browser_download_url", out var urlProp) || urlProp.ValueKind != JsonValueKind.String) continue;

                var name = nameProp.GetString();
                var urlStr = urlProp.GetString();
                if (!Uri.TryCreate(urlStr, UriKind.Absolute, out var uri)) continue;

                if (IsSafeAssetFileName(name))
                {
                    if (!IsTrustedAssetUrl(uri))
                        return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");
                    assetName = name;
                    assetUrl = uri;
                }
                else if (string.Equals(name, ChecksumsFileName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsTrustedAssetUrl(uri))
                        return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");
                    checksumsUrl = uri;
                }
            }

            if (assetName == null || assetUrl == null || checksumsUrl == null)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");

            Uri? pageUrl = null;
            if (rel.TryGetProperty("html_url", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String
                && Uri.TryCreate(htmlProp.GetString(), UriKind.Absolute, out var parsedPage)
                && IsTrustedAssetUrl(parsedPage))
            {
                pageUrl = parsedPage;
            }

            var info = new ReleaseInfo(bestTag, bestVersion, assetName, assetUrl, checksumsUrl, pageUrl);
            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, info);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");
        }
    }

    public async Task<UpdateDownloadResult> DownloadAndVerifyAsync(
        ReleaseInfo release,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (release.ChecksumsDownloadUrl is null || !IsTrustedAssetUrl(release.ChecksumsDownloadUrl))
            return new UpdateDownloadResult(false, Error: "Update checksums URL is missing or untrusted.");
        if (!IsSafeAssetFileName(release.AssetFileName))
            return new UpdateDownloadResult(false, Error: "Update asset file name is invalid.");
        if (!IsTrustedAssetUrl(release.AssetDownloadUrl))
            return new UpdateDownloadResult(false, Error: "Update download URL is untrusted.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_downloadTimeout);

        var tempDir = Path.Combine(_tempRootOverride ?? Path.GetTempPath(), $"Focus-update-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);

            // 1. Download SHA256SUMS.txt first.
            string checksumsText;
            using (var sumResp = await SendTrustedAsync(release.ChecksumsDownloadUrl, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false))
            {
                if (sumResp is null || !sumResp.IsSuccessStatusCode)
                    return Fail(tempDir, "Couldn't download update checksums.");

                var raw = await sumResp.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
                if (raw.Length > MaxChecksumsBytes)
                    return Fail(tempDir, "Update checksums file is unexpectedly large.");
                checksumsText = System.Text.Encoding.UTF8.GetString(raw);
            }

            if (!TryParseExpectedSha256(checksumsText, release.AssetFileName, out var expectedZipHash))
                return Fail(tempDir, "Update checksums didn't include the release package.");

            // 2. Download Focus-win-x64.zip and hash it.
            var zipPath = Path.Combine(tempDir, ExpectedAssetFileName);
            byte[] actualZipHash;
            using (var assetResp = await SendTrustedAsync(release.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false))
            {
                if (assetResp is null || !assetResp.IsSuccessStatusCode)
                    return Fail(tempDir, "Couldn't download update package.");

                var totalBytes = assetResp.Content.Headers.ContentLength;
                await using var netStream = await assetResp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
                await using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), linked.Token).ConfigureAwait(false);
                    sha.AppendData(buffer, 0, read);
                    totalRead += read;
                    if (totalBytes is > 0)
                        progress?.Report(Math.Clamp((double)totalRead / totalBytes.Value, 0.0, 1.0));
                }
                actualZipHash = sha.GetHashAndReset();
            }

            if (!CryptographicOperations.FixedTimeEquals(actualZipHash, expectedZipHash))
                return Fail(tempDir, "Downloaded update failed SHA-256 verification.");

            // 3. Extract ONLY flat Focus.exe and optional FocusHelper.exe with Zip-Slip protection.
            var stagedDir = Path.Combine(tempDir, "staged");
            Directory.CreateDirectory(stagedDir);
            var extractedFocus = false;
            var extractedHelper = false;
            string? extractError = null;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    var fullName = entry.FullName;
                    if (string.IsNullOrEmpty(fullName)
                        || fullName.Contains('/')
                        || fullName.Contains('\\')
                        || fullName.Contains(".."))
                    {
                        extractError = "Update archive contains an unsafe entry path.";
                        break;
                    }

                    if (string.Equals(fullName, "Focus.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var dest = Path.Combine(stagedDir, "Focus.exe");
                        entry.ExtractToFile(dest, overwrite: true);
                        extractedFocus = true;
                    }
                    else if (string.Equals(fullName, "FocusHelper.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var dest = Path.Combine(stagedDir, "FocusHelper.exe");
                        entry.ExtractToFile(dest, overwrite: true);
                        extractedHelper = true;
                    }
                    else
                    {
                        extractError = "Update archive contains an unexpected file.";
                        break;
                    }
                }
            }

            if (extractError != null)
                return Fail(tempDir, extractError);

            if (!extractedFocus)
                return Fail(tempDir, "Update archive is missing Focus.exe.");

            // 4. Verify extracted binaries against SHA256SUMS.txt if their entries are present.
            if (TryParseExpectedSha256(checksumsText, "Focus.exe", out var expectedExeHash))
            {
                var actualExeHash = await ComputeFileSha256Async(Path.Combine(stagedDir, "Focus.exe"), linked.Token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(actualExeHash, expectedExeHash))
                    return Fail(tempDir, "Extracted Focus.exe failed SHA-256 verification.");
            }

            if (extractedHelper && TryParseExpectedSha256(checksumsText, "FocusHelper.exe", out var expectedHelperHash))
            {
                var actualHelperHash = await ComputeFileSha256Async(Path.Combine(stagedDir, "FocusHelper.exe"), linked.Token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(actualHelperHash, expectedHelperHash))
                    return Fail(tempDir, "Extracted FocusHelper.exe failed SHA-256 verification.");
            }

            // Zip no longer needed once staged files are verified.
            try { File.Delete(zipPath); } catch { }

            return new UpdateDownloadResult(true, stagedDir);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail(tempDir, "Update download timed out.");
        }
        catch (OperationCanceledException)
        {
            TryDeleteDir(tempDir);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Fail(tempDir, "Couldn't download and verify the update.");
        }
    }

    async Task<HttpResponseMessage?> SendTrustedAsync(Uri initialUrl, HttpCompletionOption completionOption, CancellationToken ct)
    {
        var current = initialUrl;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsTrustedAssetUrl(current)) return null;

            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.UserAgent.ParseAdd(UserAgent);

            var resp = await _http.SendAsync(req, completionOption, ct).ConfigureAwait(false);
            var finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri != null && !IsTrustedAssetUrl(finalUri))
            {
                resp.Dispose();
                return null;
            }

            if (IsRedirect(resp.StatusCode))
            {
                var location = resp.Headers.Location;
                resp.Dispose();
                if (location is null || hop == MaxRedirects) return null;
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            return resp;
        }
        return null;
    }

    static bool IsRedirect(HttpStatusCode code) => code is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    static async Task<byte[]> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
    }

    static UpdateDownloadResult Fail(string tempDir, string error)
    {
        TryDeleteDir(tempDir);
        return new UpdateDownloadResult(false, Error: error);
    }

    internal static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}
