using System.Text;
using System.Text.Json;
using FocusApp.Browser;
using Xunit;

namespace Focus.Tests;

public class BrowserProtocolTests
{
    const string Id32 = "0123456789abcdef0123456789abcdef";

    static (BrowserRequest? Request, int Id, MoveError Error) Read(string json) => BrowserProtocol.Read(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Reads_each_request()
    {
        Assert.Equal(new BrowserRequest(1, BrowserOp.Views), Read("""{"v":1,"id":1,"op":"views"}""").Request);
        Assert.Equal(new BrowserRequest(2, BrowserOp.Begin), Read("""{"v":1,"id":2,"op":"begin","view":"new"}""").Request);
        Assert.Equal(new BrowserRequest(3, BrowserOp.Begin, Guid.ParseExact(Id32, "N")),
            Read($$"""{"v":1,"id":3,"op":"begin","view":"{{Id32}}"}""").Request);
        Assert.Equal(new BrowserRequest(4, BrowserOp.Complete, Move: Id32), Read($$"""{"v":1,"id":4,"op":"complete","move":"{{Id32}}"}""").Request);
        Assert.Equal(new BrowserRequest(5, BrowserOp.Cancel, Move: Id32), Read($$"""{"op":"cancel","move":"{{Id32}}","id":5,"v":1}""").Request);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"v":1,"id":1,"op":"views" """)] // cut off
    [InlineData("""{"v":1,"id":1,"op":"views"} {}""")]
    [InlineData("""{"v":1,"id":1,"op":"views",}""")]
    [InlineData("""{"v":1,"id":1,"op":"views"/**/}""")]
    [InlineData("""{"v":1,"id":1,"id":2,"op":"views"}""")]
    [InlineData("""{"v":1,"id":1,"op":"views","url":"https://example.com"}""")] // nothing about the page is accepted
    [InlineData("""{"v":1,"id":1,"op":{"a":1}}""")]
    [InlineData("""{"v":1,"id":1,"op":null}""")]
    [InlineData("""{"v":1,"id":1,"op":"Views"}""")]
    [InlineData("""{"v":1,"id":1,"op":"run"}""")]
    [InlineData("""{"v":1,"id":1,"op":"\ud800"}""")]
    [InlineData("""{"v":1,"id":1}""")]
    [InlineData("""{"v":1,"op":"views"}""")]
    [InlineData("""{"v":1,"id":0,"op":"views"}""")]
    [InlineData("""{"v":1,"id":1.5,"op":"views"}""")]
    [InlineData("""{"v":1,"id":99999999999,"op":"views"}""")]
    [InlineData("""{"v":"1","id":1,"op":"views"}""")]
    [InlineData("""{"id":1,"op":"views"}""")]
    [InlineData("""{"v":1,"id":1,"op":"begin"}""")]
    [InlineData("""{"v":1,"id":1,"op":"begin","view":"New"}""")]
    [InlineData("""{"v":1,"id":1,"op":"begin","view":"01234567-89ab-cdef-0123-456789abcdef"}""")]
    [InlineData("""{"v":1,"id":1,"op":"begin","view":" 0123456789abcdef0123456789abcdef"}""")]
    [InlineData("""{"v":1,"id":1,"op":"begin","view":"0123456789abcdef0123456789abcde "}""")]
    [InlineData("""{"v":1,"id":1,"op":"complete","move":"0123456789ABCDEF0123456789ABCDEF"}""")]
    [InlineData("""{"v":1,"id":1,"op":"complete","move":"0123"}""")]
    [InlineData("""{"v":1,"id":1,"op":"complete","view":"new","move":"0123456789abcdef0123456789abcdef"}""")]
    public void Refuses_anything_else(string json) => Assert.Equal(default, Read(json));

    [Fact]
    public void Refuses_bytes_that_are_not_utf8_and_messages_that_are_too_long()
    {
        byte[] bad = [.. "{\"v\":1,\"id\":1,\"op\":\""u8, 0xFF, .. "\"}"u8];
        Assert.Equal(default, BrowserProtocol.Read(bad));
        const string ok = """{"v":1,"id":1,"op":"views"}""";
        Assert.NotNull(Read(ok.PadRight(BrowserProtocol.MaxRequest)).Request);
        Assert.Equal(default, Read(ok.PadRight(BrowserProtocol.MaxRequest + 1)));
    }

    [Fact]
    public void Answers_another_version_whatever_else_it_says() =>
        Assert.Equal((null, 7, MoveError.Version), Read("""{"v":2,"id":7,"op":"later","more":true}"""));

    [Fact]
    public void Writes_replies()
    {
        Assert.Equal("""{"v":1,"id":1,"ok":true,"move":"abc"}""", Encoding.UTF8.GetString(BrowserProtocol.Begun(1, "abc")));
        Assert.Equal("""{"v":1,"id":2,"ok":true}""", Encoding.UTF8.GetString(BrowserProtocol.Done(2)));
        Assert.Equal("""{"v":1,"id":3,"ok":false,"error":"view-gone"}""", Encoding.UTF8.GetString(BrowserProtocol.Failed(3, MoveError.ViewGone)));
    }

    [Fact]
    public void Limits_the_view_list_and_names()
    {
        var name = new string('a', BrowserProtocol.MaxName - 1) + "😀";
        var reply = BrowserProtocol.Views(1, Enumerable.Repeat((Guid.NewGuid(), name, (string?)null), BrowserProtocol.MaxViews + 1));
        using var doc = JsonDocument.Parse(reply);
        var views = doc.RootElement.GetProperty("views");
        Assert.Equal(BrowserProtocol.MaxViews, views.GetArrayLength());
        Assert.Equal(name[..^2], views[0].GetProperty("name").GetString()); // the emoji isn't cut in half
        Assert.False(views[0].TryGetProperty("colour", out _));
    }

    [Fact]
    public void The_largest_reply_fits()
    {
        var name = new string((char)1, BrowserProtocol.MaxName); // six bytes each once escaped
        var reply = BrowserProtocol.Views(int.MaxValue, Enumerable.Repeat((Guid.NewGuid(), name, (string?)new string((char)1, 32)), 100));
        Assert.InRange(reply.Length, 40_000 - 1, BrowserProtocol.MaxReply);
    }
}
