using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI.Valkey;
using Valkey.Glide;

namespace Freehand.Valkey;

/// <summary>
/// Настройки хранилища Valkey (<c>Freehand:Valkey</c>). Пароль — только в <c>appsettings.Local.json</c>
/// или в переменной <c>FREEHAND_VALKEY_PASSWORD</c>.
/// </summary>
public sealed class ValkeyOptions
{
    /// <summary>Переменная окружения с паролем.</summary>
    public const string PasswordVariable = "FREEHAND_VALKEY_PASSWORD";

    /// <summary>Переменная окружения с папкой проекта сессии агента: по ней подкоманда <c>kv</c> из оболочки модели находит ключи проекта.</summary>
    public const string ProjectVariable = "FREEHAND_VALKEY_PROJECT";

    /// <summary>Переменная окружения со строкой подключения для программы <c>freehand</c> (у неё нет файла настроек).</summary>
    public const string ConnectionVariable = "FREEHAND_VALKEY";

    /// <summary>Включено ли хранилище. Выключено — поведение программы прежнее, без Valkey.</summary>
    public bool Enabled { get; set; }

    /// <summary>Адрес сервера: <c>host:port</c> (несколько — через запятую).</summary>
    public string Connection { get; set; } = "localhost:6379";

    /// <summary>Имя пользователя ACL; пусто — пользователь по умолчанию.</summary>
    public string User { get; set; } = string.Empty;

    /// <summary>Пароль; в журнал и сообщения не попадает.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Подключаться по TLS.</summary>
    public bool UseSsl { get; set; }

    /// <summary>Сколько ждать подключения, мс.</summary>
    public int ConnectTimeoutMs { get; set; } = 500;

    /// <summary>Сколько ждать ответа на команду, мс.</summary>
    public int ResponseTimeoutMs { get; set; } = 1000;

    /// <summary>Префикс всех ключей Freehand.</summary>
    public string KeyPrefix { get; set; } = "freehand";

    /// <summary>Идентификатор проекта; пусто — хеш полного пути рабочего каталога.</summary>
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>Синхронизировать память (<c>MEMORY.md</c> обоих уровней).</summary>
    public bool Memory { get; set; } = true;

    /// <summary>Синхронизировать скиллы (<c>.freehand/skills</c> и <c>&lt;FREEHAND_HOME&gt;/skills</c>).</summary>
    public bool Skills { get; set; } = true;

    /// <summary>Дать модели собственное пространство ключей (подкоманда <c>kv</c>).</summary>
    public bool Kv { get; set; } = true;

    /// <summary>Наибольший размер значения <c>kv</c>, байт UTF-8.</summary>
    public int KvMaxValueBytes { get; set; } = 262_144;

    /// <summary>Хранить историю режима <c>--harness</c> в Valkey (<c>ValkeyChatHistoryProvider</c>).</summary>
    public bool HarnessChatHistory { get; set; }

    /// <summary>Через сколько секунд повторять синхронизацию после отказа сервера.</summary>
    public int RetrySeconds { get; set; } = 60;
}

/// <summary>Узкий слой хранилища: строки по ключам и постраничный перечень. Реализация — <see cref="GlideKeyValueStore"/>.</summary>
public abstract class KeyValueStore
{
    /// <summary>Значение ключа или <see langword="null"/>, если ключа нет.</summary>
    public abstract Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Записывает значение; <paramref name="ttl"/> — срок жизни ключа (<see langword="null"/> — бессрочно).</summary>
    public abstract Task SetAsync(string key, string value, TimeSpan? ttl = null, CancellationToken cancellationToken = default);

    /// <summary>Удаляет ключ; <see langword="true"/>, если он был.</summary>
    public abstract Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Страница ключей, начинающихся с <paramref name="prefix"/>. <paramref name="cursor"/> — продолжение прошлой страницы
    /// (<see langword="null"/> — с начала); в ответе <see langword="null"/>-курсор значит, что ключей больше нет.
    /// Страница может быть короче <paramref name="count"/> и даже пустой при ненулевом курсоре.
    /// </summary>
    public abstract Task<(IReadOnlyList<string> Keys, string? Cursor)> ListAsync(
        string prefix, string? cursor, int count, CancellationToken cancellationToken = default);
}

/// <summary>Хранилище на клиенте <c>Valkey.Glide</c>.</summary>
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
        // В шаблоне MATCH символы *?[]\ — служебные: префикс экранируется, чтобы совпадение было буквальным.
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

/// <summary>Имена ключей Freehand: глобальный уровень и уровень проекта.</summary>
/// <param name="Prefix">Префикс всех ключей.</param>
/// <param name="ProjectId">Идентификатор проекта.</param>
public sealed record ValkeyKeys(string Prefix, string ProjectId)
{
    private static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Ключи для рабочего каталога: идентификатор проекта — из настроек или хеш полного пути каталога
    /// (на Windows без учёта регистра). Неподходящий префикс или идентификатор — <see cref="ArgumentException"/>.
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

    /// <summary>Корень уровня: <c>&lt;prefix&gt;:global</c> или <c>&lt;prefix&gt;:project:&lt;id&gt;</c>.</summary>
    public string Scope(bool project) => project ? $"{this.Prefix}:project:{this.ProjectId}" : $"{this.Prefix}:global";

    /// <summary>Ключ памяти уровня.</summary>
    public string Memory(bool project) => this.Scope(project) + ":memory";

    /// <summary>Префикс ключей скиллов уровня (за ним — имя скилла).</summary>
    public string Skills(bool project) => this.Scope(project) + ":skill:";

    /// <summary>Префикс пространства ключей модели (за ним — имя, проверенное <see cref="KvCommand.ValidateKey"/>).</summary>
    public string Kv(bool project) => this.Scope(project) + ":kv:";

    /// <summary>Префикс истории режима <c>--harness</c>.</summary>
    public string History => this.Prefix + ":history";
}

/// <summary>Подключение к Valkey: клиент, хранилище и ключи. Журнал Glide выключен — он писал бы в stdout.</summary>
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

    /// <summary>Настройки, с которыми открыто подключение.</summary>
    public ValkeyOptions Options { get; }

    /// <summary>Имена ключей для рабочего каталога.</summary>
    public ValkeyKeys Keys { get; }

    /// <summary>Хранилище строк.</summary>
    public KeyValueStore Store { get; }

    /// <summary>
    /// Выключает нативный журнал Glide: по умолчанию он пишет предупреждения в stdout и ломает TUI и вывод <c>-p</c>.
    /// Вызывается до первого обращения к клиенту; повторные вызовы ничего не делают.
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

    /// <summary>Адрес сервера для журнала и сообщений — без пароля и имени пользователя.</summary>
    public static string DescribeEndpoint(ValkeyOptions options) =>
        string.Join(",", options.Connection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !part.Contains('=')))
        + (options.UseSsl ? " (TLS)" : string.Empty);

    /// <summary>Предупреждения о небезопасном подключении: удалённый адрес без пароля или без TLS.</summary>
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
    /// Подключается к серверу. Отказ — не исключение, а текст ошибки без пароля: программа продолжает работу на файлах.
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

            var multiplexer = await ConnectionMultiplexer.ConnectAsync(configuration).WaitAsync(cancellationToken);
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
    /// История режима <c>--harness</c> в Valkey: новый разговор на каждую сессию агента, ключи под <see cref="ValkeyKeys.History"/>.
    /// </summary>
    public ValkeyChatHistoryProvider CreateChatHistoryProvider() => new(
        this.multiplexer,
        _ => new ValkeyChatHistoryProvider.State(Guid.NewGuid().ToString("N")),
        new ValkeyChatHistoryProviderOptions { KeyPrefix = this.Keys.History });

    /// <inheritdoc />
    public ValueTask DisposeAsync() => this.multiplexer.DisposeAsync();
}
