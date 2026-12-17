using System.Collections;
using Freehand.Agents.Host;
using Freehand.Anthropic;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Настройки программы <c>freehand-agents</c>: источники, приоритет, выбор провайдера, лимиты.</summary>
public sealed class SettingsTests : IDisposable
{
    private const string LocalModel = "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M";

    private const string Full = """
        {
          "Freehand": {
            "Provider": "local-ai", "Model": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M",
            "Providers": {
              "local-ai": {
                "Type": "OpenAI", "BaseUrl": "http://localhost:38000/v1",
                "Models": [ { "Id": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M", "Name": "Qwen", "ContextLimit": 65536, "OutputLimit": 16384 } ]
              },
              "openai": { "Type": "openai", "ApiKey": "file-key", "Models": [ { "Id": "gpt-x" }, { "Id": "gpt-y" } ] },
              "anthropic": { "Type": "Anthropic", "ApiKey": "file-key", "Models": [ { "Id": "claude-x", "OutputLimit": 100 } ] },
              "broken": { "Type": "Gemini", "ApiKey": "k" }
            }
          }
        }
        """;

    private static readonly Dictionary<string, string?> NoArguments = [];
    private readonly string directory = Directory.CreateTempSubdirectory("freehand-settings-").FullName;

    public SettingsTests() => File.WriteAllText(Path.Combine(this.directory, "appsettings.json"), Full);

    public void Dispose() => Directory.Delete(this.directory, recursive: true);

    private FreehandSettings Load(Dictionary<string, string?>? arguments = null, Hashtable? environment = null) =>
        FreehandSettings.Load(this.directory, arguments ?? NoArguments, environment ?? []).Settings;

    [Fact]
    public void Resolve_ModelIdWithColonAndSlash_GetsItsLimits_AndReachesClientUnchanged()
    {
        var selection = this.Load().Resolve();
        using var client = selection.Provider.CreateChatClient(selection.Connection);
        var options = selection.CreateAgentOptions("session", "work", 30);

        Assert.Equal(LocalModel, selection.Connection.Model);
        Assert.Equal(LocalModel, client.GetService<ChatClientMetadata>()!.DefaultModelId);
        Assert.True(selection.ModelListed);
        Assert.Equal(65536, options.ContextWindow);
        Assert.Equal(16384, options.ChatOptions!.MaxOutputTokens);
        Assert.Equal("no-key", selection.Connection.ApiKey);   // локальный сервер: пустой ключ — не ошибка
    }

    [Fact]
    public void Load_PriorityIsFileThenLocalThenEnvironmentThenArguments()
    {
        File.WriteAllText(
            Path.Combine(this.directory, "appsettings.Local.json"),
            """{ "Freehand": { "Model": "local-model", "Providers": { "local-ai": { "ApiKey": "local-key", "BaseUrl": "http://local.example" } } } }""");
        var environment = new Hashtable
        {
            ["FREEHAND_MODEL"] = "env-model",
            ["FREEHAND_BASE_URL"] = "http://env.example",
            ["FREEHAND_PROVIDER"] = "",
        };

        var selection = this.Load(new() { ["Model"] = "arg-model" }, environment).Resolve();

        Assert.Equal("local-ai", selection.Name);                                    // пустая переменная не затирает файл
        Assert.Equal("no-key", selection.Connection.ApiKey);                         // ключ подключения — не на чужой адрес
        Assert.Equal("http://env.example/", selection.Connection.BaseUrl!.ToString()); // окружение перекрывает Local
        Assert.Equal("arg-model", selection.Connection.Model);                       // аргумент перекрывает всё
        Assert.False(selection.ModelListed);
        Assert.Null(selection.ContextLimit);
    }

    [Theory]
    [InlineData("openai", "FREEHAND_APIKEY", "env-key")]
    [InlineData("openai", "FREEHAND_API_KEY", "env-key")]
    [InlineData("local-ai", "FREEHAND_Providers__local-ai__ApiKey", "env-key")]
    [InlineData("local-ai", "FREEHAND_APIKEY", "no-key")]   // общий ключ не уходит на свой endpoint подключения
    public void Load_ApiKeyFromEnvironment(string provider, string variable, string expected)
    {
        var selection = this.Load(new() { ["Provider"] = provider }, new() { [variable] = "env-key" }).Resolve();

        Assert.Equal(expected, selection.Connection.ApiKey);
    }

    [Theory]
    [InlineData(null, "no-key")]        // ключ из файла не уходит на перекрытый адрес
    [InlineData("env-key", "env-key")]  // ключ и адрес, заданные извне, — пара
    public void Resolve_OverriddenBaseUrl_GetsOnlyExternalKey(string? externalKey, string expected)
    {
        var environment = new Hashtable { ["FREEHAND_BASE_URL"] = "http://other.example", ["FREEHAND_APIKEY"] = externalKey };

        var selection = this.Load(new() { ["Provider"] = "openai" }, environment).Resolve();

        Assert.Equal(expected, selection.Connection.ApiKey);
    }

    [Fact]
    public void Load_OpenAIBaseUrl_IsNotAppliedToConnectionWithItsOwnKey()
    {
        var environment = new Hashtable { ["OPENAI_BASE_URL"] = "http://other.example" };

        var selection = this.Load(new() { ["Provider"] = "openai" }, environment).Resolve();

        Assert.Equal("file-key", selection.Connection.ApiKey);
        Assert.Null(selection.Connection.BaseUrl);
    }

    [Theory]
    [InlineData("openai", "gpt-x")]
    [InlineData("ANTHROPIC", "claude-x")]
    public void Load_ProviderArgumentWithoutModel_TakesFirstModelOfThatConnection(string name, string expected)
    {
        var selection = this.Load(new() { ["Provider"] = name }).Resolve();

        Assert.Equal(expected, selection.Connection.Model);
    }

    [Fact]
    public void Load_OpenAIVariables_ApplyOnlyToCloudOpenAI()
    {
        File.WriteAllText(
            Path.Combine(this.directory, "appsettings.Local.json"),
            """{ "Freehand": { "Providers": { "openai": { "ApiKey": "" } } } }""");
        var environment = new Hashtable { ["OPENAI_API_KEY"] = "openai-env-key" };

        var cloud = this.Load(new() { ["Provider"] = "openai" }, environment).Resolve();
        var local = this.Load(environment: environment).Resolve();

        Assert.Equal("openai-env-key", cloud.Connection.ApiKey);
        Assert.Equal("no-key", local.Connection.ApiKey);   // ключ OpenAI не уходит на локальный сервер
    }

    [Theory]
    [InlineData("openai", typeof(OpenAIChatClientProvider))]
    [InlineData("OPENAI", typeof(OpenAIChatClientProvider))]
    [InlineData("Anthropic", typeof(AnthropicChatClientProvider))]
    public void Resolve_SelectsConnectionIgnoringCase_AndCreatesClient(string name, Type expected)
    {
        var selection = this.Load(new() { ["Provider"] = name }).Resolve();
        using var client = selection.Provider.CreateChatClient(selection.Connection);

        Assert.IsType(expected, selection.Provider);
        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("Provider", "gemini", "anthropic, broken, local-ai, openai")]
    [InlineData("Provider", "broken", "OpenAI, OpenAI Responses, Anthropic")]
    [InlineData("BaseUrl", "localhost:11434", "BaseUrl")]
    [InlineData("ResponseTokenLimit", "0", "больше нуля")]
    public void Resolve_InvalidSettings_ExplainsWhatIsWrong(string key, string value, string expected)
    {
        var error = Assert.Throws<ArgumentException>(() => this.Load(new() { [key] = value }).Resolve());

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Resolve_CloudConnectionWithoutKey_IsAnError()
    {
        File.WriteAllText(
            Path.Combine(this.directory, "appsettings.Local.json"),
            """{ "Freehand": { "Providers": { "anthropic": { "ApiKey": "  " } } } }""");

        var error = Assert.Throws<ArgumentException>(() => this.Load(new() { ["Provider"] = "anthropic" }).Resolve());

        Assert.Contains("ключ API", error.Message);
    }

    [Fact]
    public void Resolve_SectionLimits_OverrideModelLimits()
    {
        var selection = this.Load(new() { ["ContextTokenLimit"] = "111000", ["ResponseTokenLimit"] = "2222" }).Resolve();

        Assert.Equal(111000, selection.ContextLimit);
        Assert.Equal(2222, selection.OutputLimit);
    }

    [Fact]
    public void CommittedAppSettings_DefaultToLocalModelWithUserLimits_AndHaveNoKeys()
    {
        // appsettings.json копируется рядом с тестами из хост-программы.
        var committed = Directory.CreateTempSubdirectory("freehand-committed-").FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(committed, "appsettings.json"));
        try
        {
            var (settings, configuration) = FreehandSettings.Load(committed, NoArguments, new Hashtable());
            var selection = settings.Resolve();

            Assert.Equal("local-ai", selection.Name);
            Assert.Equal(LocalModel, selection.Connection.Model);
            Assert.Equal("http://localhost:38000/v1", selection.Connection.BaseUrl!.ToString());
            Assert.Equal(65536, selection.ContextLimit);
            Assert.Equal(16384, selection.OutputLimit);
            Assert.Equal(["anthropic", "local-ai", "openai"], settings.Providers.Keys.Order());
            Assert.All(settings.Providers.Values, p => Assert.Equal(string.Empty, p.ApiKey));
            Assert.NotEmpty(configuration.GetSection("Serilog:WriteTo").GetChildren());
        }
        finally
        {
            Directory.Delete(committed, recursive: true);
        }
    }
}
