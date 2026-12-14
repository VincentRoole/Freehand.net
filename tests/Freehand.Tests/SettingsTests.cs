using System.Collections;
using Freehand.Agents.Host;
using Freehand.Anthropic;
using Freehand.OpenAI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Настройки программы <c>freehand-agents</c>: источники, приоритет, выбор провайдера, лимиты.</summary>
public sealed class SettingsTests : IDisposable
{
    private const string Full = """
        {
          "Freehand": {
            "Provider": "OpenAI", "ApiKey": "file-key", "Model": "file-model", "BaseUrl": "http://file.example/v1",
            "ContextTokenLimit": 111000, "ResponseTokenLimit": 2222
          }
        }
        """;

    private static readonly Dictionary<string, string?> NoArguments = [];
    private readonly string directory = Directory.CreateTempSubdirectory("freehand-settings-").FullName;

    public void Dispose() => Directory.Delete(this.directory, recursive: true);

    [Fact]
    public void Load_BindsFreehandSection()
    {
        File.WriteAllText(Path.Combine(this.directory, "appsettings.json"), Full);

        var (settings, _) = FreehandSettings.Load(this.directory, NoArguments, new Hashtable());

        Assert.Equal("OpenAI", settings.Provider);
        Assert.Equal("file-key", settings.ApiKey);
        Assert.Equal("file-model", settings.Model);
        Assert.Equal("http://file.example/v1", settings.BaseUrl);
        Assert.Equal(111000, settings.ContextTokenLimit);
        Assert.Equal(2222, settings.ResponseTokenLimit);
    }

    [Fact]
    public void Load_PriorityIsFileThenLocalThenEnvironmentThenArguments()
    {
        File.WriteAllText(Path.Combine(this.directory, "appsettings.json"), Full);
        File.WriteAllText(
            Path.Combine(this.directory, "appsettings.Local.json"),
            """{ "Freehand": { "ApiKey": "local-key", "Model": "local-model", "BaseUrl": "http://local.example" } }""");
        var environment = new Hashtable
        {
            ["FREEHAND_MODEL"] = "env-model",
            ["FREEHAND_BASE_URL"] = "http://env.example",
            ["FREEHAND_PROVIDER"] = "",
        };
        var arguments = new Dictionary<string, string?> { ["Model"] = "arg-model" };

        var (settings, _) = FreehandSettings.Load(this.directory, arguments, environment);

        Assert.Equal("OpenAI", settings.Provider);             // пустая переменная не затирает файл
        Assert.Equal("local-key", settings.ApiKey);            // Local перекрывает appsettings.json
        Assert.Equal("http://env.example", settings.BaseUrl);  // окружение перекрывает Local
        Assert.Equal("arg-model", settings.Model);             // аргумент перекрывает всё
    }

    [Theory]
    [InlineData("FREEHAND_APIKEY")]
    [InlineData("FREEHAND_API_KEY")]
    public void Load_ApiKeyFromEnvironment(string name)
    {
        File.WriteAllText(Path.Combine(this.directory, "appsettings.json"), Full);

        var (settings, _) = FreehandSettings.Load(this.directory, NoArguments, new Hashtable { [name] = "env-key" });

        Assert.Equal("env-key", settings.ApiKey);
    }

    [Theory]
    [InlineData("OpenAI", "openai-env-key")]
    [InlineData("Anthropic", "")]
    public void Load_OpenAIVariablesApplyOnlyToOpenAI(string provider, string expectedKey)
    {
        File.WriteAllText(
            Path.Combine(this.directory, "appsettings.json"),
            $$"""{ "Freehand": { "Provider": "{{provider}}", "ApiKey": "" } }""");

        var (settings, _) = FreehandSettings.Load(
            this.directory, NoArguments, new Hashtable { ["OPENAI_API_KEY"] = "openai-env-key" });

        Assert.Equal(expectedKey, settings.ApiKey);
    }

    [Theory]
    [InlineData("openai", typeof(OpenAIChatClientProvider))]
    [InlineData("OPENAI", typeof(OpenAIChatClientProvider))]
    [InlineData("anthropic", typeof(AnthropicChatClientProvider))]
    [InlineData("Anthropic", typeof(AnthropicChatClientProvider))]
    public void Resolve_SelectsProviderIgnoringCase_AndCreatesClient(string name, Type expected)
    {
        var settings = new FreehandSettings { Provider = name, ApiKey = "key", Model = "model" };

        var (provider, connection) = settings.Resolve();
        using var client = provider.CreateChatClient(connection);

        Assert.IsType(expected, provider);
        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("Gemini", "key", "model", null, "OpenAI, Anthropic")]
    [InlineData("", "key", "model", null, "OpenAI, Anthropic")]
    [InlineData("OpenAI", "  ", "model", null, "ключ API")]
    [InlineData("Anthropic", "key", "", null, "модель")]
    [InlineData("OpenAI", "key", "model", "localhost:11434", "BaseUrl")]
    public void Resolve_InvalidSettings_ExplainsWhatIsWrong(string name, string key, string model, string? baseUrl, string expected)
    {
        var settings = new FreehandSettings { Provider = name, ApiKey = key, Model = model, BaseUrl = baseUrl };

        var error = Assert.Throws<ArgumentException>(() => settings.Resolve());

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void CreateAgentOptions_PassesBothLimits()
    {
        var settings = new FreehandSettings { ContextTokenLimit = 111000, ResponseTokenLimit = 2222 };

        var options = settings.CreateAgentOptions("session", "work", 30);

        Assert.Equal(111000, options.ContextWindow);
        Assert.Equal(2222, options.ChatOptions!.MaxOutputTokens);
    }

    [Fact]
    public void CommittedAppSettings_HaveNoKey()
    {
        var (settings, configuration) = FreehandSettings.Load(AppContext.BaseDirectory, NoArguments, new Hashtable());

        // appsettings.json копируется рядом с тестами из хост-программы; локальный файл разработчика здесь не читается.
        var committed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        Assert.Contains("\"ApiKey\": \"\"", committed);
        Assert.NotEmpty(configuration.GetSection("Serilog:WriteTo").GetChildren());
        Assert.NotNull(settings);
    }
}
