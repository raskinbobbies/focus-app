using System.Globalization;
using System.Text;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public class TaskProtocolTests
{
    const string IdLower = "0123456789abcdef0123456789abcdef";
    const string IdUpper = "0123456789ABCDEF0123456789ABCDEF";
    const string MailHex = "000000001A2B3C4D5E6F";

    static (TaskRequest? Request, TaskError Error) Read(string json) => TaskProtocol.Read(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Reads_valid_requests_with_and_without_mail()
    {
        Assert.Equal((new TaskRequest(IdLower, "Send Sarah the Q3 numbers", MailHex), TaskError.None),
            Read($$"""{"v":1,"op":"open-task","task":"{{IdUpper}}","title":"Send Sarah the Q3 numbers","mail":"{{MailHex}}"}"""));
        Assert.Equal((new TaskRequest(IdLower, "Draft memo", null), TaskError.None),
            Read($$"""{"v":1,"op":"open-task","task":"{{IdLower}}","title":"Draft memo"}"""));
        Assert.Equal((new TaskRequest(IdLower, "Null mail", null), TaskError.None),
            Read($$"""{"v":1,"op":"open-task","task":"{{IdLower}}","title":"Null mail","mail":null}""" + "\n"));
        // Empty title string is valid and falls back to "Task".
        Assert.Equal((new TaskRequest(IdLower, "Task", null), TaskError.None),
            Read($$"""{"v":1,"op":"open-task","task":"{{IdLower}}","title":"   "}"""));
    }

    [Theory]
    [InlineData("""{"v":2,"op":"later","more":true}""")]
    [InlineData("""{"v":0,"op":"open-task"}""")]
    [InlineData("""{"v":-1}""")]
    public void Answers_version_mismatch_regardless_of_other_flat_fields(string json) =>
        Assert.Equal((null, TaskError.Version), Read(json));

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x" """)] // cut off
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x"} {}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x",}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x"/**/}""")]
    [InlineData("""{"v":1,"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x"}""")] // duplicate
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x","extra":1}""")] // unknown
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":{"a":1}}""")] // depth > 1
    [InlineData("""{"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x"}""")] // missing v
    [InlineData("""{"v":"1","op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x"}""")]
    [InlineData("""{"v":1.5,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x"}""")]
    [InlineData("""{"v":99999999999,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x"}""")]
    [InlineData("""{"v":1,"op":"Open-Task","task":"0123456789abcdef0123456789abcdef","title":"x"}""")]
    [InlineData("""{"v":1,"op":"list","task":"0123456789abcdef0123456789abcdef","title":"x"}""")]
    [InlineData("""{"v":1,"task":"0123456789abcdef0123456789abcdef","title":"x"}""")] // missing op
    [InlineData("""{"v":1,"op":"open-task","title":"x"}""")] // missing task
    [InlineData("""{"v":1,"op":"open-task","task":"01234567-89ab-cdef-0123-456789abcdef","title":"x"}""")]
    [InlineData("""{"v":1,"op":"open-task","task":" 0123456789abcdef0123456789abcdef","title":"x"}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdeg","title":"x"}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef"}""")] // missing title
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":null}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":42}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"\ud800"}""")] // lone surrogate
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x","mail":""}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x","mail":"xyz"}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x","mail":" abcd"}""")]
    [InlineData("""{"v":1,"op":"open-task","task":"0123456789abcdef0123456789abcdef","title":"x","mail":123}""")]
    public void Refuses_malformed_requests_without_error(string json) => Assert.Equal(default, Read(json));

    [Fact]
    public void Refuses_invalid_utf8_bom_and_oversized_messages()
    {
        byte[] badUtf8 = [.. "{\"v\":1,\"op\":\"open-task\",\"task\":\"0123456789abcdef0123456789abcdef\",\"title\":\""u8, 0xFF, .. "\"}"u8];
        Assert.Equal(default, TaskProtocol.Read(badUtf8));
        var ok = $$"""{"v":1,"op":"open-task","task":"{{IdLower}}","title":"ok"}""";
        byte[] withBom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(ok)];
        Assert.Equal(default, TaskProtocol.Read(withBom));
        Assert.NotNull(Read(ok.PadRight(TaskProtocol.MaxRequest)).Request);
        Assert.Equal(default, Read(ok.PadRight(TaskProtocol.MaxRequest + 1)));
    }

    [Fact]
    public void Cleans_title_stripping_controls_bidi_and_truncating_by_grapheme()
    {
        Assert.Equal("Hello World", TaskProtocol.CleanTitle("  Hello\r\n\t\0\u001F\u007F \u061C\u200E\u200F\u202A\u202E\u2066\u2069World  "));
        Assert.Equal("Task", TaskProtocol.CleanTitle(""));
        Assert.Equal("Task", TaskProtocol.CleanTitle(" \r\n\t\u202E\u2066 "));
        // 99 'a' + 1 emoji (surrogate pair) + 1 combining sequence: truncated to 100 text elements, keeping emoji intact.
        var emojis = new string('a', 99) + "😀" + "e\u0301";
        var cut = TaskProtocol.CleanTitle(emojis);
        Assert.Equal(new string('a', 99) + "😀", cut);
        Assert.Equal(TaskProtocol.MaxTitle, new StringInfo(cut).LengthInTextElements);
        // 101 ZWJ family emojis: truncated cleanly to 100 without splitting any cluster.
        var family = string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 101));
        var cutFamily = TaskProtocol.CleanTitle(family);
        Assert.Equal(TaskProtocol.MaxTitle, new StringInfo(cutFamily).LengthInTextElements);
        Assert.Equal(string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 100)), cutFamily);
    }

    [Fact]
    public void Formats_replies_as_utf8_no_bom_newline_terminated_json()
    {
        static string Decode(byte[] bytes)
        {
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal((byte)'\n', bytes[^1]);
            return Encoding.UTF8.GetString(bytes);
        }

        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"opened\"}\n", Decode(TaskProtocol.Opened()));
        Assert.Equal("{\"v\":1,\"ok\":true,\"result\":\"asking\"}\n", Decode(TaskProtocol.Asking()));
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"busy\"}\n", Decode(TaskProtocol.Failed(TaskError.Busy)));
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"version\"}\n", Decode(TaskProtocol.Failed(TaskError.Version)));
        Assert.Equal("{\"v\":1,\"ok\":false,\"error\":\"quitting\"}\n", Decode(TaskProtocol.Failed(TaskError.Quitting)));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskProtocol.Failed(TaskError.None));
    }

    [Fact]
    public void Pipe_name_includes_session_id() =>
        Assert.Equal("FocusApp.Tasks.v1.42", TaskProtocol.PipeName(42));
}
