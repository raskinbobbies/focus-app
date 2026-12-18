using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using FocusApp;
using FocusApp.Updates;
using Xunit;

namespace Focus.Tests;

public class AppUpdaterTests
{
    // ---- ReleaseVersion ----

    [Theory]
    [InlineData("v0.1.0-preview.7", 0, 1, 0, "preview.7")]
    [InlineData("V0.1.0-preview.14", 0, 1, 0, "preview.14")]
    [InlineData("0.1.0-preview.14+abc1234", 0, 1, 0, "preview.14")]
    [InlineData("v1.2.3", 1, 2, 3, null)]
    [InlineData("2.0.0+build.42", 2, 0, 0, null)]
    public void ReleaseVersion_parses_valid_semver(string input, int major, int minor, int patch, string? pre)
    {
        Assert.True(ReleaseVersion.TryParse(input, out var v));
        Assert.NotNull(v);
        Assert.Equal(major, v!.Major);
        Assert.Equal(minor, v.Minor);
        Assert.Equal(patch, v.Patch);
        Assert.Equal(pre, v.PreRelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3-")]
    [InlineData("v1.2.3-preview..1")]
    [InlineData("v1.2.3-bad$char")]
    [InlineData("not-a-version")]
    public void ReleaseVersion_rejects_invalid_strings(string? input)
    {
        Assert.False(ReleaseVersion.TryParse(input, out var v));
        Assert.Null(v);
    }

    [Fact]
    public void ReleaseVersion_orders_prerelease_and_numeric_identifiers_correctly()
    {
        var v7 = Parse("v0.1.0-preview.7");
        var v8 = Parse("v0.1.0-preview.8");
        var v9 = Parse("v0.1.0-preview.9");
        var v10 = Parse("v0.1.0-preview.10");
        var v14 = Parse("v0.1.0-preview.14");
        var vAlpha = Parse("v0.1.0-preview.alpha");
        var vRel = Parse("v0.1.0");
        var vNext = Parse("v0.2.0");

        Assert.True(v7 < v8);
        Assert.True(v8 < v9);
        Assert.True(v9 < v10);
        Assert.True(v10 < v14);
        Assert.True(v14 < vAlpha); // numeric < non-numeric per SemVer 2.0.0
        Assert.True(vAlpha < vRel); // prerelease < release
        Assert.True(vRel < vNext);
        Assert.Equal(Parse("0.1.0-preview.7+deadbeef"), v7);
    }

    // ---- AppVersion ----

    [Fact]
    public void AppVersion_FromInformationalVersion_strips_build_metadata_and_handles_fallbacks()
    {
        var (tag1, ver1) = AppVersion.FromInformationalVersion("v0.1.0-preview.8+abcdef123456");
        Assert.Equal("v0.1.0-preview.8", tag1);
        Assert.Equal(Parse("v0.1.0-preview.8"), ver1);

        var (tag2, ver2) = AppVersion.FromInformationalVersion("0.2.0+sha");
        Assert.Equal("v0.2.0", tag2);
        Assert.Equal(Parse("v0.2.0"), ver2);

        var (tag3, ver3) = AppVersion.FromInformationalVersion(null, new Version(1, 3, 5, 0));
        Assert.Equal("v1.3.5", tag3);
        Assert.Equal(Parse("v1.3.5"), ver3);

        var (tag4, ver4) = AppVersion.FromInformationalVersion("", null);
        Assert.Equal("v0.1.0", tag4);
        Assert.Equal(Parse("v0.1.0"), ver4);
    }

    // ---- Trust & filename validation ----

    [Theory]
    [InlineData("https://github.com/raskinbobbies/focus-app/releases/download/v0.2.0/Focus-win-x64.zip", true)]
    [InlineData("https://github.com/raskinbobbies/focus-app/releases/tag/v0.2.0", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/12345", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset-2e65be/12345", true)]
    [InlineData("http://github.com/raskinbobbies/focus-app/releases/download/v0.2.0/Focus-win-x64.zip", false)]
    [InlineData("https://github.com:8443/raskinbobbies/focus-app/releases/download/v0.2.0/Focus-win-x64.zip", false)]
    [InlineData("https://user:pass" + "@github.com/raskinbobbies/focus-app/releases/download/v0.2.0/Focus-win-x64.zip", false)]
    [InlineData("https://github.com/otheruser/focus-app/releases/download/v0.2.0/Focus-win-x64.zip", false)]
    [InlineData("https://evil.example.com/Focus-win-x64.zip", false)]
    public void IsTrustedAssetUrl_enforces_strict_allowlist(string url, bool expected)
    {
        Assert.Equal(expected, GitHubReleaseUpdater.IsTrustedAssetUrl(new Uri(url)));
    }

    [Theory]
    [InlineData("Focus-win-x64.zip", true)]
    [InlineData("focus-win-x64.zip", true)]
    [InlineData("../Focus-win-x64.zip", false)]
    [InlineData("sub/Focus-win-x64.zip", false)]
    [InlineData("sub\\Focus-win-x64.zip", false)]
    [InlineData("other.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSafeAssetFileName_accepts_only_expected_zip(string? name, bool expected)
    {
        Assert.Equal(expected, GitHubReleaseUpdater.IsSafeAssetFileName(name));
    }

    // ---- CheckLatestAsync ----

    [Fact]
    public async Task CheckLatestAsync_returns_UpdateAvailable_when_newer_release_exists()
    {
        var json = """
            [
              {
                "tag_name": "v0.2.0",
                "draft": false,
                "html_url": "https://github.com/raskinbobbies/focus-app/releases/tag/v0.2.0",
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.2.0/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.2.0/SHA256SUMS.txt" }
                ]
              }
            ]
            """;
        using var updater = new GitHubReleaseUpdater(new StubHandler(_ => JsonResponse(json)));
        var res = await updater.CheckLatestAsync(Parse("v0.1.0-preview.8"));

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.NotNull(res.Release);
        Assert.Equal("v0.2.0", res.Release!.Tag);
        Assert.Equal("Focus-win-x64.zip", res.Release.AssetFileName);
        Assert.NotNull(res.Release.ChecksumsDownloadUrl);
        Assert.NotNull(res.Release.ReleasePageUrl);
    }

    [Fact]
    public async Task CheckLatestAsync_requests_per_page_100_and_selects_highest_semver_out_of_order()
    {
        Uri? requestedUri = null;
        var json = """
            [
              {
                "tag_name": "v0.1.0-preview.9",
                "draft": false,
                "html_url": "https://github.com/raskinbobbies/focus-app/releases/tag/v0.1.0-preview.9",
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.9/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.9/SHA256SUMS.txt" }
                ]
              },
              {
                "tag_name": "v0.1.0-preview.8",
                "draft": false,
                "html_url": "https://github.com/raskinbobbies/focus-app/releases/tag/v0.1.0-preview.8",
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.8/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.8/SHA256SUMS.txt" }
                ]
              },
              {
                "tag_name": "v0.1.0-preview.10",
                "draft": false,
                "html_url": "https://github.com/raskinbobbies/focus-app/releases/tag/v0.1.0-preview.10",
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/SHA256SUMS.txt" }
                ]
              }
            ]
            """;

        using var updater = new GitHubReleaseUpdater(new StubHandler(req =>
        {
            requestedUri = req.RequestUri;
            return JsonResponse(json);
        }));

        var res = await updater.CheckLatestAsync(Parse("v0.1.0-preview.9"));

        Assert.Contains("per_page=100", GitHubReleaseUpdater.ReleasesApiUrl);
        Assert.NotNull(requestedUri);
        Assert.Contains("per_page=100", requestedUri!.Query);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.NotNull(res.Release);
        Assert.Equal("v0.1.0-preview.10", res.Release!.Tag);
        Assert.Equal(Parse("v0.1.0-preview.10"), res.Release.Version);
        Assert.Equal(
            new Uri("https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/Focus-win-x64.zip"),
            res.Release.AssetDownloadUrl);
    }

    [Fact]
    public async Task CheckLatestAsync_skips_newer_draft_and_unparseable_releases_to_select_highest_published()
    {
        var json = """
            [
              "not-an-object",
              {
                "tag_name": "v0.1.0-preview.11",
                "draft": true,
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.11/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.11/SHA256SUMS.txt" }
                ]
              },
              {
                "tag_name": "nightly-build",
                "draft": false,
                "assets": []
              },
              {
                "tag_name": "v0.1.0-preview.9",
                "draft": false,
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.9/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.9/SHA256SUMS.txt" }
                ]
              },
              {
                "tag_name": "v0.1.0-preview.10",
                "draft": false,
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/SHA256SUMS.txt" }
                ]
              }
            ]
            """;

        using var updater = new GitHubReleaseUpdater(new StubHandler(_ => JsonResponse(json)));
        var res = await updater.CheckLatestAsync(Parse("v0.1.0-preview.9"));

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.NotNull(res.Release);
        Assert.Equal("v0.1.0-preview.10", res.Release!.Tag);
    }

    [Fact]
    public async Task CheckLatestAsync_fails_closed_when_highest_release_is_missing_assets_or_untrusted()
    {
        var missingAssetsJson = """
            [
              {
                "tag_name": "v0.1.0-preview.10",
                "draft": false,
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/SHA256SUMS.txt" }
                ]
              },
              {
                "tag_name": "v0.1.0-preview.11",
                "draft": false,
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.11/Focus-win-x64.zip" }
                ]
              }
            ]
            """;

        using var uMissing = new GitHubReleaseUpdater(new StubHandler(_ => JsonResponse(missingAssetsJson)));
        Assert.Equal(UpdateCheckStatus.Failed, (await uMissing.CheckLatestAsync(Parse("v0.1.0-preview.9"))).Status);

        var untrustedHighestJson = """
            [
              {
                "tag_name": "v0.1.0-preview.10",
                "draft": false,
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.10/SHA256SUMS.txt" }
                ]
              },
              {
                "tag_name": "v0.1.0-preview.11",
                "draft": false,
                "assets": [
                  { "name": "Focus-win-x64.zip", "browser_download_url": "https://evil.example.com/Focus-win-x64.zip" },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.1.0-preview.11/SHA256SUMS.txt" }
                ]
              }
            ]
            """;

        using var uUntrusted = new GitHubReleaseUpdater(new StubHandler(_ => JsonResponse(untrustedHighestJson)));
        Assert.Equal(UpdateCheckStatus.Failed, (await uUntrusted.CheckLatestAsync(Parse("v0.1.0-preview.9"))).Status);
    }

    [Fact]
    public async Task CheckLatestAsync_returns_UpToDate_when_same_or_older_or_draft()
    {
        var sameJson = """[{"tag_name":"v0.1.0","draft":false,"assets":[]}]""";
        using var u1 = new GitHubReleaseUpdater(new StubHandler(_ => JsonResponse(sameJson)));
        Assert.Equal(UpdateCheckStatus.UpToDate, (await u1.CheckLatestAsync(Parse("v0.1.0"))).Status);

        var draftJson = """[{"tag_name":"v0.9.0","draft":true,"assets":[]}]""";
        using var u2 = new GitHubReleaseUpdater(new StubHandler(_ => JsonResponse(draftJson)));
        Assert.Equal(UpdateCheckStatus.UpToDate, (await u2.CheckLatestAsync(Parse("v0.1.0"))).Status);
    }

    [Fact]
    public async Task CheckLatestAsync_rejects_untrusted_asset_url_and_handles_errors_and_timeouts()
    {
        var evilJson = """
            [{
              "tag_name": "v0.2.0",
              "draft": false,
              "assets": [
                { "name": "Focus-win-x64.zip", "browser_download_url": "https://evil.example.com/Focus-win-x64.zip" },
                { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/raskinbobbies/focus-app/releases/download/v0.2.0/SHA256SUMS.txt" }
              ]
            }]
            """;
        using var uEvil = new GitHubReleaseUpdater(new StubHandler(_ => JsonResponse(evilJson)));
        Assert.Equal(UpdateCheckStatus.Failed, (await uEvil.CheckLatestAsync(Parse("v0.1.0"))).Status);

        using var u500 = new GitHubReleaseUpdater(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        Assert.Equal(UpdateCheckStatus.Failed, (await u500.CheckLatestAsync(Parse("v0.1.0"))).Status);

        using var uTimeout = new GitHubReleaseUpdater(
            new AsyncStubHandler(async (_, ct) => { await Task.Delay(5000, ct); return JsonResponse("[]"); }),
            checkTimeout: TimeSpan.FromMilliseconds(50));
        var timeoutRes = await uTimeout.CheckLatestAsync(Parse("v0.1.0"));
        Assert.Equal(UpdateCheckStatus.Failed, timeoutRes.Status);
    }

    // ---- DownloadAndVerifyAsync ----

    [Fact]
    public async Task DownloadAndVerifyAsync_happy_path_follows_trusted_redirect_and_verifies_zip_and_exes()
    {
        var tempBase = CreateTempDir();
        try
        {
            var focusBytes = Encoding.UTF8.GetBytes("fake-focus-exe-payload");
            var helperBytes = Encoding.UTF8.GetBytes("fake-helper-exe-payload");
            var zipBytes = BuildZip(("Focus.exe", focusBytes), ("FocusHelper.exe", helperBytes));
            var sums = $"{Sha256Hex(zipBytes)}  Focus-win-x64.zip\n{Sha256Hex(focusBytes)} *Focus.exe\n{Sha256Hex(helperBytes)}  FocusHelper.exe\n";

            var release = MakeRelease();
            var redirectedZipUri = new Uri("https://objects.githubusercontent.com/github-production-release-asset/zip-1");
            var handler = new StubHandler(req =>
            {
                if (req.RequestUri == release.ChecksumsDownloadUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) };
                if (req.RequestUri == release.AssetDownloadUrl)
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = redirectedZipUri;
                    return r;
                }
                if (req.RequestUri == redirectedZipUri)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var progressValues = new List<double>();
            using var updater = new GitHubReleaseUpdater(handler, tempRootOverride: tempBase);
            var res = await updater.DownloadAndVerifyAsync(release, new SyncProgress(progressValues.Add));

            Assert.True(res.Success, res.Error);
            Assert.NotNull(res.StagedDir);
            Assert.Equal(focusBytes, File.ReadAllBytes(Path.Combine(res.StagedDir!, "Focus.exe")));
            Assert.Equal(helperBytes, File.ReadAllBytes(Path.Combine(res.StagedDir!, "FocusHelper.exe")));
            Assert.NotEmpty(progressValues);
            Assert.Equal(1.0, progressValues[^1]);
        }
        finally
        {
            GitHubReleaseUpdater.TryDeleteDir(tempBase);
        }
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_fails_closed_on_missing_checksums_mismatch_untrusted_redirect_zipslip_or_missing_exe()
    {
        var tempBase = CreateTempDir();
        try
        {
            var focusBytes = Encoding.UTF8.GetBytes("focus-exe");
            var zipBytes = BuildZip(("Focus.exe", focusBytes));
            var badHash = new string('0', 64);

            // 1. Missing ChecksumsDownloadUrl
            var noSumsRelease = MakeRelease() with { ChecksumsDownloadUrl = null };
            using (var u = new GitHubReleaseUpdater(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)), tempRootOverride: tempBase))
            {
                var r = await u.DownloadAndVerifyAsync(noSumsRelease);
                Assert.False(r.Success);
            }

            // 2. Zip SHA-256 mismatch -> cleans up temp dir
            var rel = MakeRelease();
            using (var u = new GitHubReleaseUpdater(new StubHandler(req =>
                req.RequestUri == rel.ChecksumsDownloadUrl
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{badHash}  Focus-win-x64.zip\n") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) }),
                tempRootOverride: tempBase))
            {
                var r = await u.DownloadAndVerifyAsync(rel);
                Assert.False(r.Success);
                Assert.Empty(Directory.GetDirectories(tempBase));
            }

            // 3. Extracted Focus.exe hash mismatch -> cleans up temp dir
            var sumsBadExe = $"{Sha256Hex(zipBytes)}  Focus-win-x64.zip\n{badHash}  Focus.exe\n";
            using (var u = new GitHubReleaseUpdater(new StubHandler(req =>
                req.RequestUri == rel.ChecksumsDownloadUrl
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsBadExe) }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) }),
                tempRootOverride: tempBase))
            {
                var r = await u.DownloadAndVerifyAsync(rel);
                Assert.False(r.Success);
                Assert.Empty(Directory.GetDirectories(tempBase));
            }

            // 4. Redirect to untrusted host -> fails closed & cleans up
            var sumsOk = $"{Sha256Hex(zipBytes)}  Focus-win-x64.zip\n";
            using (var u = new GitHubReleaseUpdater(new StubHandler(req =>
            {
                if (req.RequestUri == rel.ChecksumsDownloadUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsOk) };
                var redir = new HttpResponseMessage(HttpStatusCode.Found);
                redir.Headers.Location = new Uri("https://evil.example.com/Focus-win-x64.zip");
                return redir;
            }), tempRootOverride: tempBase))
            {
                var r = await u.DownloadAndVerifyAsync(rel);
                Assert.False(r.Success);
                Assert.Empty(Directory.GetDirectories(tempBase));
            }

            // 5. Zip-Slip entry -> fails closed & cleans up
            var slipZip = BuildZip(("../evil.exe", focusBytes), ("Focus.exe", focusBytes));
            var slipSums = $"{Sha256Hex(slipZip)}  Focus-win-x64.zip\n";
            using (var u = new GitHubReleaseUpdater(new StubHandler(req =>
                req.RequestUri == rel.ChecksumsDownloadUrl
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(slipSums) }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(slipZip) }),
                tempRootOverride: tempBase))
            {
                var r = await u.DownloadAndVerifyAsync(rel);
                Assert.False(r.Success);
                Assert.Empty(Directory.GetDirectories(tempBase));
            }

            // 6. Missing Focus.exe in zip -> fails closed & cleans up
            var noExeZip = BuildZip(("FocusHelper.exe", focusBytes));
            var noExeSums = $"{Sha256Hex(noExeZip)}  Focus-win-x64.zip\n";
            using (var u = new GitHubReleaseUpdater(new StubHandler(req =>
                req.RequestUri == rel.ChecksumsDownloadUrl
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(noExeSums) }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(noExeZip) }),
                tempRootOverride: tempBase))
            {
                var r = await u.DownloadAndVerifyAsync(rel);
                Assert.False(r.Success);
                Assert.Empty(Directory.GetDirectories(tempBase));
            }
        }
        finally
        {
            GitHubReleaseUpdater.TryDeleteDir(tempBase);
        }
    }

    // ---- UpdateService ----

    [Fact]
    public async Task UpdateService_handles_quiet_manual_checks_install_and_concurrency()
    {
        var release = MakeRelease();
        var client = new FakeUpdateClient
        {
            CheckResult = new UpdateCheckResult(UpdateCheckStatus.UpToDate),
        };
        string? appliedDir = null;
        var svc = new UpdateService(client, Parse("v0.1.0"), dir => { appliedDir = dir; return (true, null); });

        // Quiet check when up to date leaves StatusText blank.
        await svc.CheckAsync(quiet: true);
        Assert.False(svc.HasUpdate);
        Assert.Equal("", svc.StatusText);

        // Manual check when up to date sets status text.
        await svc.CheckAsync(quiet: false);
        Assert.Equal("Focus is up to date.", svc.StatusText);

        // Update available sets HasUpdate and fires event.
        ReleaseInfo? notified = null;
        svc.UpdateAvailable += r => notified = r;
        client.CheckResult = new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, release);
        await svc.CheckAsync(quiet: true);
        Assert.True(svc.HasUpdate);
        Assert.Equal(release, notified);
        Assert.Equal($"Focus {release.Tag} is available.", svc.StatusText);

        // Concurrency guard prevents overlapping checks.
        var gate = new TaskCompletionSource<UpdateCheckResult>();
        client.CheckGate = gate;
        var t1 = svc.CheckAsync(quiet: false);
        var t2 = await svc.CheckAsync(quiet: false);
        Assert.Null(t2);
        gate.SetResult(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, release));
        await t1;
        client.CheckGate = null;

        // InstallAsync downloads and invokes apply callback.
        client.DownloadResult = new UpdateDownloadResult(true, @"C:\temp\staged");
        var installed = await svc.InstallAsync();
        Assert.True(installed);
        Assert.Equal(@"C:\temp\staged", appliedDir);
    }

    // ---- UpdateApplier ----

    [Fact]
    public void UpdateApplier_CanApplyInPlace_rejects_dotnet_and_accepts_writable_Focus_dir()
    {
        Assert.False(UpdateApplier.CanApplyInPlace(@"C:\Program Files\dotnet\dotnet.exe", out var dir1, out var err1));
        Assert.Null(dir1);
        Assert.Equal(UpdateApplier.NotPackagedError, err1);

        var tempDir = CreateTempDir();
        try
        {
            var fakeFocus = Path.Combine(tempDir, "Focus.exe");
            File.WriteAllText(fakeFocus, "");
            Assert.True(UpdateApplier.CanApplyInPlace(fakeFocus, out var dir2, out var err2));
            Assert.Equal(tempDir, dir2);
            Assert.Null(err2);
        }
        finally
        {
            GitHubReleaseUpdater.TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void UpdateApplier_BuildScript_relaunches_visibly_without_startup_flag()
    {
        var script = UpdateApplier.BuildScript();
        Assert.Contains("Start-Process -FilePath $targetExe -WorkingDirectory $InstallDir -WindowStyle Normal", script);
        Assert.DoesNotContain("--startup", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("if (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue) { exit 1 }", script);
    }

    // ---- Settings & Release Workflow ----

    [Fact]
    public void Settings_CheckForUpdates_defaults_true_and_round_trips()
    {
        Assert.True(new Settings().CheckForUpdates);
        Assert.True(Settings.Parse("{}").CheckForUpdates);
        Assert.False(Settings.Parse("""{"CheckForUpdates":false}""").CheckForUpdates);
        Assert.True(Settings.Parse("""{"CheckForUpdates":true}""").CheckForUpdates);
    }

    [Fact]
    public void Release_workflow_stamps_InformationalVersion_from_tag()
    {
        var yml = ReadRepoFile(".github", "workflows", "release.yml");
        Assert.Contains("-p:InformationalVersion=${{ steps.meta.outputs.tag }}", yml);
        Assert.Contains("-p:IncludeSourceRevisionInInformationalVersion=false", yml);
    }

    // ---- Periodic Check Policy & Persistent Update Indicator Wiring ----

    [Fact]
    public void UpdateCheckPolicy_uses_4_hour_interval_and_deduplicates_toast_per_tag()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), UpdateCheckPolicy.InitialDelay);
        Assert.Equal(TimeSpan.FromHours(4), UpdateCheckPolicy.CheckInterval);

        Assert.True(UpdateCheckPolicy.ShouldNotifyToast(null, "v0.1.0-preview.19"));
        Assert.True(UpdateCheckPolicy.ShouldNotifyToast("", "v0.1.0-preview.19"));
        Assert.False(UpdateCheckPolicy.ShouldNotifyToast("v0.1.0-preview.19", "v0.1.0-preview.19"));
        Assert.False(UpdateCheckPolicy.ShouldNotifyToast("v0.1.0-preview.19", "V0.1.0-PREVIEW.19"));
        Assert.True(UpdateCheckPolicy.ShouldNotifyToast("v0.1.0-preview.19", "v0.1.0-preview.20"));
        Assert.False(UpdateCheckPolicy.ShouldNotifyToast(null, null));
        Assert.False(UpdateCheckPolicy.ShouldNotifyToast(null, "   "));
    }

    [Fact]
    public void ViewManager_StartUpdateCheck_runs_periodically_skips_when_disabled_and_deduplicates_toast()
    {
        var vm = SourceText.Read("ViewManager.cs");
        var start = SourceText.Body(vm, "void StartUpdateCheck()");
        RestoreListedTests.InOrder(start,
            "await Task.Delay(UpdateCheckPolicy.InitialDelay, ct).ConfigureAwait(false);",
            "await RunPeriodicUpdateCheckAsync(ct).ConfigureAwait(false);",
            "using var timer = new PeriodicTimer(UpdateCheckPolicy.CheckInterval);",
            "while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))",
            "await RunPeriodicUpdateCheckAsync(ct).ConfigureAwait(false);");

        var tick = SourceText.Body(vm, "async Task RunPeriodicUpdateCheckAsync(CancellationToken ct)");
        RestoreListedTests.InOrder(tick,
            "if (!Settings.Current.CheckForUpdates) return;",
            "var res = await Updates.CheckAsync(quiet: true, ct).ConfigureAwait(false);",
            "if (!UpdateCheckPolicy.ShouldNotifyToast(_notifiedUpdateTag, rel.Tag)) return;",
            "_notifiedUpdateTag = rel.Tag;",
            "TellWith($\"Focus {rel.Tag} is available.\", \"Update\",",
            "SettingsWindow.Open(FrontWindow, this, page: SettingsIndex.UpdatesPage)");
    }

    [Fact]
    public void ViewWindow_has_cobalt_UpdatePillButton_and_unsubscribes_on_close()
    {
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Parse(SourceText.Read("ViewWindow.xaml"));
        var pill = doc.Descendants(p + "Button").Single(b => (string?)b.Attribute(x + "Name") == "UpdatePillButton");

        Assert.Equal("Right", (string?)pill.Attribute("DockPanel.Dock"));
        Assert.Equal("Collapsed", (string?)pill.Attribute("Visibility"));
        Assert.Equal("24", (string?)pill.Attribute("Height"));
        Assert.Equal("0,0,6,0", (string?)pill.Attribute("Margin"));
        Assert.Equal("9,0", (string?)pill.Attribute("Padding"));
        Assert.Equal("{DynamicResource Accent}", (string?)pill.Attribute("Background"));
        Assert.Equal("{DynamicResource AccentFg}", (string?)pill.Attribute("Foreground"));
        Assert.Equal("12", (string?)pill.Attribute("FontSize"));
        Assert.Equal("SemiBold", (string?)pill.Attribute("FontWeight"));
        Assert.Equal("Update available", (string?)pill.Attribute("AutomationProperties.Name"));
        Assert.Equal("UpdatePill_Click", (string?)pill.Attribute("Click"));
        Assert.Contains(pill.Descendants(p + "Border"), b => (string?)b.Attribute("CornerRadius") == "12");
        Assert.Contains(pill.Descendants(p + "TextBlock"), t => (string?)t.Attribute("Text") == "\uE777");
        Assert.Contains(pill.Descendants(p + "TextBlock"), t => (string?)t.Attribute("Text") == "Update");

        var code = SourceText.Read("ViewWindow.xaml.cs");
        var ctor = SourceText.Body(code, "public ViewWindow(ViewManager views, Workspace? ws, bool shared)");
        RestoreListedTests.InOrder(ctor,
            "_views.Updates.Changed += SyncUpdatePill;",
            "SyncUpdatePill();");

        var closed = SourceText.Body(code, "protected override void OnClosed(EventArgs e)");
        Assert.Contains("_views.Updates.Changed -= SyncUpdatePill;", closed);

        var sync = SourceText.Body(code, "void SyncUpdatePill()");
        Assert.Contains("$\"Focus {rel.Tag} is available — click to update\"", sync);
        Assert.Contains("UpdatePillButton.Visibility = Visibility.Visible;", sync);
        Assert.Contains("UpdatePillButton.Visibility = Visibility.Collapsed;", sync);

        Assert.Contains("void UpdatePill_Click(object sender, RoutedEventArgs e) =>", code);
        Assert.Contains("SettingsWindow.Open(this, _views, page: SettingsIndex.UpdatesPage);", code);
    }

    [Fact]
    public void Tray_Rebuild_shows_Update_available_above_Settings_when_update_exists()
    {
        var rebuild = SourceText.Body(SourceText.Read("Tray.cs"), "void Rebuild()");
        RestoreListedTests.InOrder(rebuild,
            "new Separator()",
            "if (_views.Updates.HasUpdate && _views.Updates.AvailableRelease is { } rel)",
            "Header = $\"Update available ({rel.Tag})…\"",
            "SettingsWindow.Open(_views.FrontWindow, _views, page: SettingsIndex.UpdatesPage)",
            "Header = \"Settings…\"");
    }

    static string ReadRepoFile(params string[] parts)
    {
        return ReadFrom(parts);
        static string ReadFrom(string[] p, [CallerFilePath] string me = "") =>
            File.ReadAllText(Path.Combine([Path.GetDirectoryName(me)!, "..", "..", .. p]));
    }

    // ---- Helpers ----

    static ReleaseVersion Parse(string s)
    {
        Assert.True(ReleaseVersion.TryParse(s, out var v));
        return v!;
    }

    static ReleaseInfo MakeRelease() => new(
        "v0.2.0",
        Parse("v0.2.0"),
        "Focus-win-x64.zip",
        new Uri("https://github.com/raskinbobbies/focus-app/releases/download/v0.2.0/Focus-win-x64.zip"),
        new Uri("https://github.com/raskinbobbies/focus-app/releases/download/v0.2.0/SHA256SUMS.txt"),
        new Uri("https://github.com/raskinbobbies/focus-app/releases/tag/v0.2.0"));

    static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    static byte[] BuildZip(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var s = entry.Open();
                s.Write(data, 0, data.Length);
            }
        }
        return ms.ToArray();
    }

    static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"Focus-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = respond(request);
            resp.RequestMessage = request;
            return Task.FromResult(resp);
        }
    }

    sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = await respond(request, cancellationToken);
            resp.RequestMessage = request;
            return resp;
        }
    }

    sealed class SyncProgress(Action<double> onReport) : IProgress<double>
    {
        public void Report(double value) => onReport(value);
    }

    sealed class FakeUpdateClient : IUpdateClient
    {
        public UpdateCheckResult CheckResult { get; set; } = new(UpdateCheckStatus.UpToDate);
        public TaskCompletionSource<UpdateCheckResult>? CheckGate { get; set; }
        public UpdateDownloadResult DownloadResult { get; set; } = new(false, Error: "nope");

        public Task<UpdateCheckResult> CheckLatestAsync(ReleaseVersion currentVersion, CancellationToken ct = default) =>
            CheckGate != null ? CheckGate.Task : Task.FromResult(CheckResult);

        public Task<UpdateDownloadResult> DownloadAndVerifyAsync(ReleaseInfo release, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            progress?.Report(1.0);
            return Task.FromResult(DownloadResult);
        }
    }
}
