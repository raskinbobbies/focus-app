using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Hands off (D-d): a greyed app tab whose app is listed is never matched and its Start never runs. The rules are
/// pure; the calling code in ViewManager can't be built here, so it is read as text.
public class RestoreListedTests
{
    const string Saved = @"C:\Games\MapleStory.exe";

    [Theory]
    [InlineData("MapleStory.exe", Saved, "MapleStory", true)]
    [InlineData("MapleStory", Saved, "Other", true)] // the saved exe's file name
    [InlineData("MapleStory", null, "MapleStory", true)] // the app, without ".exe"
    [InlineData("maple*", Saved, "Other", true)] // a glob entry, any case
    [InlineData("*story.EXE", null, "MapleStory", true)] // the app with ".exe"
    [InlineData("Brave.exe", Saved, "MapleStory", false)]
    [InlineData("Games", Saved, "MapleStory", false)] // a folder of the path isn't the file name
    public void ATabIsListedByItsExeFileNameOrApp(string entry, string? exe, string app, bool listed) =>
        Assert.Equal(listed, RestoreListed.Tab(new HandsOffList([entry]), exe, app));

    [Fact]
    public void AnUnlistedTabStarts() =>
        Assert.Null(RestoreListed.StartRefusal(() => new HandsOffList(["Brave.exe"]), Saved, "MapleStory", Saved));

    [Fact]
    public void AListedTabNeverStarts()
    {
        var no = RestoreListed.StartRefusal(() => new HandsOffList(["Maple*"]), Saved, "MapleStory", Saved);
        Assert.Equal("MapleStory is on the Hands off list, so Focus can't start it.", no);
    }

    [Fact]
    public void TheExactExeItWouldStartCountsEvenIfTheTabsNamesDont()
    {
        // The tab was saved as another app, but Start would run the listed exe.
        var no = RestoreListed.StartRefusal(() => new HandsOffList(["Launcher.exe"]), @"C:\A\Game.exe", "Game", @"C:\B\Launcher.exe");
        Assert.NotNull(no);
        Assert.Null(RestoreListed.StartRefusal(() => new HandsOffList(["B"]), @"C:\A\Game.exe", "Game", @"C:\B\Launcher.exe"));
    }

    [Fact]
    public void ACheckThatThrowsMeansNoStart()
    {
        var no = RestoreListed.StartRefusal(() => throw new InvalidOperationException(), Saved, "MapleStory", Saved);
        Assert.Equal("Focus couldn't check the Hands off list, so it didn't start MapleStory.", no);
        Assert.NotNull(RestoreListed.StartRefusal(() => null!, Saved, "MapleStory", Saved)); // NullReferenceException
    }

    [Fact]
    public void AnEntryAddedAfterTheTabWasSavedCountsAtStart()
    {
        var list = new HandsOffList([]);
        Func<HandsOffList> live = () => list;
        Assert.Null(RestoreListed.StartRefusal(live, Saved, "MapleStory", Saved));
        list.Add("MapleStory");
        Assert.NotNull(RestoreListed.StartRefusal(live, Saved, "MapleStory", Saved));
        Assert.True(RestoreListed.Tab(list, Saved, "MapleStory"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?")]
    public void AnUnnamedAppIsNamedByTheExeFileName(string app) =>
        Assert.Equal("MapleStory.exe is on the Hands off list, so Focus can't start it.",
            RestoreListed.StartRefusal(() => new HandsOffList(["MapleStory.exe"]), null, app, Saved));

    // ── The calling code, read as text ──

    internal static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");

    internal static string Read(string file) => Code(File.ReadAllText(Path.Combine(Src(), file)));

    /// Line endings normalised and comments dropped, so a commented-out call doesn't count.
    static string Code(string text) =>
        Regex.Replace(text.ReplaceLineEndings("\n"), @"/\*.*?\*/|//[^\n]*", "", RegexOptions.Singleline);

    /// The text of the member whose declaration contains head, up to the next member at the same indent.
    internal static string Body(string text, string head)
    {
        var start = text.IndexOf(head, StringComparison.Ordinal);
        Assert.True(start >= 0, head);
        var end = Regex.Match(text[(start + head.Length)..], @"\n    (?:\}|[A-Za-z/\[])").Index;
        return text.Substring(start, head.Length + end);
    }

    internal static void InOrder(string text, params string[] parts)
    {
        var at = -1;
        foreach (var p in parts)
        {
            var i = text.IndexOf(p, at + 1, StringComparison.Ordinal);
            Assert.True(i > at, $"\"{p}\" isn't after the one before it");
            at = i;
        }
    }

    [Fact]
    public void AListedTabIsNeverWanted()
    {
        var ra = Read("ViewManager.RestoreApps.cs");
        Assert.Contains("static bool CanMatch(ClosedTab t) => t is { IsApp: true, Window.Class: not null } && !TabListed(t);", ra);
        Assert.Contains("RestoreListed.Tab(Settings.Current.HandsOffApps, t.Window?.Exe, t.App)", ra);
        Assert.Contains(".Where(t => CanMatch(t) && (which == null || which(t)))", Body(ra, " Wanted(Func<ClosedTab, bool>? which = null)"));
        Assert.Contains(".Where(CanMatch)", Body(ra, "IEnumerable<ClosedTab> ClosedApps()"));
        Assert.Single(Regex.Matches(ra, @"IsApp: true, Window\.Class: not null"));
    }

    [Fact]
    public void StartChecksTheListAfterTheYieldAndAwaitsNothingBeforeItRuns()
    {
        var reopen = Body(Read("ViewManager.RestoreApps.cs"), "async void ReopenApp(");
        InOrder(reopen, "await Task.Yield();",
            "if (RestoreListed.StartRefusal(() => Settings.Current.HandsOffApps, tab.Window?.Exe, tab.App, exe) is { } no)",
            "tab.State = ClosedState.Ready;", "Tell(no);", "return;", "}",
            "TopLevelWindows()", "Process.Start(");
        var check = reopen.IndexOf("RestoreListed.StartRefusal(", StringComparison.Ordinal);
        var run = reopen.IndexOf("Process.Start(", StringComparison.Ordinal);
        Assert.Single(Regex.Matches(reopen, @"RestoreListed\.StartRefusal\("));
        Assert.Single(Regex.Matches(reopen, @"Process\.Start\("));
        Assert.Single(Regex.Matches(reopen, @"TopLevelWindows\(\)"));
        Assert.DoesNotContain("await", reopen[check..run]);
        Assert.DoesNotContain("AppName", reopen);
    }

    /// 225c Low 3, review R6: ViewManager's window-event order, which the age rule (WindowAges) and Hands off rely on.
    [Fact]
    public void WindowEventsAreHandledInOrder()
    {
        var vm = Read("ViewManager.cs");
        var handle = Body(vm, "void HandleWinEvent(uint evt");
        InOrder(handle, "if (!EventRules.OfWindow(hwnd, idObject, idChild)) return;", "_ages.Arrived(evt, hwnd);",
            "ForgetLeftJoin(hwnd,", "EventRules.Decide(", "_ages.Decided(evt, hwnd, go);", "switch (go)", "NoteShownForRestore(hwnd)");
        var go = handle.IndexOf("switch (go)", StringComparison.Ordinal);
        var created = Regex.Matches(handle, @"NoteCreatedForRestore\(hwnd\)");
        Assert.NotEmpty(created);
        Assert.All(created, m => Assert.True(m.Index > go, "NoteCreatedForRestore before switch (go)"));
        Assert.Single(Regex.Matches(handle, @"NoteShownForRestore\("));
        // Nothing but the OfWindow check comes before Arrived.
        Assert.Matches(@"^void HandleWinEvent\([^)]*\)\n    \{\n        if \(!EventRules\.OfWindow\(hwnd, idObject, idChild\)\) return;\n        _ages\.Arrived\(evt, hwnd\);",
            handle);

        Assert.Matches(@"void ForgetDestroyed\(IntPtr hwnd\)\n    \{\n        _ages\.Forget\(hwnd\);", vm);
        Assert.Matches(@"\n        InstallHooks\(\);\n        _ages\.ListOpen\(", vm);
        InOrder(Body(vm, "void ReattachAfterCancelledLogoff()"), "_ages.Missed();", "InstallHooks();");

        var all = Directory.GetFiles(Src(), "*.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetRelativePath(Src(), f).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .Select(f => Code(File.ReadAllText(f))).ToList();
        int Count(string pattern) => all.Sum(t => Regex.Matches(t, pattern).Count);
        Assert.Equal(1, Count(@"_ages\.Arrived\("));
        Assert.Equal(1, Count(@"_ages\.ListOpen\("));
        Assert.Equal(1, Count(@"_ages\.Missed\("));
        Assert.Equal(1, Count(@"\bNoteShownForRestore\(hwnd\)"));
    }
}
