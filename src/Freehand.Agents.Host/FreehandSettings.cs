using System.Collections;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Freehand.Agents.Host;

/// <summary>Раздел <c>Freehand</c> настроек программы <c>freehand-agents</c>.</summary>
public sealed class FreehandSettings
{
    /// <summary>Подключённые провайдеры.</summary>
    public static IReadOnlyList<IChatClientProvider> Providers { get; } =
        [new OpenAIChatClientProvider(), new AnthropicChatClientProvider()];

    /// <summary>Имя провайдера без учёта регистра.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Ключ API. В журнал и сообщения не выводится.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Идентификатор модели.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Свой endpoint; пусто — стандартный адрес провайдера.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Лимит токенов контекста — для строки счётчика.</summary>
    public int? ContextTokenLimit { get; set; }

    /// <summary>Лимит токенов ответа модели.</summary>
    public int? ResponseTokenLimit { get; set; }

    /// <summary>
    /// Читает настройки. Источники по возрастанию приоритета: <c>appsettings.json</c>, <c>appsettings.Local.json</c>,
    /// переменные окружения <c>FREEHAND_*</c>, аргументы командной строки.
    /// </summary>
    /// <param name="directory">Каталог файлов настроек — каталог программы, а не рабочий каталог модели.</param>
    /// <param name="arguments">Заданные аргументами ключи раздела <c>Freehand</c>.</param>
    /// <param name="environment">Переменные окружения.</param>
    public static (FreehandSettings Settings, IConfigurationRoot Configuration) Load(
        string directory, IReadOnlyDictionary<string, string?> arguments, IDictionary environment)
    {
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in environment)
        {
            var name = (string)entry.Key;
            var value = entry.Value as string;
            if (name.StartsWith("FREEHAND_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                // FREEHAND_APIKEY и прежнее FREEHAND_API_KEY — один и тот же ключ настройки.
                overrides["Freehand:" + name["FREEHAND_".Length..].Replace("_", "")] = value;
            }
        }

        foreach (var (key, value) in arguments)
        {
            overrides["Freehand:" + key] = value;
        }

        var configuration = new ConfigurationBuilder()
            .SetBasePath(directory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Local.json", optional: true)
            .AddInMemoryCollection(overrides)
            .Build();
        var settings = new FreehandSettings();
        configuration.GetSection("Freehand").Bind(settings);

        // Прежние переменные OpenAI — только для провайдера OpenAI и только если настройка нигде не задана.
        if (string.Equals(settings.Provider, "OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            settings.ApiKey = string.IsNullOrWhiteSpace(settings.ApiKey) ? environment["OPENAI_API_KEY"] as string ?? "" : settings.ApiKey;
            settings.Model = string.IsNullOrWhiteSpace(settings.Model) ? environment["OPENAI_MODEL"] as string ?? "" : settings.Model;
            settings.BaseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? environment["OPENAI_BASE_URL"] as string : settings.BaseUrl;
        }

        return (settings, configuration);
    }

    /// <summary>Проверяет настройки и выбирает провайдера. Ошибка настроек — <see cref="ArgumentException"/>.</summary>
    public (IChatClientProvider Provider, ChatProviderSettings Connection) Resolve()
    {
        var allowed = string.Join(", ", Providers.Select(p => p.Name));
        var provider = Providers.FirstOrDefault(p => string.Equals(p.Name, this.Provider, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"неизвестный провайдер «{this.Provider}» (Freehand:Provider). Допустимые значения: {allowed}");
        if (string.IsNullOrWhiteSpace(this.ApiKey))
        {
            throw new ArgumentException(
                "не задан ключ API: ApiKey в appsettings.Local.json или переменная FREEHAND_APIKEY "
                + "(для локального сервера без ключа — любое значение)");
        }

        if (string.IsNullOrWhiteSpace(this.Model))
        {
            throw new ArgumentException("не задана модель: Freehand:Model, переменная FREEHAND_MODEL или --model <id>");
        }

        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(this.BaseUrl)
            && (!Uri.TryCreate(this.BaseUrl, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException($"неверный BaseUrl «{this.BaseUrl}»: нужен адрес http или https");
        }

        if (this.ContextTokenLimit <= 0 || this.ResponseTokenLimit <= 0)
        {
            throw new ArgumentException("ContextTokenLimit и ResponseTokenLimit должны быть больше нуля");
        }

        return (provider, new ChatProviderSettings(this.ApiKey, this.Model, endpoint));
    }

    /// <summary>Настройки ядра с лимитами из настроек.</summary>
    public AgentOptions CreateAgentOptions(string sessionDirectory, string workingDirectory, int timeoutSeconds) => new()
    {
        SessionDirectory = sessionDirectory,
        WorkingDirectory = workingDirectory,
        DefaultTimeoutSeconds = timeoutSeconds,
        ContextWindow = this.ContextTokenLimit,
        ChatOptions = new ChatOptions { MaxOutputTokens = this.ResponseTokenLimit },
    };
}
