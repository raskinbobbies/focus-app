using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// The passive "frame on" and "frame found on again" lines (owner 2026-12-04: the shadow on the bottom bar is back).
public class FrameOnLogTests
{
    [Theory]
    [InlineData(false, false, "a region of its own")]
    [InlineData(false, true, "a region of its own")] // the region check comes first, as in PlaceFrameless
    [InlineData(true, true, "frame kept earlier this run")]
    [InlineData(true, false, null)]
    public void FrameOnWhy_NamesTheRecordThatKeptTheFrame(bool canCrop, bool showsThrough, string? why) =>
        Assert.Equal(why, CropRules.FrameOnWhy(canCrop, showsThrough));

    [Theory]
    [InlineData(null, "no room", true)]
    [InlineData("no room", "no room", false)]          // once per window
    [InlineData("no room", "region not set", true)]    // again when the reason changes
    [InlineData("no room", null, false)]               // frame off, or kept by design: nothing logged
    [InlineData(null, null, false)]
    public void FrameOnDue_OncePerReason(string? last, string? now, bool due) =>
        Assert.Equal(due, CropRules.FrameOnDue(last, now));

    [Fact]
    public void Lines_NameOnlyTheProcess()
    {
        Assert.Equal("frame on [T3 Code]: a region of its own", CropRules.FrameOnLine("T3 Code", "a region of its own"));
        Assert.Equal("frame found on again [T3 Code] (frameless), turned off", CropRules.FrameBackLine("T3 Code", "frameless"));
    }

    static string Body(string code, string start)
    {
        var i = code.IndexOf(start, StringComparison.Ordinal);
        Assert.True(i >= 0, start);
        var open = code.IndexOf('{', i);
        for (int d = 0, j = open; j < code.Length; j++)
        {
            if (code[j] == '{') d++;
            else if (code[j] == '}' && --d == 0) return code[i..(j + 1)];
        }
        throw new Xunit.Sdk.XunitException("no body: " + start);
    }

    static string Flat(string s) => Regex.Replace(s, @"\s+", " ");

    [Fact]
    public void PlaceFrameless_KeepsItsChecksInOrder_HandsOffStaysBeforeAnyCallOnTheWindow()
    {
        var b = Flat(Body(SourceText.Read("ViewWindow.xaml.cs"), "bool PlaceFrameless(WindowTab win"));
        // Records first (no call), then the hung check, then DrawsOwnFrame (whose first check is Hands off).
        var order = new[]
        {
            "if (win.Saved.ViaHelper) return false;",
            "CropRules.FrameOnWhy(win.Saved.CanCrop, win.CropShowsThrough, win.Saved.CropLostThisRun) is { } no) { _frameOnWhy = no; return false; }",
            "if (Native.IsHungAppWindow(win.Hwnd)) { _frameOnWhy = \"not responding\"; return false; }",
            "if (!TitleBars.DrawsOwnFrame(win.Hwnd, win.Saved.Borders(), out var notOwn)) {",
            "_frameOnWhy = notOwn is { } n ? CropRules.NotSelfDrawnWhy(n.Class, n.ClientOffset, n.BordersTop, win.Saved.FrameOff) : null; return false; }",
            "win.Saved.ApplyCrop(",
            "NoteFrameBack(win, FramelessHow);",
            "TitleBars.CropFailure(win.Hwnd)",
            "WindowOps.Place(",
        };
        var at = -1;
        foreach (var s in order)
        {
            var i = b.IndexOf(s, at + 1, StringComparison.Ordinal);
            Assert.True(i > at, s);
            at = i;
        }
    }

    [Fact]
    public void PlaceActiveTab_LogsWhyTheFrameStaysOn_OnlyWhenItDoes()
    {
        var b = Flat(Body(SourceText.Read("ViewWindow.xaml.cs"), "bool PlaceActiveTab(WindowTab win"));
        Assert.Contains("_frameOnWhy = null; _noBar = false; var cropped = mayCrop && PlaceCropped(", b);
        Assert.Contains("var frameOff = cropped || mayCrop && !_noBar && PlaceFrameless(win, tl, br, clip);", b);
        Assert.Contains("NoteFrameOn(win, frameOff ? null : !mayCrop ? \"layout failed earlier, until next shown\" : _noBar ? CropRules.NoBarWhy : _frameOnWhy);", b);
        Assert.Contains("if (!frameOff) {", b);
    }

    [Theory]
    [InlineData("Chrome_WidgetWin_1", 31, 0, true, "not self-drawn (client top +31, borders top 0, frame off)")]
    [InlineData("Chrome_WidgetWin_0", 8, 1, false, "not self-drawn (client top +8, borders top 1, frame on)")]
    [InlineData("Notepad", 31, 0, false, null)] // keeps DWM's frame by design: not logged
    [InlineData("chrome_widgetwin_1", 31, 0, false, null)]
    public void NotSelfDrawnWhy_OnlyForChromiumWindows(string cls, int client, int top, bool off, string? why) =>
        Assert.Equal(why, CropRules.NotSelfDrawnWhy(cls, client, top, off));

    [Fact]
    public void DrawsOwnFrame_ReadsAsBefore_AndHandsOffStaysFirst()
    {
        var b = Flat(Body(SourceText.Read("TitleBars.cs"), "public static bool DrawsOwnFrame(IntPtr h, Native.RECT b, out"));
        var order = new[]
        {
            "notOwn = null; if (HandsOff.Window(h) || !Native.GetWindowRect(h, out var wr)) return false;",
            "if (!Native.ClientToScreen(h, ref origin)) return false; var cls = Native.GetClass(h);",
            "if (CropRules.DrawsOwnFrame(cls, origin.Y, wr.Top + b.Top)) return true;",
            "notOwn = (cls, origin.Y - wr.Top, b.Top); return false;",
        };
        var at = -1;
        foreach (var s in order)
        {
            var i = b.IndexOf(s, at + 1, StringComparison.Ordinal);
            Assert.True(i > at, s);
            at = i;
        }
        Assert.Equal(4, Regex.Matches(b, @"Native\.|HandsOff\.").Count - Regex.Matches(b, @"Native\.(RECT|POINT)").Count);
        Assert.Contains("public static bool DrawsOwnFrame(IntPtr h, Native.RECT b) => DrawsOwnFrame(h, b, out _);",
            Flat(SourceText.Read("TitleBars.cs")));
    }

    [Fact]
    public void Notes_CanNeverFaultTheLayout()
    {
        // review-270 M1: each note's whole body is one try with an empty catch, as Glitch.Act.
        var code = SourceText.Read("ViewWindow.xaml.cs");
        foreach (var name in new[] { "void NoteFrameOn(WindowTab win, string? why)", "void NoteFrameBack(WindowTab win, string how)" })
        {
            var b = Flat(Body(code, name));
            Assert.StartsWith(name + " { try {", b);
            Assert.EndsWith("} catch { } }", b);
            Assert.Single(Regex.Matches(b, @"\btry\b"));
        }
    }

    [Fact]
    public void FrameOnLines_AreCapped_AndForgottenWhenTheWindowGoes()
    {
        var code = Flat(SourceText.Read("ViewWindow.xaml.cs"));
        Assert.Contains("if (!FrameOnLog.Allow(Environment.TickCount64, out var dropped)) return;", code);
        Assert.Contains("static readonly LogLimit FrameOnLog = new(10, 600_000);", code);
        Assert.Contains("RemovePaneEdges(t.Hwnd); _frameOnLogged.Remove(t.Hwnd);", Flat(Body(SourceText.Read("ViewWindow.xaml.cs"), "void HideWindow(WindowTab t)")));
        Assert.Contains("_panePending.Remove(h); _frameOnLogged.Remove(h);", Flat(Body(SourceText.Read("ViewWindow.Panes.cs"), "void RemovePaneEdges(")));
    }

    [Fact]
    public void Notes_ArePassive_AndSkipAdminAndHandsOff()
    {
        var code = SourceText.Read("ViewWindow.xaml.cs");
        foreach (var name in new[] { "void NoteFrameOn(WindowTab win", "void NoteFrameBack(WindowTab win" })
        {
            var b = Flat(Body(code, name));
            Assert.Contains("GlitchRules.MayWatch(win.Saved.ViaHelper, () => HandsOff.Pid(win.Saved.Pid))", b);
            Assert.DoesNotContain("Native.", b);       // no call on the window
            Assert.DoesNotContain("win.Hwnd)", b.Replace("_frameOnLogged.GetValueOrDefault(win.Hwnd)", "").Replace("_frameOnLogged.Remove(win.Hwnd)", ""));
        }
    }

    [Fact]
    public void ApplyCrop_SetsFoundFrameOn_OnlyWhenTheFrameFocusTurnedOffIsDrawn()
    {
        var b = Flat(Body(SourceText.Read("WindowGuard.cs"), "public bool ApplyCrop(Native.RECT want, bool whole = false)"));
        Assert.StartsWith("public bool ApplyCrop(Native.RECT want, bool whole = false) { FoundFrameOn = false; RefusedHung = false; if (!CanCrop || _clearPending) return false;", b);
        // RefusedHung is this call's answer only (sweep 3, 1): set just for the hang, never left from an earlier call.
        Assert.Contains("if (WindowOps.Posting(this)) { RefusedHung = true; return false; } var h =", b);
        Assert.Contains("if (drawn) { if (FrameOff) { FoundFrameOn = true;", b);
        Assert.Single(Regex.Matches(b, "FoundFrameOn = true"));
    }
}
