using System.Text.Json;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Sweep 2 (new windows, restore, Hands off, Outlook): findings 1-5.
public class SweepTwoRestoreTests
{
    // ── 1. A failed audio ask is unknown, never "nothing plays" ──

    [Fact]
    public void AnAudioAnswerWithEveryEndpointFailedThrowsInsteadOfComingBackEmpty()
    {
        var pids = new HashSet<uint> { 7 };
        Assert.Same(pids, PerfRules.AudioAnswer(pids, 0, 2));
        Assert.Same(pids, PerfRules.AudioAnswer(pids, 0, 0)); // no endpoint at all: nothing plays
        Assert.Throws<AudioAskFailed>(() => PerfRules.AudioAnswer(pids, 1, 1));
        Assert.Throws<AudioAskFailed>(() => PerfRules.AudioAnswer([], 2, 2));
        // One bad endpoint among working ones is skipped, so it can't turn efficiency mode off (sweep 3, 2).
        Assert.Same(pids, PerfRules.AudioAnswer(pids, 1, 3));
        // ...but that partial answer only lifts: nothing new is throttled on it (review-296 S1).
        Assert.True(PerfRules.AudioMayThrottle(0));
        Assert.False(PerfRules.AudioMayThrottle(1));
        var eff = SourceText.Read("Efficiency.cs");
        var partial = eff[eff.IndexOf("LiftPlaying(pids);", StringComparison.Ordinal)..];
        partial = partial[..partial.IndexOf("TaskScheduler.Default", StringComparison.Ordinal)];
        Assert.Contains("if (!PerfRules.AudioMayThrottle(failed))", partial);
        Assert.Contains("Environment.TickCount64, liftAll: false);\n                return;", partial);
        // Only a whole answer is kept to throttle on, and it ends any retry wait (review-296 N1).
        Assert.Contains("(_audio, _audioAskedAt, _audioRetryAt) = (pids, now, long.MinValue);", partial);
    }

    [Fact]
    public void AFailedOrHungAudioAskWaitsBeforeTheNextAndBacksOffWaitingProcesses()
    {
        Assert.Equal(30_000, PerfRules.AudioRetryMs);
        Assert.False(PerfRules.AudioAskTimedOut(1_000, 1_000 + PerfRules.AudioAskTimeoutMs - 1));
        Assert.True(PerfRules.AudioAskTimedOut(1_000, 1_000 + PerfRules.AudioAskTimeoutMs));
        var eff = SourceText.Read("Efficiency.cs");
        var audio = SourceText.Body(eff, "static HashSet<uint>? Audio(");
        Assert.Contains("AudioFailed(\"no answer in time\", now, liftAll: true);", audio); // a hung ask lifts every throttled one
        Assert.Contains("if (now < _audioRetryAt ||", audio);
        Assert.Contains("if (AudioFailing(now)) HiddenSince[pid] = hidden with { Since = now, Busy = hidden.Busy + 1 };", eff);
    }

    [Fact]
    public void AudioFailuresReachEfficiencysFailedBranch()
    {
        var code = SourceText.Read("AudioSessions.cs");
        var ask = SourceText.Body(code, "public static HashSet<uint> ActivePids(");
        Assert.Contains("catch (Exception ex) { LogFailure(ex); throw; }", ask);
        Assert.Contains("if (!AddDevice(devices, i, pids)) failed++;", ask);
        Assert.Contains("PerfRules.AudioAnswer(pids, failed, total);", ask);
        Assert.DoesNotContain("!= 0) continue;", ask); // a failed endpoint list isn't skipped
        var device = SourceText.Body(code, "static bool AddDevice(");
        Assert.Contains("catch (Exception ex) { LogFailure(ex); return false; }", device);
        // Efficiency keeps the last answer when the ask faults (review-291 S4).
        Assert.Contains("if (!t.IsCompletedSuccessfully)", SourceText.Read("Efficiency.cs"));
    }

    // ── 2. Start on a greyed tab waits for its window: the same-app path leaves it alone ──

    static (string, string?, bool, bool) T(string app, bool opening, string? cls = "Chrome_WidgetWin_1", bool listed = false) =>
        (app, cls, opening, listed);

    [Fact]
    public void StartingIsAnyOpeningTabOfTheSameApp()
    {
        Assert.True(RestoreWait.Starting([T("brave", true)], "Brave"));
        Assert.True(RestoreWait.Starting([T("brave", true, cls: "Other")], "brave")); // whatever its class
        Assert.False(RestoreWait.Starting([T("brave", false)], "brave")); // greyed, but Start isn't running
        Assert.False(RestoreWait.Starting([T("code", true)], "brave"));
        Assert.False(RestoreWait.Starting([], "brave"));
        // Wants agrees on every Opening tab, watching or not.
        Assert.True(RestoreWait.Wants([T("brave", true)], "brave", false, () => true, () => "x"));
    }

    [Fact]
    public void OnlyAnAppTabsStartBlocksTheSameAppPath()
    {
        // A greyed Outlook email tab waiting on Outlook (no class: not an app tab) never refuses a compose window (sweep 3, 4).
        Assert.False(RestoreWait.AppStarting([T("outlook", true, cls: null)], "outlook"));
        Assert.True(RestoreWait.AppStarting([T("outlook", true, cls: null), T("outlook", true, cls: "rctrl_renwnd32")], "outlook"));
        Assert.True(RestoreWait.AppStarting([T("brave", true)], "brave"));
        Assert.False(RestoreWait.AppStarting([T("brave", false)], "brave"));
        Assert.Contains("bool StartWaits(string process) => RestoreWait.AppStarting(WaitingTabs(), process);",
            SourceText.Read("ViewManager.NewWindows.cs"));
    }

    [Fact]
    public void TheSameAppPathAsksStartBeforePickingAView()
    {
        var join = SourceText.Body(SourceText.Read("ViewManager.NewWindows.cs"), "async void JoinLater(");
        var wait = join.IndexOf("StartWaits(", StringComparison.Ordinal);
        Assert.True(wait > join.IndexOf("CanJoin(hwnd, b.Pid", StringComparison.Ordinal));
        Assert.True(wait < join.IndexOf("PickView(b)", StringComparison.Ordinal));
    }

    // ── 3. nexon_client.exe is a default, and a saved list gets it once ──

    [Fact]
    public void NexonClientIsADefault()
    {
        Assert.Contains("nexon_client.exe", HandsOffList.Defaults);
        Assert.True(new HandsOffList().Matches("NEXON_CLIENT.EXE"));
    }

    [Fact]
    public void ASavedListWithoutTheNewDefaultGetsItOnce()
    {
        var old = Settings.Parse("""{ "HandsOffApps": ["MapleStory.exe", "mygame.exe"] }""");
        Assert.True(old.HandsOffApps.Matches("nexon_client.exe"));
        Assert.True(old.HandsOffApps.Matches("mygame.exe"));
        Assert.Equal(HandsOffList.DefaultsVersion, old.HandsOffDefaults);

        // Removed by the user and saved: it stays out.
        old.HandsOffApps.Remove("nexon_client.exe");
        var again = Settings.Parse(JsonSerializer.Serialize(old));
        Assert.False(again.HandsOffApps.Matches("nexon_client.exe"));
        Assert.True(again.HandsOffApps.Matches("mygame.exe"));

        // An empty saved list gets it too; a file without any list starts from the defaults.
        Assert.Equal(["nexon_client.exe"], Settings.Parse("""{ "HandsOffApps": [] }""").HandsOffApps.Entries);
        Assert.Equal(HandsOffList.Defaults, Settings.Parse("{}").HandsOffApps.Entries);
    }

    [Fact]
    public void AddNewDefaultsAddsOnlyWhatTheListHasntSeen()
    {
        var list = new HandsOffList(["a.exe"]);
        Assert.Equal(0, list.AddNewDefaults(HandsOffList.DefaultsVersion));
        Assert.False(list.Matches("nexon_client.exe"));
        Assert.Equal(1, list.AddNewDefaults(0));
        Assert.True(list.Matches("nexon_client.exe"));
        Assert.Equal(0, list.AddNewDefaults(0)); // already there
    }

    // ── 4. A Hands off window is asked nothing past its pid ──

    [Theory]
    [InlineData("ViewManager.NewWindows.cs", "void NoteShownByOther(", "var pid = Native.GetPid(hwnd);\n        if (HandsOff.Pid(pid, ExeNameCache.NewWindowAgeMs)) return;")]
    [InlineData("ViewManager.SortRules.cs", "void NoteShownForRule(", "var pid = Native.GetPid(hwnd);\n        if (HandsOff.Pid(pid, ExeNameCache.NewWindowAgeMs)) return;")]
    [InlineData("ViewManager.NewWindows.cs", "async void JoinLater(", "if (HandsOff.Pid(b.Pid)) { _born.Remove(hwnd); _cross.Refused(hwnd); return; }")]
    public void HandsOffComesBeforeAnyOtherReadOfTheWindow(string file, string method, string check)
    {
        var body = SourceText.Body(SourceText.Read(file), method);
        var at = body.IndexOf(check, StringComparison.Ordinal);
        Assert.True(at >= 0, "no check in " + method);
        var before = body[..at];
        foreach (var read in new[] { "GetWindowLongPtr", "GW_OWNER", "GetClass", "GetTitle", "GetProcessName", "IsCloaked", "GetWindowRect", "IsWindowVisible" })
            Assert.DoesNotContain(read, before);
    }

    [Fact]
    public void AFailedAudioAskLetsEveryThrottledProcessGo()
    {
        var eff = SourceText.Read("Efficiency.cs");
        var failed = eff[eff.IndexOf("if (!t.IsCompletedSuccessfully)", StringComparison.Ordinal)..];
        failed = failed[..failed.IndexOf("return;", StringComparison.Ordinal)];
        Assert.Contains("AudioFailed(t.Exception?.GetBaseException().Message, Environment.TickCount64, liftAll: true);", failed);
        var body = SourceText.Body(eff, "static void AudioFailed(");
        Assert.Contains("if (liftAll) foreach (var pid in Throttled.Keys.ToList()) InUse(pid, ", body);
        Assert.Contains("_audioRetryAt = now + PerfRules.AudioRetryMs;", body); // sweep 3, 2: no ask every tick
    }

    [Fact]
    public void ANewerBuildsDefaultsVersionIsKept()
    {
        var s = Settings.Parse("""{ "HandsOffApps": ["a.exe"], "HandsOffDefaults": 5 }""");
        Assert.Equal(5, s.HandsOffDefaults);
        Assert.False(s.HandsOffApps.Matches("nexon_client.exe"));
        Assert.Equal(HandsOffList.DefaultsVersion, Settings.Parse("{}").HandsOffDefaults);
    }

    // ── 5. A slow Outlook open says so after 15 s, but is never given up (review-293 M1, S1) ──

    [Fact]
    public void ASlowOutlookOpenIsToldButStillJoins()
    {
        var mail = SourceText.Read("ViewManager.Outlook.cs");
        Assert.Contains("const int OpenLimitMs = 15_000;", mail);
        var within = SourceText.Body(mail, "static async Task<IntPtr> OpenTellingIfSlow(");
        Assert.Contains("if (await Task.WhenAny(open, Task.Delay(OpenLimitMs)) != open) slow();", within);
        Assert.Contains("return await open;", within); // never dropped: its window joins when Outlook answers
        var click = SourceText.Body(mail, "async Task OpenMailAsync(");
        Assert.Contains("ShowToast(NotAnswering)", click);
        Assert.Contains("if (_slowOpens.Contains(mail.EntryId)) HostWindowOf(ws)?.ShowToast(NotAnswering);", click); // no second open
        Assert.Contains("AddWindow(", click[click.IndexOf("OpenTellingIfSlow(", StringComparison.Ordinal)..]);
        Assert.Contains("finally { _opening.Remove(mail.EntryId); _slowOpens.Remove(mail.EntryId); }", click);
        var reopen = SourceText.Body(SourceText.Read("ViewManager.Restore.cs"), "async Task<IntPtr> OpenEmail(");
        Assert.Contains("hwnd = await OpenTellingIfSlow(svc, tab.EntryId!, tab.StoreId!, ", reopen);
        Assert.Contains("ShowToast(NotAnswering)", reopen);
        foreach (var f in Directory.GetFiles(Path.Combine(SrcDir(), ""), "ViewManager*.cs"))
            Assert.Equal(f.EndsWith("ViewManager.Outlook.cs") ? 1 : 0, SourceText.StripComments(File.ReadAllText(f)).Split(".OpenAsync(").Length - 1);
    }

    static string SrcDir([System.Runtime.CompilerServices.CallerFilePath] string me = "") =>
        Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");
}
