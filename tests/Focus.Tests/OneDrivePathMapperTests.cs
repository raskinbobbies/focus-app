using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class OneDrivePathMapperTests
{
    static Func<string, bool> Existing(params string[] paths)
    {
        var set = new HashSet<string>(paths.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        return p => set.Contains(Path.GetFullPath(p));
    }

    [Fact]
    public void Resolves_existing_rooted_local_paths_and_rejects_missing_relative_unc_and_overlong()
    {
        var exists = Existing(@"C:\Docs\Q4_Forecast.xlsx", @"D:/Docs/Slash.docx");
        Assert.Equal(@"C:\Docs\Q4_Forecast.xlsx", OneDrivePathMapper.Resolve(@"C:\Docs\Q4_Forecast.xlsx", [], exists));
        Assert.Equal(@"D:/Docs/Slash.docx", OneDrivePathMapper.Resolve(@"D:/Docs/Slash.docx", [], exists));
        Assert.Null(OneDrivePathMapper.Resolve(@"C:\Docs\Missing.xlsx", [], exists));
        Assert.Null(OneDrivePathMapper.Resolve(@"Docs\Q4_Forecast.xlsx", [], exists));
        Assert.Null(OneDrivePathMapper.Resolve(@"C:Q4_Forecast.xlsx", [], _ => true));
        Assert.Null(OneDrivePathMapper.Resolve("", [], exists));
        Assert.Null(OneDrivePathMapper.Resolve(null, [], exists));
        Assert.Null(OneDrivePathMapper.Resolve("http://contoso.sharepoint.com/sites/Fin/doc.xlsx", [], _ => true));

        // Strict drive-letter local path enforcement: reject UNC, \\?\ device paths, file://, and >1024 chars.
        Assert.Null(OneDrivePathMapper.Resolve(@"\\server\share\Q4_Forecast.xlsx", [], _ => true));
        Assert.Null(OneDrivePathMapper.Resolve(@"//server/share/Q4_Forecast.xlsx", [], _ => true));
        Assert.Null(OneDrivePathMapper.Resolve(@"\\?\C:\Docs\Q4_Forecast.xlsx", [], _ => true));
        Assert.Null(OneDrivePathMapper.Resolve(@"\\.\C:\Docs\Q4_Forecast.xlsx", [], _ => true));
        Assert.Null(OneDrivePathMapper.Resolve("file://server/share/Q4_Forecast.xlsx", [], _ => true));
        Assert.Null(OneDrivePathMapper.Resolve(@"C:\" + new string('a', 1022), [], _ => true));
    }

    [Fact]
    public void IsHydratedAttributes_flags_onedrive_placeholders_and_allows_hydrated_files()
    {
        const FileAttributes recallOnOpen = (FileAttributes)0x00040000;
        const FileAttributes recallOnDataAccess = (FileAttributes)0x00400000;

        Assert.True(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Normal));
        Assert.True(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Archive));
        Assert.True(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Archive | FileAttributes.ReadOnly));
        // Hydrated OneDrive Files On-Demand files retain ReparsePoint without Offline/Recall flags.
        Assert.True(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Archive | FileAttributes.ReparsePoint));

        Assert.False(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Offline));
        Assert.False(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Archive | FileAttributes.Offline));
        Assert.False(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Archive | recallOnDataAccess));
        Assert.False(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Archive | recallOnOpen));
        Assert.False(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Archive | FileAttributes.ReparsePoint | recallOnDataAccess));
        Assert.False(OneDrivePathMapper.IsHydratedAttributes(FileAttributes.Directory));
        Assert.False(OneDrivePathMapper.IsHydratedAttributes((FileAttributes)(-1)));
    }

    [Fact]
    public void Resolves_sharepoint_sync_engine_mount_with_url_decoding_unicode_and_query_stripping()
    {
        var mounts = new[]
        {
            new OneDriveMount("https://contoso.sharepoint.com/sites/Finance/Shared Documents/", @"C:\Users\Alice\Contoso\Finance - Documents"),
        };

        var expectedSpace = Path.Combine(@"C:\Users\Alice\Contoso\Finance - Documents", "Q4 Reports", "Forecast 2026.xlsx");
        var expectedUnicode = Path.Combine(@"C:\Users\Alice\Contoso\Finance - Documents", "会議", "予算 2026.pptx");
        var exists = Existing(expectedSpace, expectedUnicode);

        // %20 in URL matches space in UrlNamespace, case-insensitive, query string ignored.
        Assert.Equal(expectedSpace, OneDrivePathMapper.Resolve(
            "https://CONTOSO.sharepoint.com/sites/finance/Shared%20Documents/Q4%20Reports/Forecast%202026.xlsx?web=1",
            mounts, exists));

        // Unicode percent-encoded segments decode cleanly.
        Assert.Equal(expectedUnicode, OneDrivePathMapper.Resolve(
            "https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/%E4%BC%9A%E8%AD%B0/%E4%BA%88%E7%AE%97%202026.pptx",
            mounts, exists));

        // Missing locally -> returns null so UI classifies as CloudOnly.
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/NotDownloaded.docx",
            mounts, exists));
    }

    [Fact]
    public void Prefers_longest_matching_url_prefix_and_enforces_segment_boundaries()
    {
        var shallowMount = @"C:\Users\Alice\Contoso\FinanceRoot";
        var deepMount = @"C:\Users\Alice\Contoso\Finance - Q4";
        var mounts = new[]
        {
            new OneDriveMount("https://contoso.sharepoint.com/sites/Finance/Shared Documents", shallowMount),
            new OneDriveMount("https://contoso.sharepoint.com/sites/Finance/Shared Documents/Q4", deepMount),
            new OneDriveMount("https://contoso.sharepoint.com/sites/Fin", @"C:\Users\Alice\Contoso\Fin"),
        };

        var deepFile = Path.Combine(deepMount, "Model.xlsx");
        var shallowFile = Path.Combine(shallowMount, "Q4", "Model.xlsx");
        var bothExist = Existing(deepFile, shallowFile);

        // Deep mount wins over shallow mount.
        Assert.Equal(deepFile, OneDrivePathMapper.Resolve(
            "https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/Q4/Model.xlsx",
            mounts, bothExist));

        // If deep mount doesn't have the file on disk, falls back to shallow mount.
        Assert.Equal(shallowFile, OneDrivePathMapper.Resolve(
            "https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/Q4/Model.xlsx",
            mounts, Existing(shallowFile)));

        // Segment boundary: /sites/Fin must NOT match /sites/Finance/...
        var finWrong = Path.Combine(@"C:\Users\Alice\Contoso\Fin", "ance", "Other.docx");
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://contoso.sharepoint.com/sites/Finance/Other.docx",
            [new OneDriveMount("https://contoso.sharepoint.com/sites/Fin", @"C:\Users\Alice\Contoso\Fin")],
            Existing(finWrong)));
    }

    [Fact]
    public void Supports_verified_onedrive_commercial_and_personal_fallbacks()
    {
        var commercialRoot = @"C:\Users\Alice\OneDrive - Contoso";
        var personalRoot = @"C:\Users\Alice\OneDrive";
        var mounts = new[]
        {
            new OneDriveMount("", commercialRoot, OneDriveMountKind.CommercialFallback),
            new OneDriveMount("", personalRoot, OneDriveMountKind.PersonalFallback, ExpectedAccount: "0123456789abcdef"),
        };

        var commercialFile = Path.Combine(commercialRoot, "Projects", "Budget Q4.xlsx");
        var personalFile = Path.Combine(personalRoot, "Documents", "Resume.docx");
        var exists = Existing(commercialFile, personalFile);

        // Unverified CommercialFallback works for -my.sharepoint.* when no conflicting Business registry mount exists.
        Assert.Equal(commercialFile, OneDrivePathMapper.Resolve(
            "https://contoso-my.sharepoint.com/personal/alice_contoso_com/Documents/Projects/Budget%20Q4.xlsx",
            mounts, exists));

        // Verified PersonalFallback resolves only when URL <cid> matches the Personal account CID.
        Assert.Equal(personalFile, OneDrivePathMapper.Resolve(
            "https://d.docs.live.net/0123456789ABCDEF/Documents/Resume.docx",
            mounts, exists));

        // Mismatched Personal CID must NOT cross-match into this user's local OneDrive!
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://d.docs.live.net/fedcba9876543210/Documents/Resume.docx",
            mounts, exists));

        // Unverified PersonalFallback (missing ExpectedAccount CID) must never match blindly.
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://d.docs.live.net/0123456789abcdef/Documents/Resume.docx",
            [new OneDriveMount("", personalRoot, OneDriveMountKind.PersonalFallback)],
            exists));

        // Non -my.sharepoint.* hosts and SharePoint team sites do NOT match CommercialFallback.
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://contoso.sharepoint.com/sites/Other/Documents/Projects/Budget%20Q4.xlsx",
            mounts, exists));
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://contoso.sharepoint.com/personal/alice_contoso_com/Documents/Projects/Budget%20Q4.xlsx",
            mounts, exists));
    }

    [Fact]
    public void CommercialFallback_enforces_expected_account_and_blocks_cross_account_when_business_mount_exists()
    {
        var aliceRoot = @"C:\Users\Alice\OneDrive - Contoso";
        var aliceFile = Path.Combine(aliceRoot, "Projects", "Q4.xlsx");
        var exists = Existing(aliceFile);

        // 1. Verified UserEmail ExpectedAccount matches Alice and rejects colleague Bob.
        var emailScoped = new[]
        {
            new OneDriveMount("", aliceRoot, OneDriveMountKind.CommercialFallback, ExpectedAccount: "alice@contoso.com"),
        };
        Assert.Equal(aliceFile, OneDrivePathMapper.Resolve(
            "https://contoso-my.sharepoint.com/personal/alice_contoso_com/Documents/Projects/Q4.xlsx",
            emailScoped, exists));
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://contoso-my.sharepoint.com/personal/bob_contoso_com/Documents/Projects/Q4.xlsx",
            emailScoped, exists));

        // 2. When a Business UrlPrefix mount exists in registry, an unverified CommercialFallback must NOT
        //    blindly resolve another user's or another tenant's same-named file.
        var withRegistryMount = new[]
        {
            new OneDriveMount("https://contoso-my.sharepoint.com/personal/alice_contoso_com/Documents", aliceRoot, OneDriveMountKind.UrlPrefix),
            new OneDriveMount("", aliceRoot, OneDriveMountKind.CommercialFallback),
        };
        Assert.Equal(aliceFile, OneDrivePathMapper.Resolve(
            "https://contoso-my.sharepoint.com/personal/alice_contoso_com/Documents/Projects/Q4.xlsx",
            withRegistryMount, exists));
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://contoso-my.sharepoint.com/personal/bob_contoso_com/Documents/Projects/Q4.xlsx",
            withRegistryMount, exists));
        Assert.Null(OneDrivePathMapper.Resolve(
            "https://fabrikam-my.sharepoint.com/personal/alice_fabrikam_com/Documents/Projects/Q4.xlsx",
            withRegistryMount, exists));
    }

    [Theory]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/../../Secret/keys.txt")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/%2e%2e/Secret.xlsx")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/Sub/%2e%2e/%2e%2e/Secret.xlsx")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/foo%2f..%2f..%2fSecret.xlsx")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/foo%5c..%5cSecret.xlsx")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/..\\Secret.xlsx")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/C:/Windows/win.ini")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/./Doc.xlsx")]
    [InlineData("https://contoso.sharepoint.com/sites/Finance/Shared%20Documents/")]
    public void Rejects_path_traversal_and_unsafe_urls(string maliciousUrl)
    {
        var mounts = new[]
        {
            new OneDriveMount("https://contoso.sharepoint.com/sites/Finance/Shared Documents", @"C:\Users\Alice\Contoso\Finance"),
        };

        // Even with fileExists returning true for everything, unsafe URLs must never resolve.
        Assert.Null(OneDrivePathMapper.Resolve(maliciousUrl, mounts, _ => true));
    }
}
