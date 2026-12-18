#pragma warning disable MAAI001

using System.Text.Json;
using Freehand.Mcp;
using Microsoft.Agents.AI.Mcp;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Freehand.Agents.Host;

/// <summary>单个 MCP 服务器的设置（来自 <c>Freehand:McpServers</c> 或 <c>.mcp.json</c>）。</summary>
public sealed class McpServerSettings
{
    /// <summary>传输方式：<c>stdio</c> 或 <c>http</c>（<c>sse</c>）。如果为空——根据 Command/Url 判断。</summary>
    public string? Transport { get; set; }

    /// <summary>stdio 服务器的启动命令（例如 <c>npx</c>、<c>dotnet</c>、<c>python</c>）。</summary>
    public string? Command { get; set; }

    /// <summary>stdio 服务器命令的参数。</summary>
    public List<string> Args { get; set; } = [];

    /// <summary>stdio 服务器的附加环境变量。</summary>
    public Dictionary<string, string?> Env { get; set; } = new(StringComparer.Ordinal);

    /// <summary>stdio 服务器的工作目录；为空则使用代理的当前工作目录。</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>远程 MCP 服务器的 URL（Streamable HTTP / SSE）。</summary>
    public string? Url { get; set; }

    /// <summary>远程服务器的附加 HTTP 头。</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>服务器是否启用（默认 <see langword="true"/>）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>连接超时时间（秒）（默认 30）。</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// 描述受信任服务器的文件所在目录：带相对路径的命令以此目录为基准。
    /// <see langword="null"/> — 以服务器工作目录为基准。不从 JSON 中读取。
    /// </summary>
    internal string? DeclaredIn { get; set; }
}

/// <summary>单个 MCP 服务器的连接状态。</summary>
/// <param name="Name">配置中的服务器名称。</param>
/// <param name="Transport">所使用的传输方式（<c>stdio</c> 或 <c>http</c>）。</param>
/// <param name="Connected">是否成功连接。</param>
/// <param name="ToolNames">服务器已注册的工具名称。</param>
/// <param name="Error">连接失败时的错误信息。</param>
public sealed record McpServerStatus(
    string Name,
    string Transport,
    bool Connected,
    IReadOnlyList<string> ToolNames,
    string? Error = null);

/// <summary>
/// MCP 服务器连接管理器：从 <c>appsettings.json</c> 和 <c>.mcp.json</c> 读取配置，
/// 通过 stdio/HTTP 连接，将工具导出为 <see cref="AIFunction"/>，并安全关闭客户端。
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

    /// <summary>根据外部 MCP 服务器与内置 MCP 提供程序的合并设置字典创建管理器。</summary>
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

    /// <summary>已配置的服务器。</summary>
    public IReadOnlyDictionary<string, McpServerSettings> Configs => this.configs;

    /// <summary>已连接的 MCP 服务器客户端（供 <c>Microsoft.Agents.AI.Mcp</c> 和 MCP 技能使用）。</summary>
    public IReadOnlyList<McpClient> Clients => this.clients;

    /// <summary>所有已连接 MCP 服务器的工具（支持长时 MCP 任务 SEP-2663）。</summary>
    public IReadOnlyList<AIFunction> Tools => this.tools;

    /// <summary>每个已配置服务器的状态。</summary>
    public IReadOnlyList<McpServerStatus> Statuses => this.statuses;

    /// <summary>不受信任的工作目录服务器（参见 <see cref="McpTrust"/>）：不启动，但在状态中可见。</summary>
    public IReadOnlyList<McpServerStatus> Untrusted { get; init; } = [];

    /// <summary>报告服务器未启动的位置。</summary>
    public Action<string>? Warn { get; init; }

    /// <summary>成功连接的服务器数量。</summary>
    public int ConnectedCount => this.statuses.Count(s => s.Connected);

    /// <summary>
    /// 从 <c>Freehand:McpServers</c>、<c>~/.freehand/mcp.json</c>、
    /// <c>&lt;workdir&gt;/.mcp.json</c> 和 <c>&lt;workdir&gt;/mcp.json</c> 收集 MCP 服务器配置（本地配置覆盖全局配置）。
    /// </summary>
    public static Dictionary<string, McpServerSettings> LoadConfigurations(
        IReadOnlyDictionary<string, McpServerSettings>? fromSettings,
        string? workingDirectory,
        string? freehandHome)
    {
        var merged = new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(freehandHome))
        {
            // 用户的个人设置：首先是 ~/.freehand/config.json 中的 mcp_servers 部分（与原始实现一致），
            // 然后是 ~/.freehand/mcp.json；两者都是可信的，其中的服务器只能属于用户本人。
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
    /// 工作目录中的 <c>.mcp.json</c> 和 <c>mcp.json</c> 服务器配置及其来源文件。这些文件
    /// 未经用户同意不可信任——参见 <see cref="McpTrust"/>。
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

    /// <summary>连接到所有已启用的 MCP 服务器；单个服务器的错误会被隔离。</summary>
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
                    // 环境变量中的 ${NAME} 取自进程环境（mcp.py: expand），这样密钥
                    // 就不必存放在设置文件中。
                    var env = cfg.Env.ToDictionary(
                        p => p.Key, p => (string?)ExpandEnvironment(p.Value ?? string.Empty), StringComparer.Ordinal);
                    // cmd.exe 不会在其子进程 .cmd 的工作目录中按短名称搜索程序。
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

                    // 不执行重定向：配置的请求头仅用于该地址
                    // （mcp.py: _NoRedirect），否则会跳转到服务器响应中的地址。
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
                // 退出时忽略关闭子 MCP 进程的错误。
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
                // 退出时忽略释放内置 MCP 提供程序的错误。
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

    /// <summary>将进程环境中的 <c>${NAME}</c> 值替换进字符串（未设置的名字替换为空）。</summary>
    /// <param name="value">服务器配置中 env 或 headers 的值。</param>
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

                // 不接受既无 command 又无 url 的服务器（如 mcp.py: servers）：该设置条目不是服务器。
                if (!requireEndpoint || !string.IsNullOrWhiteSpace(cfg.Command) || !string.IsNullOrWhiteSpace(cfg.Url))
                {
                    target[prop.Name] = cfg;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 损坏或不可访问的 .mcp.json 不会导致应用崩溃。
        }
    }

    /// <summary>用于在名称冲突时重命名 <see cref="AIFunction"/>（例如 <c>TaskAwareMcpClientAIFunction</c>）的包装器。</summary>
    private sealed class RenamedAIFunction(AIFunction inner, string name) : DelegatingAIFunction(inner)
    {
        public override string Name => name;
    }
}
