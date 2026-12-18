using System.Reflection;

namespace Freehand.Valkey;

/// <summary>
/// 在代理会话期间的 Valkey：连接、创建代理前的首次同步、每个任务之后的同步
/// 以及用于系统提示词的段落。存储未配置或不可用时则没有会话，程序基于文件运行。
/// </summary>
public sealed class ValkeySession : IAsyncDisposable
{
    private readonly Action<string> warn;

    private ValkeySession(ValkeyConnection connection, ValkeySync sync, Action<string> warn)
    {
        this.Connection = connection;
        this.Sync = sync;
        this.warn = warn;
    }

    /// <summary>连接（用于 <c>--harness</c> 模式的历史）。</summary>
    public ValkeyConnection Connection { get; }

    /// <summary>将工作副本与服务器同步。</summary>
    public ValkeySync Sync { get; }

    /// <summary>用于系统提示词的段落：同步什么以及如何使用自己的键。</summary>
    public string PromptSection { get; private set; } = string.Empty;

    /// <summary>首次同步从服务器带来了技能 — 应当重建 <c>index.json</c> 索引。</summary>
    public bool SkillsPulled { get; private set; }

    /// <summary>
    /// 在创建代理之前连接并同步内存与技能。<see langword="null"/> — 存储已关闭
    /// 或不可用（此时警告已发送到 <paramref name="warn"/>）。
    /// </summary>
    /// <param name="options"><c>Freehand:Valkey</c> 的设置。</param>
    /// <param name="home">Freehand 的主目录（全局技能和同步状态）。</param>
    /// <param name="workingDirectory">工作目录（项目技能和同步状态、项目标识符）。</param>
    /// <param name="globalMemoryPath">全局内存文件，或当内存关闭时为 <see langword="null"/>。</param>
    /// <param name="projectMemoryPath">项目内存文件，或 <see langword="null"/>。</param>
    /// <param name="shellName">模型外壳工具的名称（<c>bash</c>、<c>pwsh</c>）：它决定 <c>kv</c> 命令的写法。</param>
    /// <param name="warn">写入警告的目标（日志、stderr），但不写入 stdout。</param>
    public static async Task<ValkeySession?> StartAsync(
        ValkeyOptions options,
        string home,
        string workingDirectory,
        string? globalMemoryPath,
        string? projectMemoryPath,
        string shellName,
        Action<string> warn,
        CancellationToken cancellationToken = default)
    {
        if (!options.Enabled)
        {
            return null;
        }

        foreach (var warning in ValkeyConnection.SecurityWarnings(options))
        {
            warn(warning);
        }

        var (connection, error) = await ValkeyConnection.TryConnectAsync(options, workingDirectory, cancellationToken);
        if (connection is null)
        {
            warn($"{error}. Память и скиллы в этой сессии — только в файлах.");
            return null;
        }

        var levels = new List<SyncLevel>();
        if ((options.Memory && globalMemoryPath is not null) || options.Skills)
        {
            levels.Add(new SyncLevel(
                false,
                options.Memory ? globalMemoryPath : null,
                options.Skills ? Path.Combine(home, "skills") : null,
                Path.Combine(home, "valkey-sync.json")));
        }

        if ((options.Memory && projectMemoryPath is not null) || options.Skills)
        {
            levels.Add(new SyncLevel(
                true,
                options.Memory ? projectMemoryPath : null,
                options.Skills ? Path.Combine(workingDirectory, ".freehand", "skills") : null,
                Path.Combine(workingDirectory, ".freehand", "valkey-sync.json")));
        }

        var session = new ValkeySession(
            connection,
            new ValkeySync(connection.Store, connection.Keys, levels, TimeSpan.FromSeconds(Math.Max(1, options.RetrySeconds))),
            warn);
        var report = await session.Sync.SyncAsync(cancellationToken);
        if (report.Error is not null)
        {
            warn($"Valkey: синхронизация не удалась ({report.Error}); файлы не тронуты, повтор не раньше чем через {options.RetrySeconds} с.");
        }

        foreach (var notice in report.Notices)
        {
            warn(notice);
        }

        session.SkillsPulled = report.SkillsPulled;

        session.PromptSection = PromptText(
            options, options.Memory && (globalMemoryPath is not null || projectMemoryPath is not null), shellName, report.Notices);
        return session;
    }

    /// <summary>
    /// 存储可用时系统提示词中的段落 —— 是描述而非规则：存储里有什么、
    /// 文件如何进入存储以及如何取出自己的键；同步说明在末尾。
    /// </summary>
    public static string PromptText(ValkeyOptions options, bool memory, string shellName, IReadOnlyList<string> notices)
    {
        string? synced = null;
        if (memory && options.Skills)
        {
            synced = "the memory files and the skill directories are working copies of entries in it";
        }
        else if (memory)
        {
            synced = "the memory files are working copies of entries in it";
        }
        else if (options.Skills)
        {
            synced = "the skill directories are working copies of entries in it";
        }

        var text = "A Valkey key-value store is connected";
        text += synced is null
            ? "."
            : $": {synced}. The framework syncs them before the session and after every task, so your edits reach other sessions and machines; "
              + "if a file and the store changed independently, the store's version wins and yours is saved beside it.";
        if (options.Kv)
        {
            text += $" You also have your own keys in it, for notes, intermediate results or anything else worth keeping: run `{SelfCommand(shellName)} kv --help`.";
        }

        if (notices.Count > 0)
        {
            text += "\nSync notes from the start of this session:\n" + string.Join("\n", notices.Select(n => "- " + n));
        }

        return text;
    }

    /// <summary>
    /// 任务后的同步。服务器故障时每个重试间隔只发出一次警告；在该间隔内不再访问服务器，
    /// 因此回合不会等待超时。
    /// </summary>
    public async Task AfterTurnAsync(CancellationToken cancellationToken = default)
    {
        var report = await this.Sync.SyncAsync(cancellationToken);
        if (report.Error is not null)
        {
            this.warn($"Valkey: синхронизация не удалась ({report.Error}); файлы сохранены, повтор не раньше чем через {this.Connection.Options.RetrySeconds} с.");
        }

        foreach (var notice in report.Notices)
        {
            this.warn(notice);
        }
    }

    /// <summary>
    /// 供模型外壳使用的本程序启动命令：可执行文件路径（或 <c>dotnet &lt;程序集&gt;</c>），
    /// 以 <c>bash</c> 能理解的形式（正斜杠）或 PowerShell 的形式（引号中路径前加 <c>&amp;</c>）书写。
    /// </summary>
    public static string SelfCommand(string shellName)
    {
        var process = Environment.ProcessPath ?? "freehand";
        var parts = Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && Assembly.GetEntryAssembly()?.Location is { Length: > 0 } entry
                ? new[] { process, entry }
                : [process];
        var bash = shellName == "bash";
        var quoted = parts.Select(p =>
        {
            var path = bash ? p.Replace('\\', '/') : p;
            return path.Contains(' ') ? $"'{path}'" : path;
        }).ToList();
        return !bash && quoted[0].StartsWith('\'') ? "& " + string.Join(" ", quoted) : string.Join(" ", quoted);
    }

    /// <summary>
    /// 作为独立程序运行时的 <c>kv</c> 子命令：按设置连接，不涉及模型、MCP 和信任询问。
    /// 退出码：0 — 成功，1 — 键不存在或值过大，2 — 参数错误或存储未启用，
    /// 3 — 服务器不可用。
    /// </summary>
    public static async Task<int> RunKvAsync(
        IReadOnlyList<string> args,
        ValkeyOptions options,
        string workingDirectory,
        string selfCommand,
        TextReader input,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (args.Any(a => a is "--help" or "-h" or "help") || args.Count == 0)
        {
            await output.WriteAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, KvCommand.HelpTemplate, selfCommand, options.KvMaxValueBytes));
            if (!options.Enabled || !options.Kv)
            {
                await output.WriteLineAsync("\nСейчас хранилище не включено (Freehand:Valkey:Enabled и Freehand:Valkey:Kv, или FREEHAND_VALKEY).");
            }

            return 0;
        }

        if (!options.Enabled || !options.Kv)
        {
            await error.WriteLineAsync("Хранилище Valkey не включено: Freehand:Valkey:Enabled и Freehand:Valkey:Kv (или переменная FREEHAND_VALKEY).");
            return 2;
        }

        ValkeyKeys keys;
        try
        {
            keys = ValkeyKeys.Create(options, workingDirectory);
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            return 2;
        }

        // 只有当命令已通过校验后才连接：无效的参数不需要等待服务器。
        ValkeyConnection? connection = null;
        try
        {
            return await KvCommand.RunAsync(
                args,
                async () =>
                {
                    foreach (var warning in ValkeyConnection.SecurityWarnings(options))
                    {
                        await error.WriteLineAsync(warning);
                    }

                    (connection, var failure) = await ValkeyConnection.TryConnectAsync(options, workingDirectory, cancellationToken);
                    if (connection is null)
                    {
                        await error.WriteLineAsync(failure);
                    }

                    return connection?.Store;
                },
                keys,
                options.KvMaxValueBytes,
                selfCommand,
                input,
                output,
                error,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Valkey {ValkeyConnection.DescribeEndpoint(options)}: {ex.Message.Split('\n')[0].Trim()}");
            return 3;
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => this.Connection.DisposeAsync();
}
