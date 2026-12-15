using System.Runtime.CompilerServices;
using System.Text;
using Xunit;

namespace Focus.Tests;

/// Focus's source as the source-text tests see it: LF line endings and no comments, so a pinned line kept only as a
/// comment doesn't count (review-250 break P10). Strings, chars, verbatim, raw and interpolated strings are kept.
static class SourceText
{
    static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");

    public static string Read(string file) => StripComments(File.ReadAllText(Path.Combine(Src(), file)).Replace("\r\n", "\n"));

    public static string StripComments(string s)
    {
        var o = new StringBuilder(s.Length);
        var i = 0;
        Code(s, ref i, o, hole: false);
        return o.ToString();
    }

    static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    /// Code up to the end (or, in an interpolation hole, up to its closing brace, left for the caller).
    static void Code(string s, ref int i, StringBuilder o, bool hole)
    {
        for (var depth = 0; i < s.Length;)
        {
            char c = s[i];
            if (c == '/' && At(s, i + 1) == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c == '/' && At(s, i + 1) == '*') { var e = s.IndexOf("*/", i + 2, StringComparison.Ordinal); i = e < 0 ? s.Length : e + 2; o.Append(' '); continue; }
            if (hole && c == '}' && depth-- == 0) return;
            if (hole && c == '{') depth++;
            if (c == '"' || (c is '$' or '@' && (At(s, i + 1) == '"' || (At(s, i + 1) is '$' or '@' && At(s, i + 2) == '"')))) { Str(s, ref i, o); continue; }
            if (c == '\'') { do { if (s[i] == '\\') o.Append(s[i++]); o.Append(s[i++]); } while (i < s.Length && s[i] != '\''); }
            if (i < s.Length) o.Append(s[i++]);
        }
    }

    static void Str(string s, ref int i, StringBuilder o)
    {
        bool interp = false, verbatim = false;
        for (; s[i] != '"'; o.Append(s[i++])) { interp |= s[i] == '$'; verbatim |= s[i] == '@'; }
        if (s.AsSpan(i).StartsWith("\"\"\"")) // raw: copied whole
        {
            var e = s.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
            e = e < 0 ? s.Length : e + 3;
            o.Append(s, i, e - i);
            i = e;
            return;
        }
        for (o.Append(s[i++]); i < s.Length;)
        {
            char c = s[i];
            if (c == '\\' && !verbatim || c == '"' && verbatim && At(s, i + 1) == '"' || interp && c == '{' && At(s, i + 1) == '{') o.Append(s[i++]);
            else if (c == '"') { o.Append(s[i++]); return; }
            else if (interp && c == '{') { o.Append(s[i++]); Code(s, ref i, o, hole: true); }
            if (i < s.Length) o.Append(s[i++]);
        }
    }

    /// From start to the end of the block that follows it.
    public static string Body(string code, string start)
    {
        int at = code.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at >= 0, "not found: " + start);
        for (int i = code.IndexOf('{', at), depth = 0; i < code.Length; i++)
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return code[at..(i + 1)];
        throw new InvalidOperationException("unbalanced: " + start);
    }
}
