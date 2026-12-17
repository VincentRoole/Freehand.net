#pragma warning disable MAAI001

using System.Text.Json;
using Freehand.Mcp;
using Microsoft.Agents.AI.Mcp;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Freehand.Agents.Host;

/// <summary>Настройки одного MCP-сервера (из <c>Freehand:McpServers</c> или <c>.mcp.json</c>).</summary>
public sealed class McpServerSettings
{
    /// <summary>Транспорт: <c>stdio</c> или <c>http</c> (<c>sse</c>). Если пусто — определяется по Command/Url.</summary>
    public string? Transport { get; set; }

    /// <summary>Команда запуска для stdio-сервера (например, <c>npx</c>, <c>dotnet</c>, <c>python</c>).</summary>
    public string? Command { get; set; }

    /// <summary>Аргументы команды для stdio-сервера.</summary>
    public List<string> Args { get; set; } = [];

    /// <summary>Дополнительные переменные окружения для stdio-сервера.</summary>
    public Dictionary<string, string?> Env { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Рабочий каталог stdio-сервера; пусто — текущий рабочий каталог агента.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>URL удалённого MCP-сервера (Streamable HTTP / SSE).</summary>
    public string? Url { get; set; }

    /// <summary>Дополнительные HTTP-заголовки для удалённого сервера.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Включён ли сервер (по умолчанию <see langword="true"/>).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Таймаут подключения в секундах (по умолчанию 30).</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Каталог файла, где описан доверенный сервер: от него отсчитывается команда с относительным путём.
    /// <see langword="null"/> — от рабочего каталога сервера. Из JSON не читается.
    /// </summary>
    internal string? DeclaredIn { get; set; }
}

/// <summary>Состояние подключения одного MCP-сервера.</summary>
/// <param name="Name">Имя сервера из конфигурации.</param>
/// <param name="Transport">Использованный транспорт (<c>stdio</c> или <c>http</c>).</param>
/// <param name="Connected">Удалось ли подключиться.</param>
/// <param name="ToolNames">Имена зарегистрированных инструментов сервера.</param>
/// <param name="Error">Сообщение об ошибке, если подключиться не удалось.</param>
public sealed record McpServerStatus(
    string Name,
    string Transport,
    bool Connected,
    IReadOnlyList<string> ToolNames,
    string? Error = null);

/// <summary>
/// Менеджер подключений к MCP-серверам: читает конфигурацию из <c>appsettings.json</c> и <c>.mcp.json</c>,
/// подключается по stdio/HTTP, экспортирует инструменты как <see cref="AIFunction"/> и безопасно закрывает клиенты.
/// </summary>
public sealed partial class McpManager : IAsyncDisposable
{
    private readonly Dictionary<string, McpServerSettings> configs;
    private readonly Dictionary<string, McpProviderSettings> builtInProviders;
    private readonly string workingDirectory;
    private readonly List<McpClient> clients = [];
    private readonly List<IDisposable> builtInDisposables = [];
    private readonly List<AIFunction> tools = [];
    private readonly List<McpServerStatus> statuses = [];

    /// <summary>Создаёт менеджер по объединённому словарю настроек внешних MCP-серверов и встроенных MCP-провайдеров.</summary>
    public McpManager(
        IReadOnlyDictionary<string, McpServerSettings> configs,
        string workingDirectory,
        IReadOnlyDictionary<string, McpProviderSettings>? builtInProviders = null)
    {
        this.configs = new Dictionary<string, McpServerSettings>(configs, StringComparer.OrdinalIgnoreCase);
        this.builtInProviders = builtInProviders is null
            ? new Dictionary<string, McpProviderSettings>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, McpProviderSettings>(builtInProviders, StringComparer.OrdinalIgnoreCase);
        this.workingDirectory = Path.GetFullPath(workingDirectory);
    }

    /// <summary>Настроенные серверы.</summary>
    public IReadOnlyDictionary<string, McpServerSettings> Configs => this.configs;

    /// <summary>Подключённые клиенты MCP-серверов (для <c>Microsoft.Agents.AI.Mcp</c> и MCP-скиллов).</summary>
    public IReadOnlyList<McpClient> Clients => this.clients;

    /// <summary>Инструменты всех подключённых MCP-серверов (с поддержкой долгих MCP-задач SEP-2663).</summary>
    public IReadOnlyList<AIFunction> Tools => this.tools;

    /// <summary>Статус каждого настроенного сервера.</summary>
    public IReadOnlyList<McpServerStatus> Statuses => this.statuses;

    /// <summary>Серверы рабочего каталога, которым не доверяют (см. <see cref="McpTrust"/>): не запускаются, но видны в статусах.</summary>
    public IReadOnlyList<McpServerStatus> Untrusted { get; init; } = [];

    /// <summary>Куда сообщить, что сервер не запущен.</summary>
    public Action<string>? Warn { get; init; }

    /// <summary>Количество успешно подключённых серверов.</summary>
    public int ConnectedCount => this.statuses.Count(s => s.Connected);

    /// <summary>
    /// Собирает конфигурацию MCP-серверов из <c>Freehand:McpServers</c>, <c>~/.freehand/mcp.json</c>,
    /// <c>&lt;workdir&gt;/.mcp.json</c> и <c>&lt;workdir&gt;/mcp.json</c> (локальные перекрывают глобальные).
    /// </summary>
    public static Dictionary<string, McpServerSettings> LoadConfigurations(
        IReadOnlyDictionary<string, McpServerSettings>? fromSettings,
        string? workingDirectory,
        string? freehandHome)
    {
        var merged = new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(freehandHome))
        {
            // Личные настройки пользователя: сначала раздел mcp_servers в ~/.freehand/config.json (как в оригинале),
            // затем ~/.freehand/mcp.json; оба доверенные, серверы из них могут быть только у самого человека.
            MergeJsonFile(merged, Path.Combine(freehandHome, "config.json"), requireEndpoint: true);
            MergeJsonFile(merged, Path.Combine(freehandHome, "mcp.json"));
            foreach (var cfg in merged.Values)
            {
                cfg.DeclaredIn = Path.GetFullPath(freehandHome);
            }
        }

        if (fromSettings is not null)
        {
            foreach (var (name, cfg) in fromSettings)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    cfg.DeclaredIn = AppContext.BaseDirectory;
                    merged[name] = cfg;
                }
            }
        }

        if (workingDirectory is not null)
        {
            foreach (var (name, (cfg, _)) in LoadProjectConfigurations(workingDirectory))
            {
                merged[name] = cfg;
            }
        }

        return merged;
    }

    /// <summary>
    /// Серверы из <c>.mcp.json</c> и <c>mcp.json</c> рабочего каталога вместе с файлом-источником. Этим файлам
    /// нельзя доверять без согласия пользователя — см. <see cref="McpTrust"/>.
    /// </summary>
    public static Dictionary<string, (McpServerSettings Settings, string File)> LoadProjectConfigurations(string workingDirectory)
    {
        var result = new Dictionary<string, (McpServerSettings, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileName in new[] { ".mcp.json", "mcp.json" })
        {
            var path = Path.GetFullPath(Path.Combine(workingDirectory, fileName));
            var fromFile = new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase);
            MergeJsonFile(fromFile, path);
            foreach (var (name, cfg) in fromFile)
            {
                result[name] = (cfg, path);
            }
        }

        return result;
    }

    /// <summary>Подключается ко всем включённым MCP-серверам; ошибки отдельных серверов изолируются.</summary>
    public async Task ConnectAllAsync(
        IReadOnlySet<string>? reservedToolNames = null,
        CancellationToken cancellationToken = default)
    {
        await this.DisposeClientsAsync();
        this.tools.Clear();
        this.statuses.Clear();

        var usedNames = new HashSet<string>(reservedToolNames ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var (providerName, providerCfg) in this.builtInProviders.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!providerCfg.Enabled)
            {
                continue;
            }

            if (providerName.Equals(SerperSearch.ProviderName, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(providerCfg.ApiKey))
                {
                    this.statuses.Add(new McpServerStatus(
                        providerName,
                        "builtin",
                        false,
                        [],
                        "Не задан ключ API (Freehand:McpProviders:serper:ApiKey в appsettings.Local.json или SERPER_API_KEY)."));
                    continue;
                }

                try
                {
                    var serper = new SerperSearch(providerCfg.ApiKey, providerCfg.BaseUrl);
                    this.builtInDisposables.Add(serper);
                    var tool = serper.CreateTool();
                    AIFunction exposed = tool;
                    var finalName = tool.Name;
                    if (!usedNames.Add(finalName))
                    {
                        var prefixed = $"{SanitizePrefix(providerName)}__{tool.Name}";
                        var candidate = prefixed;
                        var suffix = 2;
                        while (!usedNames.Add(candidate))
                        {
                            candidate = $"{prefixed}_{suffix++}";
                        }

                        finalName = candidate;
                        exposed = new RenamedAIFunction(tool, finalName);
                    }

                    this.tools.Add(exposed);
                    this.statuses.Add(new McpServerStatus(providerName, "builtin", true, [finalName]));
                }
                catch (Exception ex)
                {
                    this.statuses.Add(new McpServerStatus(providerName, "builtin", false, [], ex.Message));
                }
            }
            else if (providerName.Equals(McpSearch.ProviderName, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(providerCfg.ApiKey))
                {
                    this.statuses.Add(new McpServerStatus(
                        providerName,
                        "builtin",
                        false,
                        [],
                        "Не задан ключ API (Freehand:McpProviders:mcp-search:ApiKey в appsettings.Local.json или MCP_SEARCH_API_KEY)."));
                    continue;
                }

                try
                {
                    var mcpSearch = new McpSearch(providerCfg.ApiKey, providerCfg.BaseUrl);
                    this.builtInDisposables.Add(mcpSearch);
                    var providerTools = mcpSearch.CreateTools();
                    var registeredNames = new List<string>(providerTools.Count);
                    foreach (var tool in providerTools)
                    {
                        AIFunction exposed = tool;
                        var finalName = tool.Name;
                        if (!usedNames.Add(finalName))
                        {
                            var prefixed = $"{SanitizePrefix(providerName)}__{tool.Name}";
                            var candidate = prefixed;
                            var suffix = 2;
                            while (!usedNames.Add(candidate))
                            {
                                candidate = $"{prefixed}_{suffix++}";
                            }

                            finalName = candidate;
                            exposed = new RenamedAIFunction(tool, finalName);
                        }

                        this.tools.Add(exposed);
                        registeredNames.Add(finalName);
                    }

                    this.statuses.Add(new McpServerStatus(providerName, "builtin", true, registeredNames));
                }
                catch (Exception ex)
                {
                    this.statuses.Add(new McpServerStatus(providerName, "builtin", false, [], ex.Message));
                }
            }
            else
            {
                this.statuses.Add(new McpServerStatus(
                    providerName, "builtin", false, [], $"Неизвестный встроенный MCP-провайдер «{providerName}»."));
            }
        }

        foreach (var (name, cfg) in this.configs.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!cfg.Enabled)
            {
                continue;
            }

            var transportKind = DetermineTransport(cfg);
            if (transportKind is null)
            {
                this.statuses.Add(new McpServerStatus(
                    name, "unknown", false, [], "Не заданы ни Command (stdio), ни Url (http/sse)."));
                continue;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSeconds, 1, 300)));

            try
            {
                IClientTransport transport;
                if (transportKind == "stdio")
                {
                    // ${NAME} в переменных окружения берётся из окружения процесса (mcp.py: expand), чтобы секрету
                    // не приходилось лежать в файле настроек.
                    var env = cfg.Env.ToDictionary(
                        p => p.Key, p => (string?)ExpandEnvironment(p.Value ?? string.Empty), StringComparer.Ordinal);
                    // cmd.exe сервера и его дочерних .cmd не ищет программы по короткому имени в рабочем каталоге.
                    env["NoDefaultCurrentDirectoryInExePath"] = "1";
                    var serverDirectory = Path.Combine(this.workingDirectory, cfg.WorkingDirectory ?? string.Empty);
                    var searchPath = env.FirstOrDefault(p => p.Key.Equals("PATH", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Value
                        ?? Environment.GetEnvironmentVariable("PATH");
                    var resolved = McpCommand.Resolve(cfg.Command!, cfg.DeclaredIn ?? serverDirectory, this.workingDirectory, searchPath);
                    if (resolved is null)
                    {
                        var reason = $"команда не найдена в PATH или по указанному пути: «{cfg.Command}».";
                        this.statuses.Add(new McpServerStatus(name, transportKind, false, [], reason));
                        this.Warn?.Invoke($"freehand-agents: MCP-сервер «{name}» не запущен: {reason}");
                        continue;
                    }

                    var (command, commandArguments) = McpCommand.Launch(cfg.Command!, resolved, cfg.Args);
                    transport = new StdioClientTransport(new StdioClientTransportOptions
                    {
                        Name = name,
                        Command = command,
                        Arguments = commandArguments,
                        WorkingDirectory = serverDirectory,
                        EnvironmentVariables = env.Count > 0 ? env : null,
                    });
                }
                else
                {
                    if (!Uri.TryCreate(cfg.Url, UriKind.Absolute, out var endpoint)
                        || endpoint.Scheme is not ("http" or "https"))
                    {
                        this.statuses.Add(new McpServerStatus(
                            name, "http", false, [], $"Неверный Url «{cfg.Url}»: требуется http или https."));
                        continue;
                    }

                    var headers = cfg.Headers.ToDictionary(
                        p => p.Key, p => ExpandEnvironment(p.Value), StringComparer.OrdinalIgnoreCase);
                    var httpOptions = new HttpClientTransportOptions
                    {
                        Name = name,
                        Endpoint = endpoint,
                        AdditionalHeaders = headers.Count > 0 ? headers : null,
                        ConnectionTimeout = TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSeconds, 1, 300)),
                    };

                    // Перенаправления не выполняются: настроенные заголовки предназначены только этому адресу
                    // (mcp.py: _NoRedirect), иначе ушли бы по адресу из ответа сервера.
                    var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
                    transport = new HttpClientTransport(httpOptions, http, loggerFactory: null, ownsHttpClient: true);
                }

                var client = await McpClient.CreateAsync(transport, cancellationToken: timeoutCts.Token);
                this.clients.Add(client);

                var serverTools = await client.ListAgentToolsWithTasksAsync(
                    new McpTaskOptions { CancelRemoteTaskOnLocalCancellation = true },
                    timeoutCts.Token);
                var registeredNames = new List<string>(serverTools.Count);

                foreach (var tool in serverTools)
                {
                    AIFunction exposed = tool;
                    var finalName = tool.Name;
                    if (!usedNames.Add(finalName))
                    {
                        var prefixed = $"{SanitizePrefix(name)}__{tool.Name}";
                        var candidate = prefixed;
                        var suffix = 2;
                        while (!usedNames.Add(candidate))
                        {
                            candidate = $"{prefixed}_{suffix++}";
                        }

                        finalName = candidate;
                        exposed = tool is McpClientTool mcpTool
                            ? mcpTool.WithName(finalName)
                            : new RenamedAIFunction(tool, finalName);
                    }

                    this.tools.Add(exposed);
                    registeredNames.Add(finalName);
                }

                this.statuses.Add(new McpServerStatus(name, transportKind, true, registeredNames));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = ex is OperationCanceledException
                    ? $"Таймаут подключения ({cfg.TimeoutSeconds}с)."
                    : ex.Message;
                this.statuses.Add(new McpServerStatus(name, transportKind, false, [], message));
            }
        }

        this.statuses.AddRange(this.Untrusted);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await this.DisposeClientsAsync();
        this.tools.Clear();
    }

    private async Task DisposeClientsAsync()
    {
        foreach (var client in this.clients)
        {
            try
            {
                await client.DisposeAsync();
            }
            catch
            {
                // Игнорируем ошибки закрытия дочерних MCP-процессов при выходе.
            }
        }

        this.clients.Clear();

        foreach (var resource in this.builtInDisposables)
        {
            try
            {
                resource.Dispose();
            }
            catch
            {
                // Игнорируем ошибки освобождения встроенных MCP-провайдеров при выходе.
            }
        }

        this.builtInDisposables.Clear();
    }

    private static string? DetermineTransport(McpServerSettings cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.Transport))
        {
            var t = cfg.Transport.Trim().ToLowerInvariant();
            if (t is "stdio" && !string.IsNullOrWhiteSpace(cfg.Command))
            {
                return "stdio";
            }

            if (t is "http" or "sse" or "streamable-http" && !string.IsNullOrWhiteSpace(cfg.Url))
            {
                return "http";
            }
        }

        if (!string.IsNullOrWhiteSpace(cfg.Command))
        {
            return "stdio";
        }

        if (!string.IsNullOrWhiteSpace(cfg.Url))
        {
            return "http";
        }

        return null;
    }

    /// <summary>Подставляет в строку значения <c>${NAME}</c> из окружения процесса (незаданное имя — пусто).</summary>
    /// <param name="value">Значение из env или headers конфигурации сервера.</param>
    public static string ExpandEnvironment(string value) =>
        EnvironmentPattern().Replace(value, match => Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? string.Empty);

    [System.Text.RegularExpressions.GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial System.Text.RegularExpressions.Regex EnvironmentPattern();

    private static string SanitizePrefix(string serverName)
    {
        var chars = serverName.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray();
        return new string(chars);
    }

    private static void MergeJsonFile(
        Dictionary<string, McpServerSettings> target, string filePath, bool requireEndpoint = false)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(filePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            JsonElement serversElement;
            if (!doc.RootElement.TryGetProperty("mcpServers", out serversElement)
                && !doc.RootElement.TryGetProperty("McpServers", out serversElement)
                && !doc.RootElement.TryGetProperty("mcp_servers", out serversElement))
            {
                return;
            }

            if (serversElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in serversElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var cfg = new McpServerSettings();
                foreach (var field in prop.Value.EnumerateObject())
                {
                    if (field.Name.Equals("command", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.String)
                    {
                        cfg.Command = field.Value.GetString();
                    }
                    else if (field.Name.Equals("args", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in field.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                            {
                                cfg.Args.Add(s);
                            }
                        }
                    }
                    else if (field.Name.Equals("env", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var envItem in field.Value.EnumerateObject())
                        {
                            cfg.Env[envItem.Name] = envItem.Value.ValueKind == JsonValueKind.String
                                ? envItem.Value.GetString()
                                : envItem.Value.ToString();
                        }
                    }
                    else if ((field.Name.Equals("cwd", StringComparison.OrdinalIgnoreCase)
                              || field.Name.Equals("workingDirectory", StringComparison.OrdinalIgnoreCase))
                             && field.Value.ValueKind == JsonValueKind.String)
                    {
                        cfg.WorkingDirectory = field.Value.GetString();
                    }
                    else if ((field.Name.Equals("url", StringComparison.OrdinalIgnoreCase)
                              || field.Name.Equals("serverUrl", StringComparison.OrdinalIgnoreCase))
                             && field.Value.ValueKind == JsonValueKind.String)
                    {
                        cfg.Url = field.Value.GetString();
                    }
                    else if (field.Name.Equals("headers", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var h in field.Value.EnumerateObject())
                        {
                            if (h.Value.ValueKind == JsonValueKind.String && h.Value.GetString() is { } hv)
                            {
                                cfg.Headers[h.Name] = hv;
                            }
                        }
                    }
                    else if ((field.Name.Equals("transport", StringComparison.OrdinalIgnoreCase)
                              || field.Name.Equals("type", StringComparison.OrdinalIgnoreCase))
                             && field.Value.ValueKind == JsonValueKind.String)
                    {
                        cfg.Transport = field.Value.GetString();
                    }
                    else if (field.Name.Equals("disabled", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.True)
                    {
                        cfg.Enabled = false;
                    }
                    else if (field.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.False)
                    {
                        cfg.Enabled = false;
                    }
                    else if (field.Name.Equals("timeoutSeconds", StringComparison.OrdinalIgnoreCase) && field.Value.TryGetInt32(out var timeout))
                    {
                        cfg.TimeoutSeconds = timeout;
                    }
                }

                // Сервер без command и url (как в mcp.py: servers) не принимается: строка настроек не про сервер.
                if (!requireEndpoint || !string.IsNullOrWhiteSpace(cfg.Command) || !string.IsNullOrWhiteSpace(cfg.Url))
                {
                    target[prop.Name] = cfg;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Битый или недоступный .mcp.json не роняет приложение.
        }
    }

    /// <summary>Обёртка для переименования <see cref="AIFunction"/> (например, <c>TaskAwareMcpClientAIFunction</c>) при коллизии имён.</summary>
    private sealed class RenamedAIFunction(AIFunction inner, string name) : DelegatingAIFunction(inner)
    {
        public override string Name => name;
    }
}
