using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Focus.Tests;

/// Pins the overview's one DwmRegisterThumbnail call site and the order of its checks, by reading the source (line
/// endings normalised, so a CRLF checkout reads the same). OverviewThumbs itself calls Win32 and isn't linked in.
public class OverviewThumbsTests
{
    static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");
    static string Read(string file) => File.ReadAllText(Path.Combine(Src(), file)).ReplaceLineEndings("\n");

    static string Body(string code, string start)
    {
        int at = code.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at >= 0, "not found: " + start);
        int open = code.IndexOf('{', at), depth = 0;
        for (int i = open; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return code[(open + 1)..i];
        }
        throw new InvalidOperationException("unbalanced: " + start);
    }

    [Fact]
    public void DwmRegisterThumbnail_is_called_only_in_OverviewThumbs_Register()
    {
        var files = Directory.GetFiles(Src(), "*.cs", SearchOption.AllDirectories);
        var users = files.Where(f => Read(Path.GetRelativePath(Src(), f)).Contains("DwmRegisterThumbnail(")).Select(Path.GetFileName);
        Assert.Equal(["OverviewThumbs.cs"], users);
        var code = Read("OverviewThumbs.cs");
        var calls = code.Split("DwmRegisterThumbnail(").Length - 1;
        Assert.Equal(2, calls); // the one call, and its DllImport
        Assert.Contains("DwmRegisterThumbnail(", Body(code, "public bool Register(WindowTab tab, PreviewFacts facts)"));
    }

    [Fact]
    public void Register_asks_the_gate_first_then_the_pid_then_anything_else()
    {
        var body = Body(Read("OverviewThumbs.cs"), "public bool Register(WindowTab tab, PreviewFacts facts)");
        var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("//")).ToList();
        Assert.Equal("if (OverviewRules.Preview(facts, Settings.Current.HandsOffApps) != Preview.Live) return false;", lines[0]);

        int At(string s) { var i = body.IndexOf(s, StringComparison.Ordinal); Assert.True(i >= 0, "missing: " + s); return i; }
        var pid = At("Native.GetPid(tab.Hwnd)");
        var check = At("if (saved == 0 || pid != saved || !AskRules.MayAsk(HandsOff.LookPid(pid, saved))) return false;");
        Assert.True(At("OverviewRules.Preview(") < pid && pid < check);
        // Nothing else takes the window's handle before both checks.
        Assert.Equal(1, body[..check].Split("tab.Hwnd").Length - 1);
        Assert.True(check < At("IconicBitmaps.Protected(tab.Hwnd)"));
        Assert.True(At("IconicBitmaps.Protected(tab.Hwnd)") < At("DwmRegisterThumbnail("));
    }

    [Fact]
    public void Every_live_picture_is_unregistered_on_close_and_when_its_tab_goes()
    {
        var thumbs = Read("OverviewThumbs.cs");
        Assert.Contains("DwmUnregisterThumbnail(thumb)", Body(thumbs, "public void Unregister(WindowTab tab)"));
        Assert.Contains("DwmUnregisterThumbnail(thumb)", Body(thumbs, "public void Dispose()"));
        var window = Read("OverviewWindow.cs");
        Assert.Contains("_thumbs?.Dispose();", Body(window, "protected override void OnClosed(EventArgs e)"));
        Assert.Contains("_thumbs?.Unregister(tab);", Body(window, "void OnTabs("));
        Assert.Contains("_thumbs?.Dispose();", Body(window, "void Draw()")); // a redraw drops the old ones first
    }

    [Fact]
    public void The_gate_reads_the_exe_file_name_and_only_shown_tabs_count_as_shown()
    {
        var window = Read("OverviewWindow.cs");
        var facts = Body(window, "static PreviewFacts Facts(TabBase tab, bool shown)");
        // ExeFile, never Process: Process drops ".exe" ("MapleStory"), which the list's "MapleStory.exe" doesn't match.
        Assert.Contains("WindowTab w => new(w.ExeFile, PreviewKind.App, w.GivenBack, w.Saved.ViaHelper, w.HelperStopped, shown || w.Saved.ViaHelper),", facts);
        Assert.DoesNotContain(".Process", facts);
        Assert.DoesNotContain("Shown: true", facts);
        Assert.Contains("var facts = Facts(tab, _shown(tab));", Body(window, "void DrawPane("));
        Assert.Equal(2, window.Split("Facts(").Length - 1); // its definition and its one caller
    }

    [Fact]
    public void The_overview_window_takes_no_tabs_window_handle()
    {
        var window = Read("OverviewWindow.cs");
        // Every call on a tab's window goes through OverviewThumbs.Register, after the gate.
        Assert.DoesNotContain("Hwnd", window);
        Assert.DoesNotContain("IconicBitmaps", window);
        Assert.DoesNotContain("HandsOff.", window);
        Assert.DoesNotContain("DllImport", window);
        // Its only Win32 calls are on Focus's own windows, in CoverHost and BringToForeground.
        var cover = Body(window, "void CoverHost()");
        var foreground = Body(window, "void BringToForeground()");
        Assert.Equal(window.Split("Native.").Length - 1,
            (cover.Split("Native.").Length - 1) + (foreground.Split("Native.").Length - 1));
        Assert.Contains("new WindowInteropHelper(_host).Handle", cover);
        Assert.Contains("new WindowInteropHelper(this).Handle", foreground);
        Assert.Contains("Native.SetForegroundWindow(", foreground);
    }

    [Fact]
    public void At_most_24_live_pictures_and_the_cap_comes_before_any_window_call()
    {
        var thumbs = Read("OverviewThumbs.cs");
        Assert.Contains("public const int Max = 24;", thumbs);
        var body = Body(thumbs, "public bool Register(WindowTab tab, PreviewFacts facts)");
        var cap = body.IndexOf("if (_dest == IntPtr.Zero || _live.Count >= Max || _live.ContainsKey(tab)) return false;", StringComparison.Ordinal);
        Assert.True(cap >= 0, "the cap check is missing");
        Assert.True(cap < body.IndexOf("IconicBitmaps.Protected(", StringComparison.Ordinal));
    }

    [Fact]
    public void A_dpi_change_fits_the_host_again_then_draws()
    {
        Assert.Contains("DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { CoverHost(); Draw(); }, DispatcherPriority.Loaded);", Read("OverviewWindow.cs"));
    }

    [Fact]
    public void The_overview_reads_only_these_tab_members()
    {
        // Every member TabBase and WindowTab declare (from Models.cs), against every ".Name" the overview reads. A
        // member not on this list (ExePath, Process, Hwnd...) could ask the window, so it fails here.
        var models = Read("Models.cs");
        int Start(string cls) { var i = models.IndexOf(cls, StringComparison.Ordinal); Assert.True(i >= 0, cls); return i; }
        var tabs = models[Start("public abstract class TabBase")..Start("public sealed class WebTab")]
            + models[Start("public sealed class WindowTab")..Start("public sealed class Workspace")];
        var members = Regex.Matches(tabs, @"public\s[^\n;=(){}]*?\b(\w+)\s*(\{|=>|\(|;)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Contains("ExePath", members);
        Assert.Contains("Hwnd", members);
        var window = Regex.Replace(Read("OverviewWindow.cs"), "//.*", "");
        var read = Regex.Matches(window, @"\.(\w+)").Select(m => m.Groups[1].Value).Where(members.Contains).ToHashSet();
        // PropertyChanged: 9a watches each view's (ActiveTab), Focus's own notification; no tab's is read.
        string[] allowed = ["ExeFile", "GivenBack", "Saved", "HelperStopped", "Icon", "FallbackGlyph", "Title", "PoppedOut", "PaneId", "PropertyChanged"];
        Assert.Empty(read.Except(allowed));
        // Of Saved (the window's record), ViaHelper only.
        Assert.All(Regex.Matches(window, @"\.Saved\.(\w+)"), m => Assert.Equal("ViaHelper", m.Groups[1].Value));
        Assert.Equal(Regex.Matches(window, @"\.Saved\b").Count, Regex.Matches(window, @"\.Saved\.ViaHelper\b").Count);
    }

    [Fact]
    public void Only_the_overview_wiring_opens_it()
    {
        // 9a: ViewManager.Overview.cs opens it, after the Hands off guard; the view window only asks whether it's open.
        var files = Directory.GetFiles(Src(), "*.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "OverviewWindow.cs")
            .Where(f => File.ReadAllText(f).Contains("OverviewWindow"));
        Assert.Equal(["ViewManager.Overview.cs", "ViewWindow.xaml.cs"], files.Select(Path.GetFileName).Order());
        Assert.Single(Regex.Matches(string.Concat(files.Select(File.ReadAllText)), @"OverviewWindow\.Open\("));
        Assert.DoesNotContain("new OverviewThumbs(", string.Concat(Directory.GetFiles(Src(), "*.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "OverviewWindow.cs").Select(File.ReadAllText)));
    }
}
