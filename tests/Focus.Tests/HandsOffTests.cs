using FocusApp;
using Xunit;

namespace Focus.Tests;

public class HandsOffTests
{
    [Fact]
    public void AnUnknownNameCountsOnlyWhereAskedAndOnlyWithAList()
    {
        var list = new HandsOffList(["game.exe"]);
        Assert.True(list.MatchesOrUnknown(null));
        Assert.True(list.MatchesOrUnknown("Game.exe"));
        Assert.False(list.MatchesOrUnknown("notepad.exe"));
        Assert.False(list.Matches(null));
        Assert.False(new HandsOffList([]).MatchesOrUnknown(null));
    }

    [Theory]
    [InlineData("MapleStory", "MapleStory.exe")]
    [InlineData("  \"C:\\Nexon\\Maple\\MapleStory.exe\" ", "MapleStory.exe")]
    [InlineData("BlackCipher64.aes", "BlackCipher64.aes")]
    [InlineData("C:/Games/vgc.exe", "vgc.exe")]
    [InlineData("   ", "")]
    [InlineData("C:\\Games\\", "")]
    public void Entry_keeps_the_file_name_with_an_extension(string typed, string entry) =>
        Assert.Equal(entry, HandsOffList.Entry(typed));

    [Theory]
    [InlineData("MapleStory.exe", true)]
    [InlineData("maplestory.EXE", true)]
    [InlineData("BlackCipher64.aes", true)]
    [InlineData("BlackCipher64.exe", false)]
    [InlineData("EasyAntiCheat_EOS.exe", true)]
    [InlineData("EasyAntiCheat.exe", true)]
    [InlineData("EasyAntiCheat_EOS.dll", false)]
    [InlineData("MapleStoryHelper.exe", false)]
    [InlineData("notepad.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Defaults_match_on_the_exe_name(string? exe, bool listed) =>
        Assert.Equal(listed, new HandsOffList().Matches(exe));

    [Theory]
    [InlineData("a*c", "abc", true)]
    [InlineData("a*c", "ac", true)]
    [InlineData("a*c", "abcd", false)]
    [InlineData("*", "anything", true)]
    [InlineData("*.aes", "BlackCipher.aes", true)]
    [InlineData("a**b", "axxb", true)]
    [InlineData("abc", "ab", false)]
    public void Glob_star_matches_any_run(string pattern, string text, bool match) =>
        Assert.Equal(match, HandsOffList.Glob(pattern, text));

    [Fact]
    public void Add_and_Remove_keep_one_entry_per_app_and_raise_Changed()
    {
        var list = new HandsOffList([]);
        var changes = 0;
        list.Changed += () => changes++;
        Assert.True(list.Add("game"));
        Assert.False(list.Add("GAME.exe"));
        Assert.Equal(["game.exe"], list.Entries);
        Assert.True(list.Matches("Game.exe"));
        Assert.True(list.Remove("Game"));
        Assert.False(list.Remove("Game"));
        Assert.Empty(list.Entries);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void A_late_read_keeps_this_runs_adds_and_removes_on_top_of_the_file()
    {
        // This run started from the defaults (the file couldn't be read), then changed two entries.
        var run = new HandsOffList();
        run.Remove("vgc.exe");
        run.Add("mygame.exe");
        // The file: the user had removed BEService earlier and added another game.
        var file = HandsOffList.Defaults.Where(d => d != "BEService.exe").Append("other.exe").ToList();
        var n = run.Merge(file);
        Assert.False(run.Matches("vgc.exe"));      // removed this run
        Assert.True(run.Matches("mygame.exe"));    // added this run
        Assert.True(run.Matches("other.exe"));     // from the file
        Assert.False(run.Matches("BEService.exe")); // removed in the file, untouched this run
        Assert.True(run.Matches("MapleStory.exe"));
        Assert.Equal(2, n); // BEService went, other.exe came
    }

    [Fact]
    public void A_late_read_of_an_empty_list_empties_it_but_this_runs_add()
    {
        var run = new HandsOffList();
        run.Add("mine.exe");
        run.Merge([]);
        Assert.Equal(["mine.exe"], run.Entries);
    }

    sealed class Clock { public long Now; }

    static (ExeNameCache Cache, Clock Clock, Dictionary<uint, string> Procs) Cache()
    {
        var procs = new Dictionary<uint, string> { [10] = "notepad.exe" };
        var clock = new Clock { Now = 1000 };
        return (new ExeNameCache(() => new Dictionary<uint, string>(procs), () => clock.Now), clock, procs);
    }

    [Fact]
    public void Cache_takes_one_snapshot_for_lookups_within_its_age()
    {
        var (cache, clock, _) = Cache();
        Assert.Equal("notepad.exe", cache.Of(10));
        clock.Now += 999;
        Assert.Equal("notepad.exe", cache.Of(10));
        Assert.Equal(1, cache.Snapshots);
        clock.Now += 1;
        cache.Of(10);
        Assert.Equal(2, cache.Snapshots);
    }

    [Fact]
    public void Cache_reads_a_reused_pid_anew_once_the_snapshot_is_older_than_asked()
    {
        var (cache, clock, procs) = Cache();
        cache.Of(10);
        procs[10] = "MapleStory.exe"; // notepad quit, the game got its pid
        clock.Now += 200;
        Assert.Equal("notepad.exe", cache.Of(10)); // within MaxAgeMs: the old name
        clock.Now += 50;
        Assert.Equal("MapleStory.exe", cache.Of(10, ExeNameCache.NewWindowAgeMs)); // a new window's check
    }

    [Fact]
    public void Cache_reads_a_new_pid_at_once_and_a_missing_one_at_most_every_gap()
    {
        var (cache, clock, procs) = Cache();
        cache.Of(10);
        procs[20] = "vgc.exe";
        clock.Now += 5;
        Assert.Equal("vgc.exe", cache.Of(20)); // a process newer than the snapshot
        Assert.Null(cache.Of(30)); // no such process: looked for once...
        clock.Now += 50;
        Assert.Null(cache.Of(30)); // ...not again within MissGapMs
        Assert.Equal(3, cache.Snapshots);
        clock.Now += 50;
        Assert.Null(cache.Of(30));
        Assert.Equal(4, cache.Snapshots);
        Assert.Null(cache.Of(0)); // never a lookup for pid 0
        Assert.Equal(4, cache.Snapshots);
    }

    [Fact]
    public void HandsOff_PidOrUnknown_IsFailClosedAndGatesNativeProcessOpens()
    {
        var handsOff = SourceText.Read("HandsOff.cs");
        Assert.Contains("public static bool PidOrUnknown(uint pid, long maxAgeMs = ExeNameCache.MaxAgeMs) =>", handsOff);
        Assert.Contains("pid != 0 && pid != Environment.ProcessId && List.Any && List.MatchesOrUnknown(Names.Of(pid, maxAgeMs));", handsOff);

        var native = SourceText.Read("Native.cs");
        Assert.Contains("public static long GetProcessStartTime(uint pid) => HandsOff.PidOrUnknown(pid) ? 0 : StartTime(pid);", native);

        var isElevated = SourceText.Body(native, "public static bool IsElevated(uint pid)");
        var elevGate = isElevated.IndexOf("if (HandsOff.PidOrUnknown(pid)) return true;", StringComparison.Ordinal);
        var elevOpen = isElevated.IndexOf("OpenProcess(", StringComparison.Ordinal);
        Assert.True(elevGate > 0 && elevGate < elevOpen, "IsElevated must gate OpenProcess with PidOrUnknown");
        Assert.DoesNotContain("HandsOff.Pid(", isElevated);

        var integrity = SourceText.Body(native, "public static int? IntegrityLevel(uint pid)");
        var intGate = integrity.IndexOf("if (HandsOff.PidOrUnknown(pid)) return null;", StringComparison.Ordinal);
        var intOpen = integrity.IndexOf("OpenProcess(", StringComparison.Ordinal);
        Assert.True(intGate > 0 && intGate < intOpen, "IntegrityLevel must gate OpenProcess with PidOrUnknown");
        Assert.DoesNotContain("HandsOff.Pid(", integrity);
    }

    [Fact]
    public void WindowGuard_EnsureUnowned_GatesHandsOffBeforeCheckingOwner()
    {
        var guard = SourceText.Read("WindowGuard.cs");
        var ensure = SourceText.Body(guard, "static List<IntPtr> EnsureUnowned(");
        var sweep = ensure[ensure.IndexOf("Native.EnumWindows(", StringComparison.Ordinal)..];
        var gate = sweep.IndexOf("if (pid == OurPid || HandsOff.Pid(pid) || known.Contains(h.ToInt64())) return true;", StringComparison.Ordinal);
        var ours = sweep.IndexOf("Ours(h)", StringComparison.Ordinal);
        Assert.True(gate > 0 && gate < ours, "EnsureUnowned EnumWindows sweep must check HandsOff.Pid(pid) before Ours(h)");
    }

    [Fact]
    public void WindowGuard_CrashRecovery_PreservesUnverifiableIdentityWithoutTouchingWindow()
    {
        var guard = SourceText.Read("WindowGuard.cs");
        var checkId = SourceText.Body(guard, "internal WindowIdentity CheckIdentity()");
        Assert.Contains("if (!Native.IsWindow(h) || Native.GetPid(h) != Pid) return WindowIdentity.Different;", checkId);
        Assert.Contains("var start = Native.StartTimeToUndo(Pid);", checkId);
        Assert.Contains("return start == 0 && ProcessStart != 0 ? WindowIdentity.Unverifiable : WindowIdentity.Different;", checkId);

        var giveBack = SourceText.Body(guard, "static (List<AttachedWindow> Failed, List<AttachedWindow> CropLeft, int Given) GiveBackRecords(");
        var unv = giveBack.IndexOf("if (identity == AttachedWindow.WindowIdentity.Unverifiable)", StringComparison.Ordinal);
        var clearCrop = giveBack.IndexOf("w.ClearCrop()", StringComparison.Ordinal);
        var release = giveBack.IndexOf("w.Release()", StringComparison.Ordinal);
        Assert.True(unv > 0 && unv < clearCrop && unv < release);
        Assert.Contains("giveBackFailed.Add(w);", giveBack[unv..clearCrop]);

        // Startup pruning & hidden-admin orphan resolution must also preserve Unverifiable records without discarding or touching them.
        var notOrphan = guard[guard.IndexOf("static string? NotOrphan(AttachedWindow w)", StringComparison.Ordinal)..guard.IndexOf("static string? NotOrphanState(", StringComparison.Ordinal)];
        Assert.Contains("w.CheckIdentity()", notOrphan);
        Assert.Contains("AttachedWindow.WindowIdentity.Unverifiable => null", notOrphan);
        Assert.DoesNotContain("StillSameWindow()", notOrphan);

        var prune = SourceText.Body(guard, "public static int PruneHiddenAdmin()");
        Assert.Contains("var identity = w.CheckIdentity();", prune);
        Assert.Contains("if (identity == AttachedWindow.WindowIdentity.Unverifiable) continue;", prune);

        var helper = SourceText.Read("ViewManager.Helper.cs");
        var showOrphans = SourceText.Body(helper, "async Task ShowOrphans(HelperClient c)");
        var showUnv = showOrphans.IndexOf("if (identity == AttachedWindow.WindowIdentity.Unverifiable)", StringComparison.Ordinal);
        var callShowOrphan = showOrphans.IndexOf("HelperOp.ShowOrphan", StringComparison.Ordinal);
        Assert.Contains("var identity = w.CheckIdentity();", showOrphans);
        Assert.True(showUnv > 0 && showUnv < callShowOrphan);
        Assert.DoesNotContain("StillSameWindow()", showOrphans);
    }

    [Fact]
    public void ViewOverlay_SubscribesAndUnsubscribesHandsOffChanged()
    {
        var overlay = SourceText.Read("ViewOverlay.xaml.cs");
        var ctor = SourceText.Body(overlay, "public ViewOverlay(ViewManager views)");
        Assert.Contains("Settings.Current.HandsOffApps.Changed += CheckSoon;", ctor);
        Assert.Contains("Settings.Current.HandsOffApps.Changed -= CheckSoon;", ctor);
    }
}
