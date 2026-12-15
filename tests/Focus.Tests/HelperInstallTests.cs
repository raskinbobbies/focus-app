using System.Buffers.Binary;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// The admin helper's install chain and its Hands off list (FocusHelper-6 on).
public class HelperInstallTests
{
    /// The elevated install runs this cmd line as it is: any change to it is a security change, so it is pinned
    /// here whole and must be reviewed as one (docs/ELEVATED_APPS.md, "Install, update and uninstall").
    [Fact]
    public void InstallChainIsPinned()
    {
        var dir = HelperInstall.InstallDir;
        var sys = Environment.SystemDirectory;
        var pin = new string('A', 64);
        var src = @"C:\Builds\Focus (27s)\FocusHelper.exe";
        var (dst, staged, sums) = ($"\"{dir}\\FocusHelper.exe\"", $"\"{dir}\\FocusHelper.exe.new\"", $"\"{dir}\\FocusHelper.sha256.new\"");
        var streams = $"\"{dir}\\FocusHelper.streams.new\"";
        var expected = $"/D /V:OFF /C mkdir \"{dir}\" 2>nul"
            + $" & (copy /B /Y \"{src}\" {staged} >nul || (del /F /Q {staged} 2>nul & exit 2))"
            + $" & (\"{sys}\\certutil.exe\" -hashfile {staged} SHA256 >{sums} && \"{sys}\\findstr.exe\" /X /I /C:{pin} {sums} >nul"
            + $" || (del /F /Q {staged} 2>nul & del /F /Q {sums} 2>nul & exit 3))"
            + $" & del /F /Q {sums}"
            + $" & dir /R {staged} >{streams}"
            + $" & (\"{sys}\\findstr.exe\" /L /C::$DATA {streams} >nul && (del /F /Q {staged} 2>nul & del /F /Q {streams} 2>nul & exit 5))"
            + $" & del /F /Q {streams}"
            + $" & (move /Y {staged} {dst} >nul || (del /F /Q {staged} 2>nul & exit 4))";
        Assert.Equal(expected, HelperInstall.InstallChain(src, pin));
        Assert.Equal((2, 3, 4, 5), (HelperInstall.InstallCopyFailed, HelperInstall.InstallBadHash, HelperInstall.InstallMoveFailed, HelperInstall.InstallExtraStream));
    }

    /// A build extracted by Explorer carries Zone.Identifier: Install says it is blocked and how to unblock it, not
    /// that it doesn't match. Any other stream is named, with the line that removes it, when it is plain enough to
    /// quote; otherwise how to list it.
    [Fact]
    public void StreamWhySaysHowToUnblock()
    {
        const string file = @"C:\Builds\Focus\FocusHelper.exe";
        Assert.Contains("Unblock", HelperInstall.StreamWhy(":Zone.Identifier:$DATA", file));
        Assert.Contains("Unblock", HelperInstall.StreamWhy(":zone.identifier:$DATA", file));
        Assert.DoesNotContain("match", HelperInstall.StreamWhy(":Zone.Identifier:$DATA", file));
        var av = HelperInstall.StreamWhy(":com.dropbox.attrs:$DATA", file);
        Assert.DoesNotContain("Unblock", av);
        Assert.Contains($"Remove-Item -LiteralPath \"{file}\" -Stream \"com.dropbox.attrs\"", av);
        var odd = HelperInstall.StreamWhy(":a\"; del x:$DATA", file);
        Assert.DoesNotContain("del x", odd);
        Assert.Contains("-Stream *", odd);
        Assert.Contains("-Stream *", HelperInstall.StreamWhy("(streams unreadable)", file));
    }

    /// No pipe (cmd starts its sides through %COMSPEC%) and nothing cmd expands.
    [Fact]
    public void InstallChainHasNoPipeOrExpansion()
    {
        var chain = HelperInstall.InstallChain(@"C:\Builds\Focus\FocusHelper.exe", new string('0', 64));
        Assert.DoesNotContain("|", chain.Replace("||", ""));
        Assert.DoesNotContain("%", chain);
        Assert.DoesNotContain("!", chain);
        Assert.DoesNotContain("^", chain);
    }

    [Theory]
    [InlineData("MapleStory.exe", "maplestory.EXE")]
    [InlineData("EasyAntiCheat*.exe", "EasyAntiCheat_EOS.exe")]
    [InlineData("EasyAntiCheat*.exe", "EasyAntiCheat.exe")]
    [InlineData("BlackCipher64.aes", "BlackCipher64.aes")]
    [InlineData("*", "anything.exe")]
    [InlineData("Maple*.exe", "MapleStory.exe.bak")]
    [InlineData("MapleStory.exe", "MapleStory.ex")]
    [InlineData("a*b*c", "aXbYc")]
    [InlineData("a*b*c", "aXcYb")]
    public void HelperMatchesLikeFocus(string pattern, string exe) =>
        Assert.Equal(HandsOffList.Glob(pattern, exe), FocusHelper.HandsOff.Glob(pattern, exe));

    /// What the helper's Find, AdoptCheck (re-own of a held window), drag start and WhyNot all ask. An exe name that
    /// can't be read counts as listed while the list isn't empty, with its own reason.
    [Fact]
    public void HelperWhySaysWhichReason()
    {
        try
        {
            FocusHelper.HandsOff.Set([]);
            Assert.Null(FocusHelper.HandsOff.Why(null));
            Assert.Null(FocusHelper.HandsOff.Why("MapleStory.exe"));
            FocusHelper.HandsOff.Set(["MapleStory.exe", "EasyAntiCheat*.exe"]);
            Assert.Equal("on the Hands off list", FocusHelper.HandsOff.Why("maplestory.exe"));
            Assert.Equal("on the Hands off list", FocusHelper.HandsOff.Why("EasyAntiCheat_EOS.exe"));
            Assert.Equal("exe name unreadable, treated as hands off", FocusHelper.HandsOff.Why(null));
            Assert.Null(FocusHelper.HandsOff.Why("ExitLag.exe"));
        }
        finally { FocusHelper.HandsOff.Set([]); }
    }

    /// A strip setup with one target, then the list as Focus encodes it.
    static byte[] Setup(IReadOnlyList<string> names, out List<string> unsent, bool asSent = false)
    {
        var list = asSent ? HelperClient.HandsOffSetup(names, out unsent) : HelperClient.HandsOffPayload(names, out unsent);
        var m = new byte[40 + 20 + 72 + list.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(m, 13); // StripSetup
        BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(28), 1); // b: one target
        var t = m.AsSpan(60);
        BinaryPrimitives.WriteUInt16LittleEndian(t[4..], 1); // "+"
        BinaryPrimitives.WriteUInt16LittleEndian(t[6..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(t[8..], 'N');
        list.CopyTo(m, 60 + 72);
        return m;
    }

    static FocusHelper.StripSetup? Parse(byte[] m, out string? why)
    {
        Assert.True(FocusHelper.Request.TryParse(m, out var r));
        return FocusHelper.StripSetup.Parse(r, m, out why);
    }

    [Fact]
    public void HelperReadsTheListFocusSends()
    {
        string[] names = [.. HandsOffList.Defaults, "Ünïcode.exe"];
        var s = Parse(Setup(names, out var unsent), out var why);
        Assert.Null(why);
        Assert.Empty(unsent);
        Assert.Equal(names, s!.HandsOff);
    }

    [Fact]
    public void FocusLeavesOutNamesTheHelperWouldRefuse()
    {
        var tooLong = new string('x', 60) + ".exe";
        string[] names = ["ok.exe", tooLong, @"C:\Games\x.exe", "a\u200Eb.exe", "tab\t.exe"];
        var s = Parse(Setup(names, out var unsent), out var why);
        Assert.Null(why);
        Assert.Equal(["ok.exe"], s!.HandsOff);
        Assert.Equal(names[1..], unsent);
    }

    [Fact]
    public void FocusSendsAtMost64Names()
    {
        var names = Enumerable.Range(0, 70).Select(i => $"game{i}.exe").ToList();
        var m = Setup(names, out var unsent);
        Assert.True(m.Length <= FocusHelper.Request.MaxMessage);
        var s = Parse(m, out _);
        Assert.Equal(64, s!.HandsOff.Length);
        Assert.Equal(6, unsent.Count);
    }

    [Fact]
    public void HelperRefusesAPathInTheList()
    {
        var m = Setup(["ok.exe"], out _);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(60 + 72 + 4 + 2), '\\');
        Assert.Null(Parse(m, out var why));
        Assert.Equal("hands off 0 name", why);
    }

    [Fact]
    public void HelperRefusesAListOfTheWrongSize()
    {
        var m = Setup(["a.exe", "b.exe"], out _);
        Assert.Null(Parse(m[..^1], out var why));
        Assert.Equal("hands off size", why);
    }

    /// One entry Focus can't send (here a path) must not leave the app it names unprotected: the helper gets "*"
    /// alone, so it leaves every app alone (follows no drag, opens no process) until the entry is fixed.
    [Fact]
    public void AnUnsentEntryMakesTheHelperLeaveEveryAppAlone()
    {
        string[] names = ["ok.exe", @"C:\Games\MapleStory.exe"];
        var s = Parse(Setup(names, out var unsent, asSent: true), out var why);
        Assert.Null(why);
        Assert.Equal(["*"], s!.HandsOff);
        Assert.Equal(names[1..], unsent);
        FocusHelper.HandsOff.Set(s.HandsOff);
        Assert.Equal("on the Hands off list", FocusHelper.HandsOff.Why("MapleStory.exe"));
        Assert.Equal("on the Hands off list", FocusHelper.HandsOff.Why("notepad.exe"));
        // All sendable: sent as they are.
        Assert.Equal(["ok.exe"], Parse(Setup(["ok.exe"], out var none, asSent: true), out _)!.HandsOff);
        Assert.Empty(none);
        FocusHelper.HandsOff.Set([]);
    }

    /// The install folder may hold only the helper, its held records' folder and the install chain's staging files:
    /// anything else (a planted bcrypt.dll, say) makes it Unsafe, since the exe loads such DLLs from its own folder.
    [Fact]
    public void InstallFolderHoldsOnlyTheHelper()
    {
        Assert.Null(HelperInstall.Stray([]));
        Assert.Null(HelperInstall.Stray([("FocusHelper.exe", false), ("held", true)]));
        Assert.Null(HelperInstall.Stray([("focushelper.EXE", false), ("HELD", true), ("FocusHelper.exe.new", false), ("FocusHelper.sha256.new", false), ("FocusHelper.streams.new", false)]));
        Assert.Equal("bcrypt.dll", HelperInstall.Stray([("FocusHelper.exe", false), ("bcrypt.dll", false)]));
        Assert.Equal("api-ms-win-crt-runtime-l1-1-0.dll", HelperInstall.Stray([("api-ms-win-crt-runtime-l1-1-0.dll", false)]));
        Assert.Equal("held", HelperInstall.Stray([("held", false)])); // a file where the records' folder goes
        Assert.Equal("FocusHelper.exe", HelperInstall.Stray([("FocusHelper.exe", true)])); // a folder of that name
        Assert.Equal("FocusHelper.exe.local", HelperInstall.Stray([("FocusHelper.exe.local", true)])); // DLL redirection
    }

    /// Focus stops naming a window to the helper only on a reply that says the helper let it go (or never had it):
    /// a give-back that timed out leaves it held, so it can be sent again.
    [Theory]
    [InlineData(HelperOp.Release, HelperStatus.Ok, true)]
    [InlineData(HelperOp.ReleaseHidden, HelperStatus.Ok, true)]
    [InlineData(HelperOp.ReleaseAll, HelperStatus.Ok, true)]
    [InlineData(HelperOp.Release, HelperStatus.Dead, false)]
    [InlineData(HelperOp.Release, HelperStatus.Unsent, false)]
    [InlineData(HelperOp.Release, HelperStatus.Refused, false)]
    [InlineData(HelperOp.Release, HelperStatus.Failed, false)]
    [InlineData(HelperOp.ReleaseAll, HelperStatus.Dead, false)]
    [InlineData(HelperOp.Release, HelperStatus.NotAdopted, true)]
    [InlineData(HelperOp.Rehost, HelperStatus.Gone, true)]
    [InlineData(HelperOp.Adopt, HelperStatus.Ok, false)]
    [InlineData(HelperOp.Reclaim, HelperStatus.Ok, false)]
    internal void HeldEndsOnlyOnAReply(HelperOp op, HelperStatus s, bool ends) => Assert.Equal(ends, HelperClient.EndsHeld(op, s));

    static string Source(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine([dir.FullName, .. parts]);
            if (File.Exists(path)) return File.ReadAllText(path).ReplaceLineEndings("\n");
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }

    /// Sweep 2 #1: every helper bump leaves the installed copy Mismatched, and Install overwrites it, so a drop
    /// offers Update (one prompt), never Remove (two prompts and a third drop).
    [Theory]
    [InlineData(HelperInstall.State.NotInstalled, "Install")]
    [InlineData(HelperInstall.State.Mismatch, "Update")]
    [InlineData(HelperInstall.State.Installed, "Start")]
    [InlineData(HelperInstall.State.Unsafe, null)]
    [InlineData(HelperInstall.State.NoPin, null)]
    internal void DropOffersUpdateNotRemove(HelperInstall.State s, string? action)
    {
        Assert.Equal(action, HelperInstall.DropAction(s));
        Assert.DoesNotContain("Remove", HelperInstall.MismatchText);
        var drop = Source("src", "Focus", "Helper", "AdminHelper.cs");
        var mismatch = drop[drop.IndexOf("case State.Mismatch:", StringComparison.Ordinal)..drop.IndexOf("case State.Unsafe:", StringComparison.Ordinal)];
        Assert.Contains("DropAction(State.Mismatch)", mismatch);
        Assert.Contains("await Install(owner)", mismatch);
        Assert.DoesNotContain("Remove(", mismatch);
    }

    /// Sweep 2 #2: admin windows an earlier session left hidden have no taskbar button. With an older helper (or
    /// none), Focus offers to update (install) it, then shows them; only Unsafe and NoPin point elsewhere.
    [Theory]
    [InlineData(HelperInstall.State.NotInstalled, "Install helper")]
    [InlineData(HelperInstall.State.Mismatch, "Update helper")]
    [InlineData(HelperInstall.State.Installed, null)]
    [InlineData(HelperInstall.State.Unsafe, null)]
    [InlineData(HelperInstall.State.NoPin, null)]
    internal void HiddenWindowsOfferTheUpdateFirst(HelperInstall.State s, string? action)
    {
        Assert.Equal(action, HelperInstall.OrphanInstallAction(s));
        var offer = Source("src", "Focus", "ViewManager.Helper.cs");
        var at = offer.IndexOf("HelperInstall.OrphanInstallAction(state) is { } action", StringComparison.Ordinal);
        Assert.True(at > 0);
        var body = offer[at..offer.IndexOf("tray icon or the taskbar", at, StringComparison.Ordinal)];
        Assert.True(body.IndexOf("await AdminHelper.Install(", StringComparison.Ordinal) is var install and > 0
            && body.IndexOf("ShowHiddenAdminWindows()", install, StringComparison.Ordinal) > install, "the update comes before the windows are shown");
    }

    /// Sweep 2 #3: events (Dropped, Gone) are written even in the 5 s after a slow write, as replies are; only log
    /// lines are dropped then, and Send asks this rule.
    [Fact]
    public void EventsAreSentWhileStalled()
    {
        Assert.True(FocusHelper.Protocol.TriedWhileStalled(FocusHelper.Protocol.Evt(FocusHelper.Event.Dropped, 1, 0), reply: false));
        Assert.True(FocusHelper.Protocol.TriedWhileStalled(FocusHelper.Protocol.Evt(FocusHelper.Event.Gone, 1), reply: false));
        Assert.True(FocusHelper.Protocol.TriedWhileStalled(FocusHelper.Protocol.Reply(1, FocusHelper.Status.Ok), reply: true));
        // The others keep the pause: the strip's pump (StripShown) and the watcher never wait on a stalled pipe.
        Assert.False(FocusHelper.Protocol.TriedWhileStalled(FocusHelper.Protocol.Evt(FocusHelper.Event.StripShown, 1), reply: false));
        Assert.False(FocusHelper.Protocol.TriedWhileStalled(FocusHelper.Protocol.Evt(FocusHelper.Event.ReleasedHungHost, 1), reply: false));
        Assert.False(FocusHelper.Protocol.TriedWhileStalled(FocusHelper.Protocol.Evt(FocusHelper.Event.RecordBusy, 0), reply: false));
        Assert.False(FocusHelper.Protocol.TriedWhileStalled(FocusHelper.Protocol.Log("x"), reply: false));
        Assert.False(FocusHelper.Protocol.TriedWhileStalled([], reply: false));
        var send = Source("src", "FocusHelper", "Program.cs");
        Assert.Contains("!Protocol.TriedWhileStalled(message, reply) && Environment.TickCount64 < Interlocked.Read(ref _stalledUntil)", send);
    }

    /// Sweep 2 #4 (owner 2026-12-07): a Hands off app's process is opened once when the helper takes its window
    /// back (Reclaim's start-time read), never again by the give-backs' still-the-same check.
    [Fact]
    public void HandsOffGiveBackOpensNothingMore()
    {
        try
        {
            FocusHelper.HandsOff.Set(["MapleStory.exe", "EasyAntiCheat*.exe"]);
            Assert.False(FocusHelper.HandsOff.OpenAtGiveBack("MapleStory.exe"));
            Assert.False(FocusHelper.HandsOff.OpenAtGiveBack("EasyAntiCheat_EOS.exe"));
            Assert.False(FocusHelper.HandsOff.OpenAtGiveBack(null)); // unreadable name: treated as listed
            Assert.True(FocusHelper.HandsOff.OpenAtGiveBack("notepad.exe"));
            FocusHelper.HandsOff.Set([]);
            Assert.True(FocusHelper.HandsOff.OpenAtGiveBack("MapleStory.exe"));
        }
        finally { FocusHelper.HandsOff.Set([]); }
        var ops = Source("src", "FocusHelper", "Ops.cs");
        Assert.Contains("PidOf(w.Hwnd) == w.Pid && (!HandsOff.OpenAtGiveBack(w.Exe) || StartTime(w.Pid) == w.Start);", ops);
        // Reclaim reads the start time once (its new record), and no other StartTime call is in it.
        var reclaim = ops[ops.IndexOf("static Status Reclaim(Request r)", StringComparison.Ordinal)..ops.IndexOf("static Status ShowOrphan(", StringComparison.Ordinal)];
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(reclaim, @"\bStartTime\("));
    }

    /// Sweep 2 #5: a fresh Adopt is on disk before Focus hears Ok: WriteNow off Gate right after SetOwner, and
    /// both writers take, write and mark a list under WriteLock, so an older list never lands after it.
    [Fact]
    public void AdoptSavesTheRecordBeforeItsReply()
    {
        var ops = Source("src", "FocusHelper", "Ops.cs");
        var adopt = ops[ops.IndexOf("static Status Adopt(IntPtr h, IntPtr host)", StringComparison.Ordinal)..ops.IndexOf("static Status Rehost(", StringComparison.Ordinal)];
        var set = adopt.IndexOf("var s = SetOwner(w, host, undoLate: fresh);", StringComparison.Ordinal);
        var write = adopt.IndexOf("if (s == Status.Ok && fresh) Records.WriteNow(tries: 1);", StringComparison.Ordinal);
        Assert.True(set > 0 && write > set && adopt.IndexOf("return s;", write, StringComparison.Ordinal) > write);
        var records = Source("src", "FocusHelper", "Records.cs");
        foreach (var start in new[] { "static void Writer()", "public static void WriteNow(" })
        {
            var body = records[records.IndexOf(start, StringComparison.Ordinal)..];
            var locked = body.IndexOf("lock (WriteLock)", StringComparison.Ordinal);
            var take = body.IndexOf("_pending = null;", StringComparison.Ordinal);
            var disk = body.IndexOf("Write(", take, StringComparison.Ordinal);
            Assert.True(locked > 0 && take > locked && disk > take, $"{start}: the list is taken under WriteLock");
        }
    }
}
