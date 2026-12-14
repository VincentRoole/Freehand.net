using System.Collections;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Freehand.Agents.Host;

/// <summary>Модель в списке подключения.</summary>
public sealed class ModelSettings
{
    /// <summary>Идентификатор, который уходит провайдеру. Может содержать <c>:</c> и <c>/</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Отображаемое имя.</summary>
    public string? Name { get; set; }

    /// <summary>Окно контекста в токенах — для строки счётчика.</summary>
    public int? ContextLimit { get; set; }

    /// <summary>Лимит токенов ответа.</summary>
    public int? OutputLimit { get; set; }
}

/// <summary>Именованное подключение из <c>Freehand:Providers</c>.</summary>
public sealed class ProviderConnection
{
    /// <summary>Какой провайдер обслуживает подключение: <c>OpenAI</c> или <c>Anthropic</c>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Отображаемое имя.</summary>
    public string? Name { get; set; }

    /// <summary>Свой endpoint; пусто — стандартный адрес провайдера.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Ключ API. В журнал и сообщения не выводится.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Модели подключения. Массив, а не словарь: в ключах конфигурации <c>:</c> — разделитель разделов,
    /// а в идентификаторах моделей он встречается.
    /// </summary>
    public List<ModelSettings> Models { get; set; } = [];
}

/// <summary>Выбранные подключение и модель, проверенные и готовые к работе.</summary>
/// <param name="Name">Имя подключения в <c>Freehand:Providers</c>.</param>
/// <param name="Provider">Сборка провайдера.</param>
/// <param name="Connection">Ключ, модель и endpoint.</param>
/// <param name="ContextLimit">Окно контекста.</param>
/// <param name="OutputLimit">Лимит токенов ответа.</param>
/// <param name="ModelListed">Есть ли модель в списке подключения.</param>
public sealed record ModelSelection(
    string Name, IChatClientProvider Provider, ChatProviderSettings Connection,
    int? ContextLimit, int? OutputLimit, bool ModelListed)
{
    /// <summary>Настройки ядра с лимитами выбранной модели.</summary>
    public AgentOptions CreateAgentOptions(string sessionDirectory, string workingDirectory, int timeoutSeconds) => new()
    {
        SessionDirectory = sessionDirectory,
        WorkingDirectory = workingDirectory,
        DefaultTimeoutSeconds = timeoutSeconds,
        ContextWindow = this.ContextLimit,
        ChatOptions = new ChatOptions { MaxOutputTokens = this.OutputLimit },
    };
}

/// <summary>Раздел <c>Freehand</c> настроек программы <c>freehand-agents</c>.</summary>
public sealed class FreehandSettings
{
    /// <summary>Подключённые сборки провайдеров; их имена — допустимые значения <c>Type</c>.</summary>
    public static IReadOnlyList<IChatClientProvider> Types { get; } =
        [new OpenAIChatClientProvider(), new AnthropicChatClientProvider()];

    /// <summary>Имя выбранного подключения без учёта регистра.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Идентификатор выбранной модели; пусто — первая из списка подключения.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Подключения по имени.</summary>
    public Dictionary<string, ProviderConnection> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ключ из <c>FREEHAND_APIKEY</c>: для облачного подключения или вместе с перекрытым endpoint.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Перекрытие endpoint выбранного подключения (<c>--base-url</c>, <c>FREEHAND_BASE_URL</c>).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Перекрытие окна контекста модели.</summary>
    public int? ContextTokenLimit { get; set; }

    /// <summary>Перекрытие лимита ответа модели.</summary>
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
                // FREEHAND_APIKEY и прежнее FREEHAND_API_KEY — один ключ настройки; с «__» — путь внутри раздела,
                // например FREEHAND_Providers__openai__ApiKey.
                var key = name["FREEHAND_".Length..];
                overrides["Freehand:" + (key.Contains("__") ? key.Replace("__", ":") : key.Replace("_", ""))] = value;
            }
        }

        var modelFromEnvironment = overrides.ContainsKey("Freehand:Model");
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

        if (settings.Providers.TryGetValue(settings.Provider, out var selected))
        {
            // --provider без -m: модель из файла относится к другому подключению — берётся первая модель выбранного.
            if (arguments.ContainsKey("Provider") && !arguments.ContainsKey("Model") && !modelFromEnvironment
                && selected.Models.Count > 0 && selected.Models.All(m => m.Id != settings.Model))
            {
                settings.Model = string.Empty;
            }

            // Прежние переменные OpenAI — только для облачного OpenAI без своего ключа: ключ и endpoint берутся из них
            // парой, чтобы ни ключ из окружения, ни ключ из файла не ушёл на чужой адрес.
            if (string.Equals(selected.Type, "OpenAI", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(selected.BaseUrl) && string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                if (string.IsNullOrWhiteSpace(selected.ApiKey))
                {
                    selected.ApiKey = environment["OPENAI_API_KEY"] as string ?? string.Empty;
                    selected.BaseUrl = environment["OPENAI_BASE_URL"] as string;
                }

                settings.Model = string.IsNullOrWhiteSpace(settings.Model)
                    ? environment["OPENAI_MODEL"] as string ?? string.Empty
                    : settings.Model;
            }
        }

        return (settings, configuration);
    }

    /// <summary>Проверяет настройки и выбирает подключение и модель. Ошибка настроек — <see cref="ArgumentException"/>.</summary>
    public ModelSelection Resolve()
    {
        var (name, connection) = this.Providers.FirstOrDefault(
            p => string.Equals(p.Key, this.Provider, StringComparison.OrdinalIgnoreCase));
        if (connection is null)
        {
            throw new ArgumentException(
                $"неизвестное подключение «{this.Provider}» (Freehand:Provider). "
                + $"Есть в Freehand:Providers: {string.Join(", ", this.Providers.Keys.Order(StringComparer.OrdinalIgnoreCase))}");
        }

        var provider = Types.FirstOrDefault(t => string.Equals(t.Name, connection.Type, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"у подключения «{name}» неизвестный Type «{connection.Type}». "
                + $"Допустимые типы: {string.Join(", ", Types.Select(t => t.Name))}");

        var baseUrl = string.IsNullOrWhiteSpace(this.BaseUrl) ? connection.BaseUrl : this.BaseUrl;
        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException($"неверный BaseUrl «{baseUrl}»: нужен адрес http или https");
        }

        // Ключ уходит только туда, для чего задан. Перекрытый извне endpoint получает только внешний ключ, а не ключ
        // подключения; свой endpoint подключения — только ключ подключения (общий FREEHAND_APIKEY там не нужен и мог
        // быть задан для облака); облачное подключение — любой из двух.
        var apiKey = !string.IsNullOrWhiteSpace(this.BaseUrl) ? this.ApiKey
            : !string.IsNullOrWhiteSpace(connection.BaseUrl) || string.IsNullOrWhiteSpace(this.ApiKey) ? connection.ApiKey
            : this.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            // Локальному серверу ключ не нужен, а SDK без него не работают — уходит заглушка.
            apiKey = endpoint is not null
                ? "no-key"
                : throw new ArgumentException(
                    $"не задан ключ API подключения «{name}»: Freehand:Providers:{name}:ApiKey в appsettings.Local.json "
                    + "или переменная FREEHAND_APIKEY");
        }

        var id = string.IsNullOrWhiteSpace(this.Model) ? connection.Models.FirstOrDefault()?.Id : this.Model;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("не задана модель: Freehand:Model, переменная FREEHAND_MODEL или -m <id>");
        }

        var model = connection.Models.FirstOrDefault(m => m.Id == id);
        var contextLimit = this.ContextTokenLimit ?? model?.ContextLimit;
        var outputLimit = this.ResponseTokenLimit ?? model?.OutputLimit;
        if (contextLimit <= 0 || outputLimit <= 0)
        {
            throw new ArgumentException("лимиты токенов (ContextLimit, OutputLimit) должны быть больше нуля");
        }

        return new ModelSelection(
            name, provider, new ChatProviderSettings(apiKey, id, endpoint), contextLimit, outputLimit, model is not null);
    }
}
