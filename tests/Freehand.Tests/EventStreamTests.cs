using System.Text.Json.Nodes;
using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>事件流（SSE）的帧与续传游标、导出文件名：纯函数，不建立连接。</summary>
public sealed class EventStreamTests
{
    [Theory]
    [InlineData("12", "", 12)]
    [InlineData("12", "7", 12)]
    [InlineData("", "7", 7)]
    [InlineData("", "", null)]
    [InlineData("1e3", "", null)]
    [InlineData("-1", "", null)]
    [InlineData(" 5", "", null)]
    [InlineData("99999999999", "", null)]
    public void ResumeAfter_PrefersTheHeader_AndAcceptsOnlyPlainIntegers(string lastEventId, string after, int? expected)
    {
        Assert.Equal(expected, EventStream.ResumeAfter(lastEventId, after));
    }

    [Fact]
    public void Frame_CarriesTheIdAndOneCompactDataLine()
    {
        var withSeq = new JsonObject { ["type"] = "text", ["seq"] = 42, ["delta"] = "привет \"q\"" };
        var withoutSeq = new JsonObject { ["type"] = "x" };

        Assert.Equal("id: 42\ndata: {\"type\":\"text\",\"seq\":42,\"delta\":\"привет \\\"q\\\"\"}\n\n", EventStream.Frame(withSeq));
        Assert.Equal("data: {\"type\":\"x\"}\n\n", EventStream.Frame(withoutSeq));
        Assert.Equal(": ping\n\n", EventStream.Ping);
    }

    [Fact]
    public void Opening_StartsWithHello_AndReplaysMissedEventsInOrder()
    {
        var state = new JsonObject { ["status"] = "idle" };
        var missed = new List<JsonObject> { new() { ["type"] = "a", ["seq"] = 1 }, new() { ["type"] = "b", ["seq"] = 2 } };

        var frames = EventStream.Opening(state, missed, 2).ToList();
        var fresh = EventStream.Opening(state, null, 0).ToList();

        Assert.Equal(3, frames.Count);
        Assert.Equal("hello", frames[0]["type"]!.GetValue<string>());
        Assert.True(frames[0]["resumed"]!.GetValue<bool>());
        Assert.Equal(2, frames[0]["seq"]!.GetValue<int>());
        Assert.Equal("idle", frames[0]["state"]!["status"]!.GetValue<string>());
        Assert.Equal(["a", "b"], frames.Skip(1).Select(f => f["type"]!.GetValue<string>()));
        var hello = Assert.Single(fresh);
        Assert.False(hello["resumed"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("Refactor: parser?", "s1", "md", "Refactor-parser", "freehand-Refactor-parser.md")]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j", "s1", "html", "abcdefghij", "freehand-abcdefghij.html")]
    [InlineData("  ... spaced  title ..  ", "s1", "md", "spaced-title", "freehand-spaced-title.md")]
    [InlineData("___", "s1", "md", "s1", "freehand-s1.md")]
    [InlineData("привет", "s1", "html", "s1", "freehand-%D0%BF%D1%80%D0%B8%D0%B2%D0%B5%D1%82.html")]
    [InlineData("ünïcode name", "s1", "md", "ncode-name", "freehand-%C3%BCn%C3%AFcode-name.md")]
    public void FileName_SanitizesTheTitle_AndFallsBackToTheSessionId(string title, string id, string ext, string plain, string wide)
    {
        Assert.Equal((plain, wide), ExportBuilder.FileName(title, id, ext));
    }

    [Fact]
    public void FileName_TruncatesLongTitlesTo80Characters()
    {
        var (plain, wide) = ExportBuilder.FileName(new string('a', 100), "s1", "md");

        Assert.Equal(new string('a', 80), plain);
        Assert.Equal($"freehand-{new string('a', 80)}.md", Uri.UnescapeDataString(wide));
    }

    [Theory]
    [InlineData(".png", "image/png")]
    [InlineData(".JPG", "image/jpeg")]
    [InlineData(".gif", "image/gif")]
    [InlineData(".webp", "image/webp")]
    [InlineData(".exe", "image/webp")]
    public void ImageKind_FallsBackToWebp(string extension, string mime)
    {
        Assert.Equal(mime, SessionStore.ImageKind(extension));
    }
}
