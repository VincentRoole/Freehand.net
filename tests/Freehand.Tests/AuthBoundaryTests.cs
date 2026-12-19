using System.ClientModel.Primitives;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using Xunit;

namespace Freehand.Tests;

/// <summary>外部数据进入系统的边界：ADC 凭据文件的解析、ChatGPT 请求输入的构造。</summary>
public sealed class AuthBoundaryTests
{
    [Fact]
    public void AdcFile_IsParsedOnceIntoAuthorizedUserOrServiceAccount_OtherwiseRejected()
    {
        var user = Assert.IsType<GoogleAuth.AuthorizedUserCredential>(GoogleAuth.ParseCredential(new JsonObject
        {
            ["type"] = "authorized_user", ["client_id"] = "cid", ["client_secret"] = "secret", ["refresh_token"] = "rt", ["token_uri"] = "",
        }));
        Assert.Equal(("cid", "secret", "rt", GoogleAuth.DefaultTokenUri), (user.ClientId, user.ClientSecret, user.RefreshToken, user.TokenUri));

        var account = Assert.IsType<GoogleAuth.ServiceAccountCredential>(GoogleAuth.ParseCredential(new JsonObject
        {
            ["type"] = "service_account", ["client_email"] = "sa@p.iam", ["private_key"] = "KEY", ["token_uri"] = "https://tokens.example",
        }));
        Assert.Equal("https://tokens.example", account.TokenUri);

        var incomplete = Assert.Throws<AuthException>(() => GoogleAuth.ParseCredential(new JsonObject
        {
            ["type"] = "authorized_user", ["client_id"] = "cid",
        }));
        Assert.Contains("missing client_id", incomplete.Message);
        var noKey = Assert.Throws<AuthException>(() => GoogleAuth.ParseCredential(new JsonObject
        {
            ["type"] = "service_account", ["client_email"] = "sa@p.iam",
        }));
        Assert.Contains("private_key", noKey.Message);
        var unsupported = Assert.Throws<AuthException>(() => GoogleAuth.ParseCredential(new JsonObject { ["type"] = "external_account" }));
        Assert.Contains("external_account", unsupported.Message);

        var (uri, fields) = GoogleAuth.RefreshFields(user, assertion: null);
        Assert.Equal(GoogleAuth.DefaultTokenUri, uri);
        Assert.Equal(["client_id", "client_secret", "grant_type", "refresh_token"], fields.Keys.Order());
        var (assertionUri, assertionFields) = GoogleAuth.RefreshFields(account, "JWT");
        Assert.Equal("https://tokens.example", assertionUri);
        Assert.Equal("JWT", assertionFields["assertion"]);
        Assert.Equal("urn:ietf:params:oauth:grant-type:jwt-bearer", assertionFields["grant_type"]);
        Assert.Throws<AuthException>(() => GoogleAuth.RefreshFields(account, assertion: null));
        Assert.Throws<AuthException>(() => GoogleAuth.RefreshFields(new GoogleAuth.MetadataCredential("h"), null));
    }

    [Fact]
    public void ResponsesInput_MergesLeadingSystemMessages_AndMapsEachRoleToItsItemType()
    {
        var items = ChatGptResponsesInput.Build(
        [
            new ChatMessage(ChatRole.System, "one"),
            new ChatMessage(ChatRole.System, "two"),
            new ChatMessage(new ChatRole("developer"), "later rule"),
            new ChatMessage(ChatRole.System, "after user"),
            new ChatMessage(ChatRole.User, [new TextContent("look"), new DataContent(new byte[] { 1, 2, 3 }, "image/png"), new UriContent(new Uri("https://x/y.png"), "image/png")]),
            new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "application/pdf")]),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("summary") { ProtectedData = "enc" }]),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("no signature")]),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(string.Empty) { ProtectedData = "enc2" }]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "bash", new Dictionary<string, object?> { ["command"] = "pwd" })]),
            new ChatMessage(ChatRole.Assistant, [new TextContent(string.Empty)]),
            new ChatMessage(ChatRole.Assistant, "final"),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", new JsonObject { ["ok"] = true })]),
        ], out var instructions);

        Assert.Equal("one\n\ntwo", instructions);
        var json = items.Select(item => JsonNode.Parse(ModelReaderWriter.Write(item))!).ToArray();
        Assert.Equal("message", json[0]!["type"]!.GetValue<string>());
        Assert.Equal("developer", json[0]!["role"]!.GetValue<string>());
        Assert.Equal("later rule", json[0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("after user", json[1]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(["input_text", "input_image", "input_image"], json[2]!["content"]!.AsArray().Select(p => p!["type"]!.GetValue<string>()));
        Assert.StartsWith("data:image/png;base64,", json[2]!["content"]![1]!["image_url"]!.GetValue<string>());
        Assert.Equal("https://x/y.png", json[2]!["content"]![2]!["image_url"]!.GetValue<string>());
        Assert.Equal("reasoning", json[3]!["type"]!.GetValue<string>());
        Assert.Equal("enc", json[3]!["encrypted_content"]!.GetValue<string>());
        Assert.Equal("summary", json[3]!["summary"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("reasoning", json[4]!["type"]!.GetValue<string>());
        Assert.Equal("[]", json[4]!["summary"]!.ToJsonString());
        Assert.Equal("function_call", json[5]!["type"]!.GetValue<string>());
        Assert.Equal("c1", json[5]!["call_id"]!.GetValue<string>());
        Assert.Equal("pwd", JsonNode.Parse(json[5]!["arguments"]!.GetValue<string>())!["command"]!.GetValue<string>());
        Assert.Equal("final", json[6]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("function_call_output", json[7]!["type"]!.GetValue<string>());
        Assert.True(JsonNode.Parse(json[7]!["output"]!.GetValue<string>())!["ok"]!.GetValue<bool>());
        Assert.Equal(8, items.Count);

        ChatGptResponsesInput.Build([new ChatMessage(ChatRole.User, "hi")], out var none);
        Assert.Null(none);
        // 只有非图片附件的用户消息不会产生输入项（上面的 application/pdf 消息已被跳过）。
        Assert.Empty(ChatGptResponsesInput.Build([new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "application/pdf")])], out _));
    }

    [Theory]
    [InlineData("ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789  copilot-win32-x64.zip\n", "copilot-win32-x64.zip", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef *copilot-linux-x64.tar.gz\r\n", "copilot-linux-x64.tar.gz", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  other.zip\n", "copilot-win32-x64.zip", null)]
    [InlineData("zz  copilot-win32-x64.zip\n", "copilot-win32-x64.zip", null)]
    [InlineData("", "copilot-win32-x64.zip", null)]
    public void Checksums_MatchTheExactAssetNameWithAFullHexDigest(string checksums, string asset, string? expected)
    {
        Assert.Equal(expected, CopilotRuntime.ChecksumFor(checksums, asset));
    }
}
