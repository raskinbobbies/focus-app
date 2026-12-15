using System.Runtime.CompilerServices;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Native.ListAppWindows asks a window nothing but its pid until Hands off says it may (AppWindowRule).
public class AppWindowRuleTests
{
    static readonly IntPtr H = new(0x1234);

    static (string? Title, List<string> Calls) Run(ZSeen? seen, uint pid = 42, IntPtr? exclude = null)
    {
        var calls = new List<string>();
        var title = AppWindowRule.Title(H, exclude ?? IntPtr.Zero, self: 7,
            h => { calls.Add("pid"); return pid; },
            p => { calls.Add("seen"); return seen; },
            h => { calls.Add("visible"); return true; },
            h => { calls.Add("owned"); return false; },
            h => { calls.Add("tool"); return false; },
            h => { calls.Add("cloaked"); return false; },
            h => { calls.Add("title"); return "Doc"; });
        return (title, calls);
    }

    [Theory]
    [InlineData(ZSeen.Listed)]
    [InlineData(ZSeen.Unknown)]
    [InlineData(null)] // gone
    public void ListedOrUnknownIsAskedOnlyItsPid(ZSeen? seen)
    {
        var (title, calls) = Run(seen);
        Assert.Null(title);
        Assert.Equal(["pid", "seen"], calls); // "seen" reads the process list by pid, not the window
    }

    [Fact]
    public void OwnAndGonePidsAndTheExcludedWindowAreNotLookedUp()
    {
        Assert.Equal(["pid"], Run(ZSeen.Fine, pid: 7).Calls);
        Assert.Equal(["pid"], Run(ZSeen.Fine, pid: 0).Calls);
        Assert.Empty(Run(ZSeen.Fine, exclude: H).Calls);
    }

    [Fact]
    public void AFineWindowIsCheckedThenListed()
    {
        var (title, calls) = Run(ZSeen.Fine);
        Assert.Equal("Doc", title);
        Assert.Equal(["pid", "seen", "visible", "owned", "tool", "cloaked", "title"], calls);
    }

    /// The real call site: no window call comes before the rule, and the rule's check is before its window calls.
    [Fact]
    public void SourceAsksNothingBeforeTheCheck()
    {
        var native = Read("Native.cs");
        var at = native.IndexOf("ListAppWindows(IntPtr exclude)", StringComparison.Ordinal);
        var body = native[at..native.IndexOf("return result;", at, StringComparison.Ordinal)];
        var rule = body.IndexOf("AppWindowRule.Title(", StringComparison.Ordinal);
        Assert.True(rule > 0);
        // The real Hands off lookup (unknown counts while anything is listed), not a stand-in.
        Assert.Contains("AppWindowRule.Title(h, exclude, self, GetPid, pid => HandsOff.LookPid(pid, 0),", body);
        foreach (var call in new[] { "IsWindowVisible", "GetWindow(", "GetWindowLongPtr", "DwmGetWindowAttribute", "GetTitle", "GetProcessName", "GetWindowThreadProcessId" })
        {
            var first = body.IndexOf(call, StringComparison.Ordinal);
            Assert.True(first < 0 || first > rule, $"{call} comes before AppWindowRule.Title");
        }
        Assert.DoesNotContain("HandsOff.Pid(", body);

        var src = Read("AppWindowRule.cs");
        var check = src.IndexOf("AskRules.MayAsk(seen(p))", StringComparison.Ordinal);
        Assert.True(check > 0);
        Assert.True(src.IndexOf("pid(h)", StringComparison.Ordinal) < check);
        foreach (var call in new[] { "visible(", "owned(", "toolWindow(", "cloaked(", "title(" })
            Assert.True(src.LastIndexOf(call, StringComparison.Ordinal) > check
                && src.IndexOf($"{call}h", StringComparison.Ordinal) > check, $"{call} comes before the check");
    }

    static string Read(string file, [CallerFilePath] string me = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus", file)).ReplaceLineEndings("\n");
}
