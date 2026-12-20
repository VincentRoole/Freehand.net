using System.Text.Json.Nodes;
using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>扩展配置字段（workbench.validate_advanced）的边界校验：每个字段接受的形状与拒绝时的报错文字。</summary>
public sealed class ConnectionsValidationTests
{
    [Theory]
    [InlineData("""{"compaction":{}}""", null)]
    [InlineData("""{"compaction":1}""", "compaction must be a JSON object.")]
    [InlineData("""{"request_extra":{"a":1}}""", null)]
    [InlineData("""{"request_extra":1}""", "request_extra must be a JSON object.")]
    [InlineData("""{"shell_environment_policy":{}}""", null)]
    [InlineData("""{"shell_environment_policy":1}""", "shell_environment_policy must be a JSON object.")]
    [InlineData("""{"shell_environment_policy":{"bogus":1}}""", "unknown shell_environment_policy setting")]
    [InlineData("""{"api_base":"https://api.example.com/v1/"}""", null)]
    [InlineData("""{"api_base":"http://localhost:8080/v1"}""", null)]
    [InlineData("""{"api_base":5}""", "An endpoint must be a URL.")]
    [InlineData("""{"api_base":"ftp://x"}""", "Use an http(s) endpoint without credentials, query parameters or fragments.")]
    [InlineData("""{"api_base":"https://u:p@example.com"}""", "Use an http(s) endpoint without credentials, query parameters or fragments.")]
    [InlineData("""{"api_base":"http://example.com"}""", "Remote endpoints must use HTTPS. HTTP is allowed only on loopback.")]
    [InlineData("""{"gateway":{"api_base":"https://g","api_key_env":"GW_KEY"}}""", null)]
    [InlineData("""{"gateway":{"api_base":"https://g","api_key_env":"GW_KEY","accounts":{"gw-":"team"},"anthropic_api_base":"https://a"}}""", null)]
    [InlineData("""{"gateway":{"api_base":"https://g"}}""", null)]
    [InlineData("""{"gateway":[1]}""", "Gateway uses api_base, api_key_env, accounts and optional anthropic_api_base.")]
    [InlineData("""{"gateway":{"api_base":"https://g","extra":1}}""", "Gateway uses api_base, api_key_env, accounts and optional anthropic_api_base.")]
    [InlineData("""{"gateway":{"api_key_env":"GW_KEY"}}""", "An endpoint must be a URL.")]
    [InlineData("""{"gateway":{"api_base":"https://g","anthropic_api_base":5}}""", "An endpoint must be a URL.")]
    [InlineData("""{"gateway":{"api_base":"https://g","accounts":[1]}}""", "Gateway accounts must map model prefixes to account names.")]
    [InlineData("""{"gateway":{"api_base":"https://g","accounts":{"a":1}}}""", "Gateway accounts must map model prefixes to account names.")]
    [InlineData("""{"gateway":{"api_base":"https://g","api_key_env":"1BAD"}}""", "Choose the environment variable containing the gateway key.")]
    [InlineData("""{"gateway":{"api_base":"https://g","api_key_env":7}}""", "Choose the environment variable containing the gateway key.")]
    [InlineData("""{"provider":"anthropic"}""", null)]
    [InlineData("""{"provider":"github-copilot"}""", null)]
    [InlineData("""{"provider":"openai"}""", "Unknown provider.")]
    [InlineData("""{"provider":5}""", "Unknown provider.")]
    [InlineData("""{"auth":"chatgpt"}""", null)]
    [InlineData("""{"auth":"oauth"}""", "Unknown authentication method.")]
    [InlineData("""{"api_key_env":"MY_KEY"}""", null)]
    [InlineData("""{"api_key_env":"bad-name"}""", "Choose the environment variable containing the API key.")]
    [InlineData("""{"service_tier":"priority"}""", null)]
    [InlineData("""{"service_tier":""}""", "Service tier must be a nonempty name, or null to leave it unspecified.")]
    [InlineData("""{"service_tier":"a b"}""", "Service tier must be a nonempty name, or null to leave it unspecified.")]
    [InlineData("""{"context_window":200000}""", null)]
    [InlineData("""{"context_window":0}""", "Invalid context_window token limit.")]
    [InlineData("""{"context_window":1.5}""", "Invalid context_window token limit.")]
    [InlineData("""{"context_window":"5"}""", "Invalid context_window token limit.")]
    [InlineData("""{"max_output_tokens":100000001}""", "Invalid max_output_tokens token limit.")]
    [InlineData("""{"image_max_bytes":2048}""", null)]
    [InlineData("""{"image_max_bytes":1023}""", "Invalid image byte limit.")]
    [InlineData("""{"image_max_bytes":4000001}""", "Invalid image byte limit.")]
    [InlineData("""{"model_options":{"m":{"context_window":1000,"reasoning_effort":"high"}}}""", null)]
    [InlineData("""{"model_options":[1]}""", "Model options must be an object of model IDs.")]
    [InlineData("""{"model_options":{"m":{"bogus":1}}}""", "Invalid model options.")]
    [InlineData("""{"model_options":{"":{"context_window":1}}}""", "Invalid model options.")]
    [InlineData("""{"model_options":{"m":{"context_window":0}}}""", "Invalid context_window token limit.")]
    [InlineData("""{"bash_timeout_s":30}""", null)]
    [InlineData("""{"bash_timeout_s":0.5}""", "bash_timeout_s must be 1–86400 seconds.")]
    [InlineData("""{"bash_timeout_s":86401}""", "bash_timeout_s must be 1–86400 seconds.")]
    [InlineData("""{"bash_timeout_s":"30"}""", "bash_timeout_s must be 1–86400 seconds.")]
    [InlineData("""{"retry_budget_s":0}""", "retry_budget_s must be 1–86400 seconds.")]
    [InlineData("""{"request_max_retries":0}""", null)]
    [InlineData("""{"request_max_retries":101}""", "request_max_retries must be 0–100 retries.")]
    [InlineData("""{"stream_max_retries":1.5}""", "stream_max_retries must be 0–100 retries.")]
    [InlineData("""{"stream_idle_timeout_ms":1}""", null)]
    [InlineData("""{"stream_idle_timeout_ms":0}""", "stream_idle_timeout_ms must be 1–86400000 milliseconds.")]
    [InlineData("""{"sandbox":false}""", null)]
    [InlineData("""{"sandbox":"true"}""", "sandbox must be true or false.")]
    [InlineData("""{"unbounded_connection_retries":1}""", "unbounded_connection_retries must be true or false.")]
    [InlineData("""{"note":"anything"}""", null)]
    [InlineData("""{"note":5}""", "Invalid note.")]
    [InlineData("""{"provider":null,"model":null}""", null)]
    [InlineData("""{}""", null)]
    public void ValidateAdvanced_AcceptsValidShapes_AndNamesTheFieldItRejects(string json, string? message)
    {
        var values = (JsonObject)JsonNode.Parse(json)!;

        if (message is null)
        {
            Connections.ValidateAdvanced(values);
        }
        else
        {
            Assert.Equal(message, Assert.Throws<WorkbenchException>(() => Connections.ValidateAdvanced(values)).Message);
        }
    }

    [Fact]
    public void ValidateAdvanced_ChecksTheLengthLimits()
    {
        Connections.ValidateAdvanced(new JsonObject { ["service_tier"] = new string('a', 100), ["note"] = new string('n', 1000) });
        Assert.Equal("Service tier must be a nonempty name, or null to leave it unspecified.",
            Assert.Throws<WorkbenchException>(() => Connections.ValidateAdvanced(new JsonObject { ["service_tier"] = new string('a', 101) })).Message);
        Assert.Equal("Invalid note.",
            Assert.Throws<WorkbenchException>(() => Connections.ValidateAdvanced(new JsonObject { ["note"] = new string('n', 1001) })).Message);

        var accounts = new JsonObject();
        for (var i = 0; i < 101; i++)
        {
            accounts["p" + i] = "team";
        }

        var gateway = new JsonObject { ["api_base"] = "https://g", ["accounts"] = accounts };
        Assert.Equal("Gateway accounts must map model prefixes to account names.",
            Assert.Throws<WorkbenchException>(() => Connections.ValidateAdvanced(new JsonObject { ["gateway"] = gateway })).Message);
    }

    [Fact]
    public void ReadChange_ParsesEachOperation_AndRejectsMalformedRequestsByName()
    {
        var save = Connections.ReadChange(Json("""{"name":"  Local  ","key":" k ","default":true,"config":{"provider":"openai-chat","auth":"none","model":"m"}}"""));
        Assert.Equal("save", save.Operation);
        Assert.Null(save.Id);
        Assert.Equal("Local", save.Name);
        Assert.Equal("k", save.Key);
        Assert.True(save.MakeDefault);
        Assert.False(save.RemoveKey);
        Assert.Equal("none", save.Config!["auth"]!.GetValue<string>());

        var models = Connections.ReadChange(Json("""{"operation":"models","id":"ab-1","models":[" a ","a","b"]}"""));
        Assert.Equal("models", models.Operation);
        Assert.Equal("ab-1", models.Id);
        Assert.Equal(["a", "b"], models.Models);

        var delete = Connections.ReadChange(Json("""{"operation":"delete","id":"x","confirm":true}"""));
        Assert.True(delete.Confirm);
        Assert.Null(delete.Config);

        Assert.Equal("Unknown connection operation.", Reject("""{"operation":"bogus"}"""));
        Assert.Equal("confirm must be true or false.", Reject("""{"operation":"delete","confirm":"yes"}"""));
        Assert.Equal("default must be true or false.", Reject("""{"default":1}"""));
        Assert.Equal("Invalid connection ID.", Reject("""{"operation":"delete","id":"bad id"}"""));
        Assert.Equal("Invalid connection ID.", Reject("""{"operation":"activate","id":5}"""));
        Assert.Equal("Unknown connection setting.", Reject("""{"name":"n"}"""));
        Assert.Equal("Name the connection (1–80 characters).", Reject("""{"name":"  ","config":{"provider":"copilot"}}"""));
        Assert.Equal("Invalid API key.", Reject("""{"name":"n","key":"  ","config":{"provider":"openai-chat"}}"""));
        Assert.Equal("Use GitHub Copilot sign-in instead of saving an API key.", Reject("""{"name":"n","key":"k","config":{"provider":"copilot"}}"""));
        Assert.Equal("Choose either replacing or removing the key.", Reject("""{"name":"n","key":"k","remove_key":true,"config":{"provider":"openai-chat"}}"""));
        Assert.Equal("models is a list of model IDs.", Reject("""{"operation":"models","id":"a"}"""));
        Assert.Equal("Choose a connection.", Reject("""{"operation":"models","models":[]}"""));
    }

    private static JsonObject Json(string text) => (JsonObject)JsonNode.Parse(text)!;

    private static string Reject(string text) =>
        Assert.Throws<WorkbenchException>(() => Connections.ReadChange(Json(text))).Message;
}
