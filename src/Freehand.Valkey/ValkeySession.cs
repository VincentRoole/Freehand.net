using System.Reflection;

namespace Freehand.Valkey;

/// <summary>
/// Valkey на время сессии агента: подключение, первая синхронизация до создания агента, синхронизация после каждой задачи
/// и абзац для системного промпта. Хранилище не настроено или недоступно — сессии нет, программа работает на файлах.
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

    /// <summary>Подключение (для истории режима <c>--harness</c>).</summary>
    public ValkeyConnection Connection { get; }

    /// <summary>Синхронизация рабочей копии с сервером.</summary>
    public ValkeySync Sync { get; }

    /// <summary>Абзац для системного промпта: что синхронизируется и как пользоваться своими ключами.</summary>
    public string PromptSection { get; private set; } = string.Empty;

    /// <summary>Первая синхронизация принесла скиллы с сервера — индекс <c>index.json</c> стоит пересобрать.</summary>
    public bool SkillsPulled { get; private set; }

    /// <summary>
    /// Подключается и синхронизирует память и скиллы до создания агента. <see langword="null"/> — хранилище выключено
    /// или недоступно (тогда предупреждение уже отправлено в <paramref name="warn"/>).
    /// </summary>
    /// <param name="options">Настройки <c>Freehand:Valkey</c>.</param>
    /// <param name="home">Домашний каталог Freehand (глобальные скиллы и состояние синхронизации).</param>
    /// <param name="workingDirectory">Рабочий каталог (проектные скиллы и состояние синхронизации, идентификатор проекта).</param>
    /// <param name="globalMemoryPath">Глобальный файл памяти или <see langword="null"/>, если память выключена.</param>
    /// <param name="projectMemoryPath">Файл памяти проекта или <see langword="null"/>.</param>
    /// <param name="shellName">Имя средства оболочки модели (<c>bash</c>, <c>pwsh</c>): от него зависит запись команды <c>kv</c>.</param>
    /// <param name="warn">Куда писать предупреждения (журнал, stderr), но не stdout.</param>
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
    /// Абзац системного промпта при доступном хранилище — описание, а не правила: что лежит в хранилище,
    /// как файлы попадают в него и как достать свои ключи; заметки синхронизации — в конце.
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
    /// Синхронизация после задачи. Отказ сервера — предупреждение один раз за интервал повтора; в интервале к серверу
    /// не обращаемся, так что ход не ждёт таймаута.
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
    /// Команда запуска этой программы для оболочки модели: путь к исполняемому файлу (или <c>dotnet &lt;сборка&gt;</c>)
    /// в записи, понятной <c>bash</c> (прямые косые черты) или PowerShell (<c>&amp;</c> перед путём в кавычках).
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
    /// Подкоманда <c>kv</c> отдельным запуском программы: подключение по настройкам, без модели, MCP и вопросов о доверии.
    /// Коды выхода: 0 — успех, 1 — ключа нет или значение велико, 2 — ошибка в аргументах или хранилище не включено,
    /// 3 — сервер недоступен.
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

        // Подключение — только когда команда уже проверена: неверные аргументы не ждут сервера.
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
