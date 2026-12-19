using System.Reflection;
using System.Text;
using System.Text.Json;
using FocusApp;
using Xunit;

namespace Focus.Tests;

public class LaunchpadRulesTests
{
    // ───────────── 1. Chromium ProgId → Browser mapping ─────────────

    [Theory]
    [InlineData("MSEdgeHTM", "Microsoft Edge", @"Microsoft\Edge\User Data", true, false)]
    [InlineData("MSEdgeHTM.ABC123", "Microsoft Edge", @"Microsoft\Edge\User Data", true, false)]
    [InlineData("ChromeHTML", "Google Chrome", @"Google\Chrome\User Data", true, false)]
    [InlineData("BraveHTML", "Brave", @"BraveSoftware\Brave-Browser\User Data", true, false)]
    [InlineData("VivaldiHTM.12345", "Vivaldi", @"Vivaldi\User Data", true, false)]
    [InlineData("OperaStable", "Opera", @"Opera Software\Opera Stable", false, true)]
    [InlineData("OperaGXStable", "Opera GX", @"Opera Software\Opera GX Stable", false, true)]
    public void MapChromiumProgId_MapsSupportedBrowsers(
        string progId, string expectedName, string expectedRel, bool expectedLocal, bool expectedFlat)
    {
        var spec = LaunchpadRules.MapChromiumProgId(progId);
        Assert.NotNull(spec);
        Assert.Equal(expectedName, spec!.BrowserName);
        Assert.Equal(expectedRel, spec.RelativeDataPath);
        Assert.Equal(expectedLocal, spec.UseLocalAppData);
        Assert.Equal(expectedFlat, spec.FlatProfile);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("FirefoxURL-308046B0AF4A39CB")]
    [InlineData("IE.HTTPS")]
    [InlineData("UnknownBrowser")]
    public void MapChromiumProgId_RejectsUnsupportedOrUnknown(string? progId)
    {
        Assert.Null(LaunchpadRules.MapChromiumProgId(progId));
    }

    // ───────────── 2. Profile name & canonical containment ─────────────

    [Theory]
    [InlineData("Default", true)]
    [InlineData("Profile 1", true)]
    [InlineData("Work_Profile-2", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData(@"..\Default", false)]
    [InlineData(@"Profile\Sub", false)]
    [InlineData("Profile/Sub", false)]
    [InlineData("C:Default", false)]
    [InlineData("Bad\0Name", false)]
    public void IsSafeProfileName_ValidatesStrictly(string? name, bool expected)
    {
        Assert.Equal(expected, LaunchpadRules.IsSafeProfileName(name));
    }

    [Fact]
    public void ResolveContainedPath_RejectsTraversalAndRootedSegments()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "focus-launchpad-test-base");
        Assert.NotNull(LaunchpadRules.ResolveContainedPath(baseDir, "Default", "Bookmarks"));
        Assert.Null(LaunchpadRules.ResolveContainedPath(baseDir, "..", "Bookmarks"));
        Assert.Null(LaunchpadRules.ResolveContainedPath(baseDir, "Default", "..", "..", "secret"));
        Assert.Null(LaunchpadRules.ResolveContainedPath(baseDir, @"C:\Windows\System32\cmd.exe"));
    }

    [Fact]
    public void ExtractActiveProfileName_ReadsValidOrFallsBackToDefault()
    {
        Assert.Equal("Profile 2", LaunchpadRules.ExtractActiveProfileName("""{"profile":{"last_used":"Profile 2"}}"""));
        Assert.Equal("Default", LaunchpadRules.ExtractActiveProfileName("""{"profile":{"last_used":"..\\evil"}}"""));
        Assert.Equal("Default", LaunchpadRules.ExtractActiveProfileName("{not valid json"));
        Assert.Equal("Default", LaunchpadRules.ExtractActiveProfileName(null));
    }

    // ───────────── 3. Chromium Bookmarks JSON parsing ─────────────

    [Fact]
    public void ParseChromiumBookmarks_ParsesUrlsAndNestedFoldersAndFiltersUnsafeSchemes()
    {
        var json = """
            {
              "roots": {
                "bookmark_bar": {
                  "children": [
                    { "type": "url", "name": "GitHub", "url": "https://github.com" },
                    { "type": "url", "name": "Bad JS", "url": "javascript:alert(1)" },
                    { "type": "url", "name": "Bad File", "url": "file:///C:/Windows/win.ini" },
                    { "type": "url", "name": "Bad Data", "url": "data:text/html,hi" },
                    { "type": "url", "name": "Chrome Internal", "url": "chrome://settings" },
                    { "type": "url", "name": "", "url": "https://www.example.com/path" },
                    {
                      "type": "folder",
                      "name": "Work",
                      "children": [
                        { "type": "url", "name": "Docs", "url": "https://docs.example.org" },
                        { "type": "url", "name": "Blocked", "url": "ms-excel:ofe|u|https://x.com/a.xlsx" }
                      ]
                    },
                    {
                      "type": "folder",
                      "name": "EmptyAfterFilter",
                      "children": [
                        { "type": "url", "name": "OnlyBad", "url": "javascript:void(0)" }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var items = LaunchpadRules.ParseChromiumBookmarks(json);
        Assert.Equal(3, items.Count);
        Assert.Equal("GitHub", items[0].Title);
        Assert.Equal("https://github.com", items[0].Url);
        Assert.False(items[0].IsFolder);

        Assert.Equal("example.com", items[1].Title); // empty title falls back to host without www.
        Assert.Equal("https://www.example.com/path", items[1].Url);

        Assert.True(items[2].IsFolder);
        Assert.Equal("Work", items[2].Title);
        Assert.Single(items[2].Children!);
        Assert.Equal("Docs", items[2].Children![0].Title);
    }

    [Fact]
    public void ParseChromiumBookmarks_EnforcesTitleNodeDepthAndMalformedBounds()
    {
        // Title length cap (200 chars)
        var longTitle = new string('A', 300);
        var titleJson = "{\"roots\":{\"bookmark_bar\":{\"children\":[{\"type\":\"url\",\"name\":\"" + longTitle + "\",\"url\":\"https://a.com\"}]}}}";
        var parsedTitle = LaunchpadRules.ParseChromiumBookmarks(titleJson);
        Assert.Single(parsedTitle);
        Assert.Equal(LaunchpadRules.MaxBookmarkTitleLength, parsedTitle[0].Title.Length);

        // Node count cap (500)
        var sb = new StringBuilder();
        sb.Append("""{"roots":{"bookmark_bar":{"children":[""");
        for (var i = 0; i < 650; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($$"""{"type":"url","name":"Item {{i}}","url":"https://example.com/{{i}}"}""");
        }
        sb.Append("]}}}");
        var capped = LaunchpadRules.ParseChromiumBookmarks(sb.ToString());
        Assert.Equal(LaunchpadRules.MaxBookmarkNodes, capped.Count);

        // Depth cap (8)
        var deep = """{"type":"url","name":"Leaf","url":"https://leaf.example.com"}""";
        for (var d = 0; d < 12; d++)
            deep = $$"""{"type":"folder","name":"F{{d}}","children":[{{deep}}]}""";
        var deepJson = "{\"roots\":{\"bookmark_bar\":{\"children\":[" + deep + "]}}}";
        var deepParsed = LaunchpadRules.ParseChromiumBookmarks(deepJson);
        Assert.Empty(deepParsed); // leaf is deeper than MaxBookmarkDepth so all ancestor folders become empty

        // Malformed JSON never throws
        Assert.Empty(LaunchpadRules.ParseChromiumBookmarks("{broken"));
        Assert.Empty(LaunchpadRules.ParseChromiumBookmarks("{}"));
    }

    // ───────────── 4. Target path & .lnk validation ─────────────

    [Theory]
    [InlineData(@"C:\Program Files\App\app.exe", true)]
    [InlineData(@"D:\Tools\shortcut.lnk", true)]
    [InlineData(@"C:/Windows/notepad.exe", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("notepad.exe", false)] // relative
    [InlineData(@"..\notepad.exe", false)] // relative
    [InlineData(@"\\server\share\app.exe", false)] // UNC
    [InlineData("//server/share/app.exe", false)] // UNC forward slash
    [InlineData(@"\\?\C:\Windows\notepad.exe", false)] // device path
    [InlineData(@"\\.\PhysicalDrive0", false)] // device path
    [InlineData(@"\\?\UNC\server\share\app.exe", false)] // device UNC
    [InlineData(@"C:\Temp\app.exe:hidden", false)] // ADS
    [InlineData("C:\\Temp\\app\0.exe", false)] // control char
    public void IsSafeLocalPath_EnforcesStrictGuard(string? path, bool expected)
    {
        Assert.Equal(expected, LaunchpadRules.IsSafeLocalPath(path));
    }

    [Fact]
    public void ValidateShellLink_RejectsUnsafeTargetsIconsWorkDirsAndArguments()
    {
        var clean = new ShellLinkInfo(@"C:\Apps\tool.exe", "", @"C:\Apps", @"C:\Apps\tool.ico");
        Assert.True(LaunchpadRules.ValidateShellLink(clean, rejectArguments: true));

        // Non-empty arguments blocked on user-dropped/browsed .lnk
        var withArgs = clean with { Arguments = "--remote-debugging-port=9222" };
        Assert.False(LaunchpadRules.ValidateShellLink(withArgs, rejectArguments: true));
        Assert.True(LaunchpadRules.ValidateShellLink(withArgs, rejectArguments: false));

        // UNC target blocked
        Assert.False(LaunchpadRules.ValidateShellLink(clean with { TargetPath = @"\\evil\share\a.exe" }));
        // UNC icon location blocked
        Assert.False(LaunchpadRules.ValidateShellLink(clean with { IconLocation = @"\\evil\share\a.ico" }));
        // UNC working directory blocked
        Assert.False(LaunchpadRules.ValidateShellLink(clean with { WorkingDirectory = @"\\evil\share" }));
        // ADS target blocked
        Assert.False(LaunchpadRules.ValidateShellLink(clean with { TargetPath = @"C:\Apps\tool.exe:stream" }));
        Assert.False(LaunchpadRules.ValidateShellLink(null));
    }

    [Fact]
    public void ResolveWorkingDirectory_UsesUserProfileForWindowsApps()
    {
        var profile = @"C:\Users\Alice";
        Assert.Equal(profile, LaunchpadRules.ResolveWorkingDirectory(
            @"C:\Users\Alice\AppData\Local\Microsoft\WindowsApps\wt.exe", profile));
        Assert.Equal(@"C:\Program Files\App", LaunchpadRules.ResolveWorkingDirectory(
            @"C:\Program Files\App\app.exe", profile));
    }

    // ───────────── 5. App list helpers ─────────────

    [Fact]
    public void AppListOperations_AddDedupRenameMoveRemove()
    {
        var a1 = new LaunchpadApp("1", "Notepad", @"C:\Windows\System32\notepad.exe");
        var a2 = new LaunchpadApp("2", "Code", @"C:\Apps\Code.exe");
        var browser = new LaunchpadApp("b1", "Edge", @"C:\Program Files\Edge\msedge.exe", LaunchpadAppKind.DefaultBrowser);

        var (list, added1) = LaunchpadRules.AddApp([], a1);
        Assert.True(added1);

        // Duplicate target (case-insensitive) rejected
        var (listDup, addedDup) = LaunchpadRules.AddApp(list, new LaunchpadApp("1b", "Notepad Copy", @"c:\windows\system32\NOTEPAD.EXE"));
        Assert.False(addedDup);
        Assert.Single(listDup);

        // Unsafe target rejected
        var (_, addedUnsafe) = LaunchpadRules.AddApp(list, new LaunchpadApp("u", "Evil", @"\\server\share\evil.exe"));
        Assert.False(addedUnsafe);

        (list, _) = LaunchpadRules.AddApp(list, a2);
        (list, _) = LaunchpadRules.AddApp(list, browser);
        Assert.Equal(3, list.Count);

        // Duplicate DefaultBrowser rejected
        var (_, addedBrowserDup) = LaunchpadRules.AddApp(list, new LaunchpadApp("b2", "Chrome", "", LaunchpadAppKind.DefaultBrowser));
        Assert.False(addedBrowserDup);

        // Rename
        list = LaunchpadRules.RenameApp(list, "2", "  VS Code  ");
        Assert.Equal("VS Code", list[1].Name);

        // Move left & right with clamping
        list = LaunchpadRules.MoveApp(list, "2", -1);
        Assert.Equal("2", list[0].Id);
        list = LaunchpadRules.MoveApp(list, "2", -5); // clamped at 0
        Assert.Equal("2", list[0].Id);
        list = LaunchpadRules.MoveApp(list, "2", 1);
        Assert.Equal("2", list[1].Id);

        // Remove
        list = LaunchpadRules.RemoveApp(list, "1");
        Assert.Equal(2, list.Count);
        Assert.DoesNotContain(list, x => x.Id == "1");
    }

    // ───────────── 6. Exclusions & Office detection ─────────────

    [Fact]
    public void Exclusions_RespectHandsOffIgnoredAndClassicOutlook()
    {
        var handsOff = new HandsOffList(["MapleStory.exe"]);
        bool IsIgnored(string p) => p.Equals("myignored", StringComparison.OrdinalIgnoreCase);

        Assert.True(LaunchpadRules.IsExcludedTarget("MapleStory", handsOff, IsIgnored));
        Assert.True(LaunchpadRules.IsExcludedTarget("myignored.exe", handsOff, IsIgnored));
        Assert.True(LaunchpadRules.IsExcludedTarget("OUTLOOK.EXE", handsOff, IsIgnored));
        Assert.False(LaunchpadRules.IsExcludedTarget("EXCEL.EXE", handsOff, IsIgnored));
        Assert.False(LaunchpadRules.IsExcludedTarget("notepad", handsOff, IsIgnored));

        Assert.Equal("EXCEL", LaunchpadRules.OfficeProcessFor(["EXCEL"]));
        Assert.Equal("WINWORD", LaunchpadRules.OfficeProcessFor(["WINWORD"]));
        Assert.Equal("POWERPNT", LaunchpadRules.OfficeProcessFor(["POWERPNT"]));
        Assert.Null(LaunchpadRules.OfficeProcessFor(["notepad"]));
    }

    // ───────────── 7. Pending launch state machine ─────────────

    [Fact]
    public void LaunchpadLaunchRule_ColdVsWarmDeadlineExistingHwndExclusionExpiryAndCancel()
    {
        var tracker = new LaunchpadLaunchRule<string>();
        var existingHwnd = new IntPtr(0x1001);
        var newHwnd = new IntPtr(0x2002);
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Code" };

        // Cold start -> 20s deadline
        Assert.True(tracker.TryStart("ViewA", "VS Code", expected, isRunning: false, [existingHwnd], nowMs: 1000, out var cold));
        Assert.Equal(1000 + LaunchpadRules.ColdDeadlineMs, cold.DeadlineAt);

        // Second launch while active is rejected (one in-flight at a time)
        Assert.False(tracker.TryStart("ViewB", "Notepad", new HashSet<string> { "notepad" }, isRunning: true, [], nowMs: 2000, out var stillActive));
        Assert.Equal(cold.Generation, stillActive.Generation);
        Assert.Equal("VS Code", stillActive.Label);

        // MatchesProcess yields for matching process, ignores unrelated
        Assert.True(tracker.MatchesProcess("Code", 5000));
        Assert.True(tracker.MatchesProcess("code.exe", 5000));
        Assert.False(tracker.MatchesProcess("notepad", 5000));

        // Existing HWND and already-attached HWNDs are excluded; brand-new matching HWND is claimed
        Assert.False(tracker.ShouldClaimWindow(existingHwnd, "Code", alreadyAttached: false, nowMs: 5000));
        Assert.False(tracker.ShouldClaimWindow(newHwnd, "Code", alreadyAttached: true, nowMs: 5000));
        Assert.False(tracker.ShouldClaimWindow(newHwnd, "notepad", alreadyAttached: false, nowMs: 5000));
        Assert.True(tracker.ShouldClaimWindow(newHwnd, "Code", alreadyAttached: false, nowMs: 5000));

        // After deadline expires: no longer matches or claims, and IsExpired is true
        Assert.True(tracker.IsExpired(21_000));
        Assert.False(tracker.MatchesProcess("Code", 21_000));
        Assert.False(tracker.ShouldClaimWindow(newHwnd, "Code", alreadyAttached: false, nowMs: 21_000));

        // Warm start after expiry succeeds with 8s deadline
        Assert.True(tracker.TryStart("ViewB", "Explorer", new HashSet<string> { "explorer" }, isRunning: true, [], nowMs: 21_000, out var warm));
        Assert.Equal(21_000 + LaunchpadRules.WarmDeadlineMs, warm.DeadlineAt);
        Assert.NotEqual(cold.Generation, warm.Generation);

        // Stale generation cancel does nothing; matching generation or CancelForView clears it
        Assert.False(tracker.Cancel(cold.Generation));
        Assert.NotNull(tracker.Pending);
        Assert.False(tracker.CancelForView("ViewA"));
        Assert.NotNull(tracker.Pending);
        Assert.True(tracker.CancelForView("ViewB"));
        Assert.Null(tracker.Pending);
    }

    // ───────────── 8. Settings round-trip, resilience & MergeFrom ─────────────

    [Fact]
    public void Settings_LaunchpadApps_RoundTripsAndDistinguishesNullVsEmptyAndSkipsMalformed()
    {
        // Unset -> null (first run) and ShowLaunchpadBookmarks defaults to true
        var unset = Settings.Parse("{}");
        Assert.Null(unset.LaunchpadApps);
        Assert.True(unset.ShowLaunchpadBookmarks);

        // Explicit empty array -> non-null empty list (user removed all tiles)
        var empty = Settings.Parse("""{"LaunchpadApps": [], "ShowLaunchpadBookmarks": false}""");
        Assert.NotNull(empty.LaunchpadApps);
        Assert.Empty(empty.LaunchpadApps!);
        Assert.False(empty.ShowLaunchpadBookmarks);

        // Malformed entries and unsafe targets are skipped without sending settings.json to .bad
        var resilient = Settings.Parse("""
            {
              "NewWindowsJoin": false,
              "ShowLaunchpadBookmarks": false,
              "LaunchpadApps": [
                { "Id": "ok1", "Name": "Notepad", "Target": "C:\\Windows\\System32\\notepad.exe", "Kind": "Exe", "ExpectedProcesses": ["notepad"] },
                { "Id": "bad-unc", "Name": "Share", "Target": "\\\\server\\share\\evil.exe", "Kind": "Exe" },
                { "Id": "bad-kind", "Name": "Weird", "Target": "C:\\a.exe", "Kind": "BogusKind" },
                "not-an-object",
                { "Id": "ok2", "Name": "Edge", "Target": "", "Kind": "DefaultBrowser" }
              ]
            }
            """);
        Assert.False(resilient.NewWindowsJoin);
        Assert.False(resilient.ShowLaunchpadBookmarks);
        Assert.NotNull(resilient.LaunchpadApps);
        Assert.Equal(2, resilient.LaunchpadApps!.Count);
        Assert.Equal("ok1", resilient.LaunchpadApps[0].Id);
        Assert.Equal("ok2", resilient.LaunchpadApps[1].Id);
        Assert.Equal(LaunchpadAppKind.DefaultBrowser, resilient.LaunchpadApps[1].Kind);

        // Non-array LaunchpadApps doesn't crash Parse
        var wrongType = Settings.Parse("""{"LaunchpadApps": "broken", "NewWindowsJoin": false}""");
        Assert.Null(wrongType.LaunchpadApps);
        Assert.False(wrongType.NewWindowsJoin);

        // Round-trip serialization
        var serialized = JsonSerializer.Serialize(resilient);
        var roundTripped = Settings.Parse(serialized);
        Assert.NotNull(roundTripped.LaunchpadApps);
        Assert.Equal(2, roundTripped.LaunchpadApps!.Count);
        Assert.Equal("Notepad", roundTripped.LaunchpadApps[0].Name);
        Assert.False(roundTripped.ShowLaunchpadBookmarks);
    }

    [Fact]
    public void Settings_MergeFrom_TakesLaunchpadValuesWhenUnsetAndKeepsThisRunChanges()
    {
        var mergeMethod = typeof(Settings).GetMethod("MergeFrom", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(mergeMethod);

        var file = Settings.Parse("""
            {
              "LaunchpadApps": [
                { "Id": "a1", "Name": "Excel", "Target": "C:\\Office\\EXCEL.EXE", "Kind": "Exe" }
              ],
              "ShowLaunchpadBookmarks": false
            }
            """);

        // Unset current takes both from file
        var current = Settings.Parse("{}");
        mergeMethod!.Invoke(current, [file]);
        Assert.NotNull(current.LaunchpadApps);
        Assert.Single(current.LaunchpadApps!);
        Assert.Equal("Excel", current.LaunchpadApps[0].Name);
        Assert.False(current.ShowLaunchpadBookmarks);

        // Current with changes made this run keeps its own values
        var modified = Settings.Parse("{}");
        modified.SetLaunchpadApps([new LaunchpadApp("m1", "Notepad", @"C:\Windows\notepad.exe")]);
        modified.ShowLaunchpadBookmarks = true;
        mergeMethod.Invoke(modified, [file]);
        Assert.Single(modified.LaunchpadApps!);
        Assert.Equal("Notepad", modified.LaunchpadApps![0].Name);
        Assert.True(modified.ShowLaunchpadBookmarks);
    }

    [Fact]
    public void IsSupportedShellLinkTarget_AcceptsExeAndDirectoryAndRejectsScriptsAndDocuments()
    {
        Assert.True(LaunchpadRules.IsSupportedShellLinkTarget(@"C:\Apps\tool.exe", isDirectory: false));
        Assert.True(LaunchpadRules.IsSupportedShellLinkTarget(@"C:\Users\Alice\Documents", isDirectory: true));
        Assert.False(LaunchpadRules.IsSupportedShellLinkTarget(@"C:\Docs\report.pdf", isDirectory: false));
        Assert.False(LaunchpadRules.IsSupportedShellLinkTarget(@"C:\Docs\notes.docx", isDirectory: false));
        Assert.False(LaunchpadRules.IsSupportedShellLinkTarget(@"C:\Scripts\run.bat", isDirectory: false));
        Assert.False(LaunchpadRules.IsSupportedShellLinkTarget(@"C:\Scripts\run.cmd", isDirectory: false));
        Assert.False(LaunchpadRules.IsSupportedShellLinkTarget(@"C:\Scripts\run.ps1", isDirectory: false));
        Assert.False(LaunchpadRules.IsSupportedShellLinkTarget(@"\\server\share\tool.exe", isDirectory: false));
        Assert.False(LaunchpadRules.IsSupportedShellLinkTarget(@"\\server\share\folder", isDirectory: true));
    }

    [Fact]
    public void ExpectedProcessesForResolvedTarget_RecomputesOnShortcutRetargetAndPreservesKnownAliases()
    {
        // Retargeted .lnk pointing to calc.exe ignores any stale expected process from when it was created.
        var retargeted = LaunchpadRules.ExpectedProcessesForResolvedTarget(@"C:\Windows\System32\calc.exe", isFolder: false);
        Assert.Single(retargeted);
        Assert.Contains("calc", retargeted);

        // Folder target always resolves to explorer.
        var folder = LaunchpadRules.ExpectedProcessesForResolvedTarget(@"C:\Users\Alice\Desktop", isFolder: true);
        Assert.Single(folder);
        Assert.Contains("explorer", folder);

        // Known launcher alias wt.exe -> WindowsTerminal is preserved.
        var wt = LaunchpadRules.ExpectedProcessesForResolvedTarget(
            @"C:\Users\Alice\AppData\Local\Microsoft\WindowsApps\wt.exe", isFolder: false);
        Assert.Single(wt);
        Assert.Contains("WindowsTerminal", wt);

        // Known launcher alias Opera launcher.exe -> opera is preserved.
        var opera = LaunchpadRules.ExpectedProcessesForResolvedTarget(
            @"C:\Users\Alice\AppData\Local\Programs\Opera\launcher.exe", isFolder: false);
        Assert.Single(opera);
        Assert.Contains("opera", opera);
    }

    [Fact]
    public void OfficeSplashAndTransientWindows_AreRejectedByIsOfficeChainWindow()
    {
        Assert.True(NewWindowRule.IsOfficeChainWindow("EXCEL", "MsoSplash"));
        Assert.True(NewWindowRule.IsOfficeChainWindow("WINWORD", "MsoSplash"));
        Assert.True(NewWindowRule.IsOfficeChainWindow("POWERPNT", "MsoSplash"));
        Assert.False(NewWindowRule.IsOfficeChainWindow("EXCEL", "XLMAIN"));
        Assert.False(NewWindowRule.IsOfficeChainWindow("WINWORD", "OpusApp"));
    }

    [Fact]
    public void LaunchpadLaunchRule_HiddenSnapshotHwndIsExcludedAndTracksColdVsWarm()
    {
        var tracker = new LaunchpadLaunchRule<string>();
        var preExistingHiddenHwnd = new IntPtr(0x3003);
        var brandNewHwnd = new IntPtr(0x4004);
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "notepad" };

        // Hidden HWND present in pre-launch snapshot must never be claimed even if it shows later.
        Assert.True(tracker.TryStart("ViewA", "Notepad", expected, isRunning: true, [preExistingHiddenHwnd], nowMs: 500, out var warm));
        Assert.True(warm.IsWarm);
        Assert.False(tracker.ShouldClaimWindow(preExistingHiddenHwnd, "notepad", alreadyAttached: false, nowMs: 1000));
        Assert.True(tracker.ShouldClaimWindow(brandNewHwnd, "notepad", alreadyAttached: false, nowMs: 1000));

        tracker.Cancel();
        Assert.True(tracker.TryStart("ViewA", "Notepad", expected, isRunning: false, [], nowMs: 2000, out var cold));
        Assert.False(cold.IsWarm);
    }

    [Fact]
    public void Settings_UnreadExplicitEdit_SurvivesMergeFromAndRaisesLaunchpadChanged()
    {
        var mergeMethod = typeof(Settings).GetMethod("MergeFrom", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(mergeMethod);

        var changeCount = 0;
        void Handler() => changeCount++;
        Settings.LaunchpadChanged += Handler;
        try
        {
            // Settings.Parse must NOT fire LaunchpadChanged.
            var unreadRun = Settings.Parse("{}");
            var diskFile = Settings.Parse("""
                {
                  "LaunchpadApps": [
                    { "Id": "disk1", "Name": "Excel", "Target": "C:\\Office\\EXCEL.EXE", "Kind": "Exe" }
                  ],
                  "ShowLaunchpadBookmarks": true
                }
                """);
            Assert.Equal(0, changeCount);

            // Explicit user edit while Unread records _setThisRun and fires LaunchpadChanged.
            unreadRun.SetLaunchpadApps([new LaunchpadApp("user1", "Code", @"C:\Apps\Code.exe")]);
            Assert.Equal(1, changeCount);
            unreadRun.ShowLaunchpadBookmarks = false;
            Assert.Equal(2, changeCount);
            // Setting same value does not re-fire LaunchpadChanged.
            unreadRun.ShowLaunchpadBookmarks = false;
            Assert.Equal(2, changeCount);

            // Late read merges diskFile: explicit user edits survive.
            mergeMethod!.Invoke(unreadRun, [diskFile]);
            Assert.NotNull(unreadRun.LaunchpadApps);
            Assert.Single(unreadRun.LaunchpadApps!);
            Assert.Equal("user1", unreadRun.LaunchpadApps![0].Id);
            Assert.False(unreadRun.ShowLaunchpadBookmarks);
        }
        finally
        {
            Settings.LaunchpadChanged -= Handler;
        }
    }

    // ───────────── 9. Source-contract tests ─────────────

    [Fact]
    public void SourceContracts_SafetyResourcesThemeAndWiring()
    {
        var catalog = SourceText.Read("LaunchpadCatalog.cs");
        Assert.Contains("DestroyIcon", catalog);
        Assert.Contains("finally", catalog);
        Assert.Contains("SHGetImageList", catalog);
        Assert.Contains("SHIL_EXTRALARGE", catalog);
        Assert.Contains("Freeze()", catalog);
        Assert.Contains("ApartmentState.STA", catalog);
        Assert.Contains("BlockingCollection<Action>", catalog);
        Assert.Contains("IsBackground = true", catalog);
        Assert.DoesNotContain("Task.Run", catalog);
        // Never cache null icons permanently.
        Assert.Contains("if (img != null)", catalog);

        var bookmarks = SourceText.Read("BrowserBookmarks.cs");
        Assert.Contains("FileShare.ReadWrite | FileShare.Delete", bookmarks);

        var shellLink = SourceText.Read("ShellLink.cs");
        Assert.Contains("SLGP_RAWPATH", shellLink);

        var newWindows = SourceText.Read("ViewManager.NewWindows.cs");
        Assert.Contains("LaunchpadLaunchPending(hwnd)", newWindows);

        var sortRules = SourceText.Read("ViewManager.SortRules.cs");
        Assert.Contains("LaunchpadLaunchPending(hwnd)", sortRules);

        var viewManagerCs = SourceText.Read("ViewManager.cs");
        Assert.Contains("StopLaunchpad();", viewManagerCs);
        var idxNoteLaunchpad = viewManagerCs.IndexOf("NoteShownForLaunchpad(hwnd);", StringComparison.Ordinal);
        var idxBreakAttached = viewManagerCs.IndexOf("if (_attached.Contains(hwnd)) break;", idxNoteLaunchpad, StringComparison.Ordinal);
        var idxNoteOther = viewManagerCs.IndexOf("NoteShownByOther(hwnd);", idxNoteLaunchpad, StringComparison.Ordinal);
        Assert.True(idxNoteLaunchpad > 0 && idxBreakAttached > idxNoteLaunchpad && idxBreakAttached < idxNoteOther,
            "EVENT_OBJECT_SHOW must break immediately when NoteShownForLaunchpad attaches hwnd");

        var viewManagerLaunchpad = SourceText.Read("ViewManager.Launchpad.cs");
        Assert.Contains("ClearOfficeCrashSuppression", viewManagerLaunchpad);
        Assert.DoesNotContain("_crossOpener = null", viewManagerLaunchpad);
        Assert.Contains("HostWindowOf(pending.View) is IViewHost { IsShown: true }", viewManagerLaunchpad);
        Assert.Contains("Native.IsCloaked(hwnd)", viewManagerLaunchpad);
        Assert.Contains("NewWindowRule.IsOfficeChainWindow(proc, Native.GetClass(hwnd))", viewManagerLaunchpad);
        Assert.Contains("KeptForMove(hwnd)", viewManagerLaunchpad);
        Assert.Contains("Still opening browser…", viewManagerLaunchpad);

        // HandsOff.PidOrUnknown must run BEFORE IsWindowVisible in PollLaunchpadPending.
        var pollStart = viewManagerLaunchpad.IndexOf("void PollLaunchpadPending()", StringComparison.Ordinal);
        var pollEnd = viewManagerLaunchpad.IndexOf("void TryClaimLaunchpadWindow(", pollStart, StringComparison.Ordinal);
        var pollBody = viewManagerLaunchpad[pollStart..pollEnd];
        var idxHandsOffPoll = pollBody.IndexOf("HandsOff.PidOrUnknown(pid)", StringComparison.Ordinal);
        var idxVisiblePoll = pollBody.IndexOf("Native.IsWindowVisible(h)", StringComparison.Ordinal);
        Assert.True(idxHandsOffPoll > 0 && idxHandsOffPoll < idxVisiblePoll,
            "PollLaunchpadPending must check HandsOff.PidOrUnknown before IsWindowVisible");

        // SnapshotExistingWindows must check HandsOff.PidOrUnknown and must NOT filter by IsWindowVisible.
        var snapStart = viewManagerLaunchpad.IndexOf("static HashSet<IntPtr> SnapshotExistingWindows(", StringComparison.Ordinal);
        var snapEnd = viewManagerLaunchpad.IndexOf("static bool AnyProcessRunning(", snapStart, StringComparison.Ordinal);
        var snapBody = viewManagerLaunchpad[snapStart..snapEnd];
        Assert.Contains("HandsOff.PidOrUnknown(pid)", snapBody);
        Assert.DoesNotContain("IsWindowVisible", snapBody);

        var appManifest = File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(typeof(LaunchpadRulesTests).Assembly.Location)!,
            "..", "..", "..", "..", "..", "src", "Focus", "app.manifest"));
        Assert.Contains("Microsoft.Windows.Common-Controls", appManifest);
        Assert.Contains("6.0.0.0", appManifest);

        var launchpadXaml = File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(typeof(LaunchpadRulesTests).Assembly.Location)!,
            "..", "..", "..", "..", "..", "src", "Focus", "LaunchpadView.xaml"));
        Assert.Contains("DynamicResource Subtle", launchpadXaml);
        Assert.Contains("DynamicResource SubtleDeep", launchpadXaml);
        Assert.DoesNotContain("DynamicResource Hover", launchpadXaml);

        var launchpadCs = SourceText.Read("LaunchpadView.xaml.cs");
        Assert.Contains("Settings.Current.Unread", launchpadCs);
        Assert.Contains("Settings.ReadLateMerged", launchpadCs);
        Assert.Contains("Settings.LaunchpadChanged", launchpadCs);
        Assert.Contains("LaunchpadPendingView", launchpadCs);

        var viewWindowXaml = File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(typeof(LaunchpadRulesTests).Assembly.Location)!,
            "..", "..", "..", "..", "..", "src", "Focus", "ViewWindow.xaml"));
        var idxLaunchpad = viewWindowXaml.IndexOf("x:Name=\"Launchpad\"", StringComparison.Ordinal);
        var idxClosed = viewWindowXaml.IndexOf("x:Name=\"ClosedPane\"", StringComparison.Ordinal);
        var idxPane = viewWindowXaml.IndexOf("x:Name=\"PaneLayer\"", StringComparison.Ordinal);
        Assert.True(idxLaunchpad > 0 && idxLaunchpad < idxClosed && idxClosed < idxPane,
            "LaunchpadView must be placed below ClosedPane and PaneLayer in ViewWindow.xaml");

        var viewWindowCs = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("ForgetViewPreview(_ws.Id)", viewWindowCs);
        Assert.Contains("WebRuntimeAvailable", viewWindowCs);
        Assert.Contains("DefaultBrowser.OpenBookmark(url)", viewWindowCs);
        Assert.Contains("t is not WindowTab { PoppedOut: true }", viewWindowCs);
        var updateEmpty = SourceText.Body(viewWindowCs, "void UpdateEmpty()");
        Assert.Contains("HasDockedContent(_ws)", updateEmpty);
        Assert.Contains("LaunchpadRules.ShouldShowLaunchpad(", updateEmpty);
        Assert.Contains("LaunchpadButton.IsEnabled = !unbound;", updateEmpty);
        var posActive = SourceText.Body(viewWindowCs, "void PositionActiveWindow(");
        Assert.Contains("if (_launchpadOpen) return;", posActive);
    }

    [Theory]
    [InlineData(true, false, false, true)]   // empty view OR only floating email/popped windows -> show Launchpad
    [InlineData(true, true, false, false)]   // has at least one docked tab -> hide Launchpad
    [InlineData(true, true, true, true)]     // user toggled Launchpad open over docked tabs -> show Launchpad
    [InlineData(false, false, false, false)] // no active view (NoViews / AllPoppedOrParked) -> hide Launchpad
    [InlineData(false, false, true, false)]
    [InlineData(false, true, true, false)]
    public void ShouldShowLaunchpad_shows_when_view_has_no_docked_content_or_user_toggled_open(
        bool hasView, bool hasDockedContent, bool userOpened, bool expected)
    {
        Assert.Equal(expected, LaunchpadRules.ShouldShowLaunchpad(hasView, hasDockedContent, userOpened));
    }
}
