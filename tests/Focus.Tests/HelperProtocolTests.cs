using System.Text.RegularExpressions;
using Xunit;

namespace Focus.Tests;

/// Focus and FocusHelper each declare the pipe protocol's version and message kinds (the helper builds on
/// its own, NativeAOT, so they share no file). Raising one by hand without the other would make every Hello
/// fail, so this reads both sources and checks that they agree.
public class HelperProtocolTests
{
    static string Source(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine([dir.FullName, .. parts]);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }

    static string Const(string source, string name)
    {
        var m = Regex.Match(source, $@"\bconst\s+(?:int|byte)\s+(?:[A-Za-z]+\s*=\s*\d+\s*,\s*)*{name}\s*=\s*(\d+)");
        Assert.True(m.Success, $"no const {name}");
        return m.Groups[1].Value;
    }

    [Theory]
    [InlineData("Version")]
    [InlineData("KindReply")]
    [InlineData("KindLog")]
    [InlineData("KindEvent")]
    public void FocusAndHelperAgree(string name)
    {
        var helper = Source("src", "FocusHelper", "Protocol.cs");
        var focus = Source("src", "Focus", "Helper", "HelperClient.cs");
        Assert.Equal(Const(helper, name), Const(focus, name));
    }
}
