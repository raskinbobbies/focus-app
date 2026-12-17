using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// The passive layout self-check and "Report a glitch" (owner 2026-12-03).
public class GlitchRulesTests
{
    static readonly PxRect Body = new(100, 200, 900, 800);

    [Fact]
    public void MayWatch_NeverAdminOrHandsOff_AndAdminCostsNoLookup()
    {
        Assert.True(GlitchRules.MayWatch(false, () => false));
        Assert.False(GlitchRules.MayWatch(false, () => true));
        Assert.False(GlitchRules.MayWatch(true, () => throw new InvalidOperationException("looked up")));
    }

    [Fact]
    public void OffTarget_OnlyPastTolerance()
    {
        Assert.False(GlitchRules.OffTarget(Body, Body));
        Assert.False(GlitchRules.OffTarget(Body, new(104, 196, 904, 796)));
        Assert.True(GlitchRules.OffTarget(Body, new(105, 200, 900, 800)));
        Assert.True(GlitchRules.OffTarget(Body, new(100, 200, 900, 830)));
    }

    [Fact]
    public void TitleBarShown_AtTarget_StaysInItsArea()
    {
        // Its invisible borders (7 px on left, right, bottom) reach past the area; its visible frame doesn't.
        var asked = new PxRect(93, 200, 907, 807);
        var v = GlitchRules.Visible(false, Body, asked, asked);
        Assert.Equal(Body, v);
        Assert.Null(GlitchRules.PastArea(Body, v));
    }

    [Fact]
    public void TitleBarShown_KeptBigger_ReachesPastItsArea()
    {
        var asked = new PxRect(93, 200, 907, 807);
        var now = new PxRect(93, 200, 1007, 857); // its minimum size is more than the pane
        Assert.Equal((0, 0, 100, 50), GlitchRules.PastArea(Body, GlitchRules.Visible(false, Body, asked, now)));
    }

    [Fact]
    public void Cropped_KeptBigger_ShowsOnlyItsRegion()
    {
        // Title bar (31 px) cut by a region the size of the area: a bigger window still shows only the area.
        var asked = new PxRect(93, 169, 907, 807);
        Assert.Null(GlitchRules.PastArea(Body, GlitchRules.Visible(true, Body, asked, new(93, 169, 1200, 1000))));
        // Moved up by the app: its content now lies over the strip above the area.
        var moved = GlitchRules.Visible(true, Body, asked, new(93, 149, 907, 787));
        Assert.Equal((0, 20, 0, 0), GlitchRules.PastArea(Body, moved));
    }

    [Fact]
    public void Lines_HoldNumbersAndProcessOnly()
    {
        Assert.Equal("glitch [notepad] off target (cropped): asked 100,200 800x600, now 100,230 800x600",
            GlitchRules.OffTargetLine("notepad", "cropped", Body, new(100, 230, 900, 830)));
        Assert.Equal("glitch [notepad] over Focus's strip, divider or edge (title bar): past its area by left 0, top 12, right 0, bottom 0 px",
            GlitchRules.PastAreaLine("notepad", "title bar", (0, 12, 0, 0)));
        Assert.Equal("move 100,200 800x600", GlitchRules.Act("move", Body));
        Assert.Equal("hide", GlitchRules.Act("hide", null));
    }

    [Fact]
    public void Flicker_HideShowHideShow_FiresOnceWithTheSequence()
    {
        var f = new FlickerWatch();
        var w = new IntPtr(1);
        string[] calls = ["move A", "hide", "move A", "hide", "move A", "hide"];
        (int BackAndForth, List<string> Calls)? hit = null;
        for (var i = 0; i < calls.Length; i++) hit ??= f.Add(w, calls[i], 1000 + i * 50);
        Assert.NotNull(hit);
        Assert.Equal(4, hit!.Value.BackAndForth);
        Assert.Equal(calls[..6], hit.Value.Calls);
        Assert.Null(f.Add(w, "move A", 1400)); // started afresh
    }

    [Fact]
    public void Flicker_NotForADrag_TheSameLayoutAgain_OrSlowSwitches()
    {
        var f = new FlickerWatch();
        var w = new IntPtr(1);
        for (var i = 0; i < 60; i++) Assert.Null(f.Add(w, $"move 0,0 {800 + i}x600", i * 8)); // a drag: each move new
        for (var i = 0; i < 60; i++) Assert.Null(f.Add(w, "move B", 1000 + i * 8)); // the same layout again
        for (var i = 0; i < 20; i++) Assert.Null(f.Add(w, i % 2 == 0 ? "hide" : "move B", 2000 + i * 300)); // tab switches
    }

    [Fact]
    public void Flicker_IsPerWindow()
    {
        var f = new FlickerWatch();
        for (var i = 0; i < 6; i++) Assert.Null(f.Add(new IntPtr(i % 2 == 0 ? 1 : 2), i % 4 < 2 ? "hide" : "move A", i * 10));
    }

    [Fact]
    public void Limit_OncePerKeyPerFiveSeconds()
    {
        var l = new GlitchLimit();
        Assert.True(l.Due("1 off", 0));
        Assert.False(l.Due("1 off", 4999));
        Assert.True(l.Due("2 off", 4999));
        Assert.True(l.Due("1 off", 5000));
    }

    [Fact]
    public void Ring_KeepsTheLast300Lines_HoweverOld()
    {
        var r = new LayoutRing();
        for (var i = 0; i < 310; i++) r.Add("t", i.ToString());
        Assert.Equal(300, r.Lines().Count);
        Assert.Equal(["t 10", "t 309"], [r.Lines()[0], r.Lines()[^1]]);
        var text = LayoutRing.Report("2026-12-03 22:00:00", ["a", "b"]).Replace("\r\n", "\n");
        Assert.Equal("Focus glitch report 2026-12-03 22:00:00: the last layout events (2)\na\nb\n", text);
    }

    [Fact]
    public void SavedMessage_SaysWhenTheReportIsEmptyOrFailed()
    {
        Assert.Equal("Glitch report saved: p", GlitchRules.SavedMessage("p", 2));
        Assert.Contains("is empty", GlitchRules.SavedMessage("p", 0));
        Assert.StartsWith("Couldn't save", GlitchRules.SavedMessage(null, 0));
    }

    static string Method(string src, string signature)
    {
        var i = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(i >= 0, signature);
        var open = src.IndexOf('{', i);
        for (int j = open, depth = 0; j < src.Length; j++)
        {
            if (src[j] == '{') depth++;
            if (src[j] == '}' && --depth == 0) return src[i..(j + 1)];
        }
        throw new InvalidOperationException(signature);
    }

    [Fact]
    public void CheckPath_MakesNoWin32Call()
    {
        // Break: any Native.* call (a new read of a window) in the self-check.
        Assert.DoesNotContain("Native.", Read("GlitchRules.cs"));
        Assert.DoesNotContain("Native.", Read("Glitch.cs"));
        Assert.DoesNotContain("Native.", Method(Read("ViewWindow.xaml.cs"), "void CheckLayout("));
        // The minimised flag is the read PlaceActiveTab always made, in the same order: no extra read.
        var place = Method(Read("ViewWindow.xaml.cs"), "bool PlaceActiveTab(");
        Assert.Contains("if (Native.IsZoomed(win.Hwnd) || (_wasMinimised = Native.IsIconic(win.Hwnd)))", place);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(place, @"Native\.IsIconic\("));
    }

    [Fact]
    public void HandsOffAndAdmin_NeverReachTheLogOrRing()
    {
        // Break: a Hands off or admin window recorded or checked (MayWatch's guard gone from either entry point).
        var g = Read("Glitch.cs");
        const string guard = "if (!GlitchRules.MayWatch(tab.Saved.ViaHelper, () => HandsOff.Pid(tab.Saved.Pid))) return;";
        foreach (var m in new[] { "public static void Act(", "public static void Check(" })
        {
            var body = Method(g, m);
            var at = body.IndexOf(guard, StringComparison.Ordinal);
            Assert.True(at >= 0, m);
            // Break B6 (review-265 S1): nothing is noted, reported, logged or watched before the guard.
            foreach (var use in new[] { "Note(", "Report(", "Store.", "Ring.", "Flicker.", "Limit.", "tab.Process", "tab.Hwnd" })
            {
                var first = body.IndexOf(use, StringComparison.Ordinal);
                Assert.True(first < 0 || first > at, $"{m} uses {use} before the Hands off/admin check");
            }
        }
        // Act: the guard is the first thing after the Releasing check, inside the try.
        Assert.Matches(@"\{\s*if \(WindowGuard\.Releasing\) return;\s*try\s*\{\s*if \(!GlitchRules\.MayWatch\(",
            Method(g, "public static void Act("));
        Assert.Matches(@"\{\s*try\s*\{\s*if \(!GlitchRules\.MayWatch\(", Method(g, "public static void Check("));
        Assert.DoesNotContain("Title", g); // no window titles in the self-check's own lines
        Assert.Contains("if (_asked is not { } a) return;", Method(Read("ViewWindow.xaml.cs"), "void CheckLayout("));
    }

    [Fact]
    public void Wiring_LayoutHideAndSettings()
    {
        var vw = Read("ViewWindow.xaml.cs");
        Assert.Contains("Glitch.Act(this, \"hide\");", Read("Models.cs"));
        Assert.Contains("Glitch.Note(line);", Read("ViewWindow.TabLog.cs"));
        var tray = Read("Tray.cs");
        Assert.DoesNotContain("Report a glitch", tray);
        Assert.Contains("Content=\"Report a glitch\"", Read("SettingsWindow.xaml"));
        Assert.Contains("Glitch.WriteReport()", Body(Read("SettingsWindow.xaml.cs"), "void ReportGlitch_Click("));
    }

    [Fact]
    public void SelfCheck_NeverStopsALayoutOrAHide()
    {
        // Review-265 M1. Break: CheckLayout called unguarded, so a throw skips the keyboard and RaiseSide after it.
        var shown = Method(Read("ViewWindow.xaml.cs"), "void PlaceShown(");
        Assert.Contains("Guarded(\"glitch check\", () => CheckLayout(win, clip ?? new PxRect((int)tl.X, (int)tl.Y, (int)br.X, (int)br.Y), clip != null));", shown);
        Assert.True(shown.IndexOf("CheckLayout(", StringComparison.Ordinal) < shown.IndexOf("SetForegroundWindow", StringComparison.Ordinal));
        // Every entry point catches all: a hide (WindowTab.Hide, after WindowOps.Hide) and the log lines go on.
        var g = Read("Glitch.cs");
        foreach (var m in new[] { "public static void Act(", "public static void Check(", "public static void Note(" })
            Assert.Matches(@"try\s*\{[\s\S]*\}\s*catch \{ \}\s*\}$", Method(g, m));
        var hide = Method(Read("Models.cs"), "public HideEnd Hide(");
        Assert.True(hide.IndexOf("WindowOps.Hide(", StringComparison.Ordinal) < hide.IndexOf("Glitch.Act(", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_UsesOnlyThisLayoutsRead()
    {
        // Review-265 S2: an unsure Place leaves an older rect behind; FreshRect answers only for this Place's read.
        Assert.Contains("EdgesFor(win).FreshRect(win.Hwnd)", Method(Read("ViewWindow.xaml.cs"), "void CheckLayout("));
        var place = Method(Read("EdgeBlockers.cs"), "public bool Place(");
        Assert.True(place.IndexOf("_readNow = false;", StringComparison.Ordinal) < place.IndexOf("HandsOff.Look(", StringComparison.Ordinal));
        Assert.Contains("_appRect = rect;\n        _readNow = true;", place);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(place, @"_readNow = true;"));
    }

    [Fact]
    public void Reports_KeepTheNewestTen_AndOnlyTheirOwnNames()
    {
        var names = Enumerable.Range(1, 12).Select(i => $"glitch-202612{i:00}-120000.log").Append("glitch-notes.log").Append("debug.log");
        Assert.Equal(["glitch-20261202-120000.log", "glitch-20261201-120000.log"], GlitchRules.ToPrune(names));
        Assert.Empty(GlitchRules.ToPrune(["glitch-20261201-120000.log"]));
    }

    [Fact]
    public void UserDriven_OnlyJustAfterTheUserCycled()
    {
        // Review-265 N1. Break: UserDriven always false, so Ctrl+Tab held on two tabs logs a flicker.
        Assert.False(GlitchRules.UserDriven(0, 5000)); // never cycled
        Assert.True(GlitchRules.UserDriven(5000, 5000));
        Assert.True(GlitchRules.UserDriven(5000, 5000 + GlitchRules.UserMs));
        Assert.False(GlitchRules.UserDriven(5000, 5001 + GlitchRules.UserMs));
        Assert.False(GlitchRules.UserDriven(5000, 4999)); // a mark from "later" (a clock that went back) isn't believed
    }

    [Fact]
    public void FastCycling_IsNoFlicker_ButTheSameCallsWithoutTheUserAre()
    {
        // The calls of two tabs cycled quickly: hide, move, hide, move on one window, 50 ms apart.
        var calls = new[] { "hide", "move 0,0 9x9", "hide", "move 0,0 9x9", "hide", "move 0,0 9x9", "hide", "move 0,0 9x9" };
        List<string>? Run(long userAt)
        {
            var watch = new FlickerWatch();
            List<string>? got = null;
            for (var i = 0; i < calls.Length; i++)
            {
                var at = 10_000 + i * 50L;
                if (GlitchRules.UserDriven(userAt, at)) continue; // Glitch.Act's guard
                if (watch.Add((IntPtr)1, calls[i], at) is { } f) got = f.Calls;
            }
            return got;
        }
        Assert.NotNull(Run(0)); // no user cycle: it is a flicker
        Assert.Null(Run(9_990)); // the user was cycling: it isn't
    }

    [Fact]
    public void OnlyARealHide_IsRecorded()
    {
        // Review-265 N3. Break: Hide recorded whatever HideRule decided (the old unconditional Glitch.Act).
        Assert.True(GlitchRules.RecordsHide(HideEnd.Hidden));
        foreach (var end in new[] { HideEnd.GivenBack, HideEnd.Admin, HideEnd.OtherPid, HideEnd.HandsOff })
            Assert.False(GlitchRules.RecordsHide(end));
        // Through HideRule itself: a refusal never reaches hide(), and only a run that hid ends Hidden.
        var hid = false;
        var refused = HideRule.Run(() => true, false, 7, () => 7, _ => null, () => hid = true, () => false, () => false, () => false, () => { });
        Assert.False(hid);
        Assert.False(GlitchRules.RecordsHide(refused));
        var done = HideRule.Run(() => false, false, 7, () => 7, _ => ZSeen.Fine,() => hid = true, () => false, () => false, () => false, () => { });
        Assert.True(hid);
        Assert.True(GlitchRules.RecordsHide(done));
    }

    [Fact]
    public void Wiring_HideRecordedFromItsResult_AndCyclesMarkTheUser()
    {
        var hide = Method(Read("Models.cs"), "public HideEnd Hide(");
        Assert.Contains("var end = WindowOps.Hide(Saved, () => GivenBack);", hide);
        Assert.Contains("if (GlitchRules.RecordsHide(end)) Glitch.Act(this, \"hide\");", hide);
        // Act still notes the call, then leaves the flicker watch while the user is cycling.
        var act = Method(Read("Glitch.cs"), "public static void Act(");
        Assert.True(act.IndexOf("Note($\"call", StringComparison.Ordinal) < act.IndexOf("GlitchRules.UserDriven(", StringComparison.Ordinal));
        Assert.True(act.IndexOf("GlitchRules.UserDriven(", StringComparison.Ordinal) < act.IndexOf("Flicker.Add(", StringComparison.Ordinal));
        // Ctrl+Tab, the wheel (pill and overlay) and Alt+` mark it before they switch anything.
        Assert.Contains("Glitch.UserCycled();", Method(Read("ViewWindow.xaml.cs"), "void SelectNext("));
        Assert.Contains("Glitch.UserCycled();", Method(Read("ViewManager.GettingAround.cs"), "void CycleViews("));
        var wheel = Read("ViewWheel.cs");
        Assert.Contains("Glitch.UserCycled();", Method(wheel, "public bool Turn("));
        Assert.Contains("Glitch.UserCycled();", Method(wheel, "void Switch("));
    }
}
