using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI.Valkey;
using Valkey.Glide;

namespace Freehand.Valkey;

/// <summary>
/// Valkey 存储（<c>Freehand:Valkey</c>）的设置。密码只能放在 <c>appsettings.Local.json</c>
/// 或环境变量 <c>FREEHAND_VALKEY_PASSWORD</c> 中。
/// </summary>
public sealed class ValkeyOptions
{
    /// <summary>包含密码的环境变量。</summary>
    public const string PasswordVariable = "FREEHAND_VALKEY_PASSWORD";

    /// <summary>包含代理会话项目文件夹的环境变量：<c>kv</c> 子命令从模型外壳中通过它找到项目的键。</summary>
    public const string ProjectVariable = "FREEHAND_VALKEY_PROJECT";

    /// <summary>包含 <c>freehand</c> 程序连接字符串的环境变量（它没有配置文件）。</summary>
    public const string ConnectionVariable = "FREEHAND_VALKEY";

    /// <summary>存储是否已启用。禁用 — 程序行为与原来相同，不使用 Valkey。</summary>
    public bool Enabled { get; set; }

    /// <summary>服务器地址：<c>host:port</c>（多个以逗号分隔）。</summary>
    public string Connection { get; set; } = "localhost:6379";

    /// <summary>ACL 用户名；为空则使用默认用户。</summary>
    public string User { get; set; } = string.Empty;

    /// <summary>密码；不会写入日志和消息。</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>通过 TLS 连接。</summary>
    public bool UseSsl { get; set; }

    /// <summary>等待连接的时长，毫秒；连接失败立即报错，整个连接操作有总时间预算兜底。</summary>
    public int ConnectTimeoutMs { get; set; } = 500;

    /// <summary>等待命令响应的时长，毫秒。</summary>
    public int ResponseTimeoutMs { get; set; } = 1000;

    /// <summary>所有 Freehand 键的前缀。</summary>
    public string KeyPrefix { get; set; } = "freehand";

    /// <summary>项目标识符；为空则使用工作目录完整路径的哈希。</summary>
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>同步记忆（两个层级的 <c>MEMORY.md</c>）。</summary>
    public bool Memory { get; set; } = true;

    /// <summary>同步技能（<c>.freehand/skills</c> 和 <c>&lt;FREEHAND_HOME&gt;/skills</c>）。</summary>
    public bool Skills { get; set; } = true;

    /// <summary>为模型提供自己的键空间（子命令 <c>kv</c>）。</summary>
    public bool Kv { get; set; } = true;

    /// <summary><c>kv</c> 值的最大大小，UTF-8 字节。</summary>
    public int KvMaxValueBytes { get; set; } = 262_144;

    /// <summary>在 Valkey 中存储 <c>--harness</c> 模式的历史（<c>ValkeyChatHistoryProvider</c>）。</summary>
    public bool HarnessChatHistory { get; set; }

    /// <summary>服务器故障后多少秒重新尝试同步。</summary>
    public int RetrySeconds { get; set; } = 60;
}

/// <summary>狭窄的存储层：按键取字符串以及分页列举。实现为 <see cref="GlideKeyValueStore"/>。</summary>
public abstract class KeyValueStore
{
    /// <summary>键的值；若键不存在则返回 <see langword="null"/>。</summary>
    public abstract Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>写入值；<paramref name="ttl"/> 为键的存活时间（<see langword="null"/> 表示永久）。</summary>
    public abstract Task SetAsync(string key, string value, TimeSpan? ttl = null, CancellationToken cancellationToken = default);

    /// <summary>删除键；若键存在则返回 <see langword="true"/>。</summary>
    public abstract Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// 以 <paramref name="prefix"/> 开头的键的一页。<paramref name="cursor"/> 为上一页的延续
    /// （<see langword="null"/> 表示从头开始）；响应中的 <see langword="null"/> 游标表示没有更多键。
    /// 页可能短于 <paramref name="count"/>，甚至在游标非零时为空。
    /// </summary>
    public abstract Task<(IReadOnlyList<string> Keys, string? Cursor)> ListAsync(
        string prefix, string? cursor, int count, CancellationToken cancellationToken = default);
}

/// <summary>基于 <c>Valkey.Glide</c> 客户端的存储。</summary>
public sealed class GlideKeyValueStore(IConnectionMultiplexer connection) : KeyValueStore
{
    /// <inheritdoc />
    public override async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var value = await connection.GetDatabase().StringGetAsync(key).WaitAsync(cancellationToken);
        return value.IsNull ? null : (string?)value;
    }

    /// <inheritdoc />
    public override Task SetAsync(string key, string value, TimeSpan? ttl = null, CancellationToken cancellationToken = default) =>
        connection.GetDatabase().StringSetAsync(key, value, ttl, When.Always).WaitAsync(cancellationToken);

    /// <inheritdoc />
    public override Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        connection.GetDatabase().KeyDeleteAsync(key).WaitAsync(cancellationToken);

    /// <inheritdoc />
    public override async Task<(IReadOnlyList<string> Keys, string? Cursor)> ListAsync(
        string prefix, string? cursor, int count, CancellationToken cancellationToken = default)
    {
        // 在 MATCH 模式中，*?[]\ 是特殊字符：前缀会被转义，以确保匹配按字面进行。
        var pattern = Regex.Replace(prefix, @"[\\*?\[\]]", @"\$0") + "*";
        var result = await connection.GetDatabase()
            .ExecuteAsync("SCAN", cursor ?? "0", "MATCH", pattern, "COUNT", Math.Max(1, count))
            .WaitAsync(cancellationToken);
        var parts = (ValkeyResult[])result!;
        var next = (string?)parts[0];
        var keys = (string[])parts[1]!;
        return (keys, next is null or "0" ? null : next);
    }
}

/// <summary>Freehand 的键名：全局级别和项目级别。</summary>
/// <param name="Prefix">所有键的前缀。</param>
/// <param name="ProjectId">项目标识符。</param>
public sealed record ValkeyKeys(string Prefix, string ProjectId)
{
    private static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// 工作目录的键：项目标识符来自设置或目录完整路径的哈希
    /// （在 Windows 上不区分大小写）。前缀或标识符不合适时抛出 <see cref="ArgumentException"/>。
    /// </summary>
    public static ValkeyKeys Create(ValkeyOptions options, string workingDirectory)
    {
        if (!SafeName.IsMatch(options.KeyPrefix))
        {
            throw new ArgumentException($"Freehand:Valkey:KeyPrefix «{options.KeyPrefix}»: нужны латинские буквы, цифры, точка, дефис или подчёркивание, до 64 символов.");
        }

        var projectId = options.ProjectId;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
            if (OperatingSystem.IsWindows())
            {
                path = path.ToLowerInvariant();
            }

            projectId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)), 0, 16).ToLowerInvariant();
        }
        else if (!SafeName.IsMatch(projectId))
        {
            throw new ArgumentException($"Freehand:Valkey:ProjectId «{projectId}»: нужны латинские буквы, цифры, точка, дефис или подчёркивание, до 64 символов.");
        }

        return new ValkeyKeys(options.KeyPrefix, projectId);
    }

    /// <summary>级别根：<c>&lt;prefix&gt;:global</c> 或 <c>&lt;prefix&gt;:project:&lt;id&gt;</c>。</summary>
    public string Scope(bool project) => project ? $"{this.Prefix}:project:{this.ProjectId}" : $"{this.Prefix}:global";

    /// <summary>级别的内存键。</summary>
    public string Memory(bool project) => this.Scope(project) + ":memory";

    /// <summary>级别技能键的前缀（其后是技能名）。</summary>
    public string Skills(bool project) => this.Scope(project) + ":skill:";

    /// <summary>模型键空间的前缀（其后是经 <see cref="KvCommand.ValidateKey"/> 验证的名称）。</summary>
    public string Kv(bool project) => this.Scope(project) + ":kv:";

    /// <summary><c>--harness</c> 模式历史记录的前缀。</summary>
    public string History => this.Prefix + ":history";
}

/// <summary>与 Valkey 的连接：客户端、存储和键。Glide 的日志已关闭——否则它会写入 stdout。</summary>
public sealed class ValkeyConnection : IAsyncDisposable
{
    private static readonly Lock LoggerGate = new();
    private static bool loggerSilenced;

    private readonly ConnectionMultiplexer multiplexer;

    private ValkeyConnection(ConnectionMultiplexer multiplexer, ValkeyOptions options, ValkeyKeys keys)
    {
        this.multiplexer = multiplexer;
        this.Options = options;
        this.Keys = keys;
        this.Store = new GlideKeyValueStore(multiplexer);
    }

    /// <summary>打开连接时使用的设置。</summary>
    public ValkeyOptions Options { get; }

    /// <summary>工作目录的键名。</summary>
    public ValkeyKeys Keys { get; }

    /// <summary>字符串存储。</summary>
    public KeyValueStore Store { get; }

    /// <summary>
    /// 关闭 Glide 的原生日志：默认情况下它会把警告写入 stdout，破坏 TUI 和 <c>-p</c> 的输出。
    /// 在首次访问客户端之前调用；重复调用不做任何事。
    /// </summary>
    public static void SilenceClientLog()
    {
        lock (LoggerGate)
        {
            if (!loggerSilenced)
            {
                Logger.SetLoggerConfig(Level.Off);
                loggerSilenced = true;
            }
        }
    }

    /// <summary>用于日志和消息的服务器地址——不含密码和用户名。</summary>
    public static string DescribeEndpoint(ValkeyOptions options) =>
        string.Join(",", options.Connection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !part.Contains('=')))
        + (options.UseSsl ? " (TLS)" : string.Empty);

    /// <summary>关于不安全连接的警告：远程地址没有密码或没有 TLS。</summary>
    public static IReadOnlyList<string> SecurityWarnings(ValkeyOptions options)
    {
        var hosts = options.Connection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !part.Contains('='))
            .Select(part => part.StartsWith('[') ? part[1..part.IndexOf(']')] : part.Split(':')[0]);
        var remote = hosts.Any(host => host is not ("localhost" or "127.0.0.1" or "::1"));
        var warnings = new List<string>();
        if (remote && string.IsNullOrEmpty(options.Password))
        {
            warnings.Add($"Valkey {DescribeEndpoint(options)}: удалённый сервер без пароля — память и скиллы доступны любому, кто к нему подключится.");
        }

        if (remote && !options.UseSsl)
        {
            warnings.Add($"Valkey {DescribeEndpoint(options)}: удалённый сервер без TLS — память и скиллы идут по сети открытым текстом.");
        }

        return warnings;
    }

    /// <summary>
    /// 连接到服务器。失败不是抛异常，而是返回不含密码的错误文本：程序继续以文件方式运行。
    /// </summary>
    public static async Task<(ValkeyConnection? Connection, string? Error)> TryConnectAsync(
        ValkeyOptions options, string workingDirectory, CancellationToken cancellationToken = default)
    {
        SilenceClientLog();
        ValkeyKeys keys;
        try
        {
            keys = ValkeyKeys.Create(options, workingDirectory);
        }
        catch (ArgumentException ex)
        {
            return (null, ex.Message);
        }

        try
        {
            var configuration = ConfigurationOptions.Parse(options.Connection);
            // 启动路径要求快速失败：客户端自身按 ConnectTimeoutMs 超时，下面再用总时间预算兜底，
            // 不让它按默认策略在后台反复重试（调用方之后按 RetrySeconds 重试）。
            configuration.ConnectTimeout = options.ConnectTimeoutMs;
            configuration.ResponseTimeout = options.ResponseTimeoutMs;
            configuration.Ssl = options.UseSsl;
            if (!string.IsNullOrEmpty(options.User))
            {
                configuration.User = options.User;
            }

            if (!string.IsNullOrEmpty(options.Password))
            {
                configuration.Password = options.Password;
            }

            // Glide 的 ConnectAsync 不接受取消令牌，且连接失败时可能按默认策略在后台重试，
            // 因此给整个连接操作一个总时间预算：超时抛出的 TimeoutException 落入下方的错误转换，
            // 而外部取消仍通过 WaitAsync 的令牌重载原样传播。
            var budget = TimeSpan.FromMilliseconds(Math.Max(options.ConnectTimeoutMs, 1500));
            var multiplexer = await ConnectionMultiplexer
                .ConnectAsync(configuration)
                .WaitAsync(budget, cancellationToken);
            return (new ValkeyConnection(multiplexer, options, keys), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = ex.Message.Split('\n')[0].Trim();
            if (!string.IsNullOrEmpty(options.Password))
            {
                message = message.Replace(options.Password, "***", StringComparison.Ordinal);
            }

            return (null, $"Valkey {DescribeEndpoint(options)} недоступен: {message}");
        }
    }

    /// <summary>
    /// Valkey 中 <c>--harness</c> 模式的历史记录：每个代理会话一个新对话，键位于 <see cref="ValkeyKeys.History"/> 下。
    /// </summary>
    public ValkeyChatHistoryProvider CreateChatHistoryProvider() => new(
        this.multiplexer,
        _ => new ValkeyChatHistoryProvider.State(Guid.NewGuid().ToString("N")),
        new ValkeyChatHistoryProviderOptions { KeyPrefix = this.Keys.History });

    /// <inheritdoc />
    public ValueTask DisposeAsync() => this.multiplexer.DisposeAsync();
}
