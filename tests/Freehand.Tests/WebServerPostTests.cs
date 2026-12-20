using System.Text.Json.Nodes;
using Freehand.Web;
using Xunit;
using WebException = Freehand.Web.WebException;

namespace Freehand.Tests;

/// <summary>POST 表单在边界上的解析：MCP 服务器条目与请求图片。</summary>
public sealed class WebServerPostTests
{
    [Fact]
    public void McpSpec_HttpServersGetUrlAndHeaders_CommandsGetArgvAndEnv()
    {
        var http = WebJson.Obj(("url", "https://mcp.example/sse"), ("pairs", new JsonObject { ["Authorization"] = "Bearer x", ["n"] = 1 }));
        var spec = WebServer.McpSpec(http);
        Assert.Equal("https://mcp.example/sse", spec["url"]!.GetValue<string>());
        Assert.Equal("Bearer x", spec["headers"]!["Authorization"]!.GetValue<string>());
        Assert.False(spec["headers"]!.AsObject().ContainsKey("n"));

        var form = WebJson.Obj(("command_line", "npx -y \"@scope/server name\""), ("pairs_line", "TOKEN=abc OTHER=\"two words\""));
        var command = WebServer.McpSpec(form);
        Assert.Equal("npx", command["command"]!.GetValue<string>());
        Assert.Equal(["-y", "@scope/server name"], command["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Equal("abc", command["env"]!["TOKEN"]!.GetValue<string>());
        Assert.Equal("two words", command["env"]!["OTHER"]!.GetValue<string>());
        // 表单解析结果写回 data，重复解析得到同样的条目。
        Assert.Equal(command.ToJsonString(), WebServer.McpSpec(form).ToJsonString());

        var argv = WebJson.Obj(("argv", new JsonArray("node", "server.js", "--port", "8080")));
        var plain = WebServer.McpSpec(argv);
        Assert.Equal("node", plain["command"]!.GetValue<string>());
        Assert.Equal(3, plain["args"]!.AsArray().Count);
        Assert.False(plain.ContainsKey("env"));

        Assert.Equal(400, Assert.Throws<WebException>(() => WebServer.McpSpec(WebJson.Obj(("name", "x")))).Status);
        var quotes = Assert.Throws<WorkbenchException>(() => WebServer.McpSpec(WebJson.Obj(("command_line", "\"open"))));
        Assert.Contains("quotes", quotes.Message);
        Assert.Throws<WorkbenchException>(() => WebServer.McpSpec(WebJson.Obj(("command_line", "run"), ("pairs_line", "NOEQUALS"))));
    }

    [Fact]
    public void Images_AreDecodedFromBase64_WithSizeAndFormatErrors()
    {
        var (name, data) = WebServer.DecodeImage(new JsonObject { ["name"] = "shot.png", ["data"] = Convert.ToBase64String(new byte[] { 1, 2 }) });
        Assert.Equal("shot.png", name);
        Assert.Equal(new byte[] { 1, 2 }, data);
        Assert.Equal("image", WebServer.DecodeImage(new JsonObject { ["data"] = "" }).Name);
        Assert.Equal(400, Assert.Throws<WebException>(() => WebServer.DecodeImage(new JsonObject { ["data"] = "***" })).Status);
        var big = new JsonObject { ["name"] = "big.jpg", ["data"] = Convert.ToBase64String(new byte[SessionStore.ImageOutputMax + 1]) };
        var tooLarge = Assert.Throws<WebException>(() => WebServer.DecodeImage(big));
        Assert.Equal(413, tooLarge.Status);
        Assert.Contains("big.jpg", tooLarge.Message);
    }
}
