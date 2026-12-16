using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>Серверы, которые можно подключать, и серверы рабочего каталога, которым в запуске отказано.</summary>
/// <param name="Configs">Конфигурации для <see cref="McpManager"/>.</param>
/// <param name="Untrusted">Статусы серверов, которые не запускаются: их не одобрили.</param>
public sealed record McpTrustResult(
    Dictionary<string, McpServerSettings> Configs,
    IReadOnlyList<McpServerStatus> Untrusted);

/// <summary>Одно запомненное разрешение в <c>trusted-mcp.json</c>.</summary>
/// <param name="WorkingDirectory">Полный путь рабочего каталога.</param>
/// <param name="Server">Имя сервера.</param>
/// <param name="Sha256">SHA-256 полной конфигурации сервера.</param>
public sealed record McpTrustEntry(string WorkingDirectory, string Server, string Sha256);

/// <summary>
/// Доверие к MCP-серверам из <c>.mcp.json</c> и <c>mcp.json</c> рабочего каталога. Рабочий каталог может быть чужим
/// репозиторием, а stdio-сервер — это произвольная команда, поэтому такой сервер запускается только после согласия.
/// Серверы из настроек и из <c>FREEHAND_HOME/mcp.json</c> доверенные.
/// </summary>
public static class McpTrust
{
    /// <summary>Файл разрешений в <c>FREEHAND_HOME</c>.</summary>
    public const string FileName = "trusted-mcp.json";

    /// <summary>Флаг запуска серверов рабочего каталога без вопроса.</summary>
    public const string Flag = "--trust-project-mcp";

    /// <summary>Собирает конфигурации MCP-серверов, оставляя из серверов рабочего каталога только разрешённые.</summary>
    /// <param name="fromSettings">Серверы из <c>Freehand:McpServers</c>.</param>
    /// <param name="workingDirectory">Рабочий каталог агента.</param>
    /// <param name="freehandHome">Каталог с глобальным <c>mcp.json</c> и файлом разрешений.</param>
    /// <param name="trustProject">Задан <see cref="Flag"/>: разрешить всё в этом запуске, ничего не запоминая.</param>
    /// <param name="ask">Задаёт человеку вопрос и возвращает согласие; <see langword="null"/> — спросить некого.</param>
    /// <param name="log">Журнал решений. Значения env и заголовков в него не передаются — их видит только человек в вопросе.</param>
    public static McpTrustResult Resolve(
        IReadOnlyDictionary<string, McpServerSettings>? fromSettings,
        string workingDirectory,
        string freehandHome,
        bool trustProject,
        Func<string, bool>? ask,
        Action<LogEventLevel, string> log)
    {
        var configs = McpManager.LoadConfigurations(fromSettings, workingDirectory: null, freehandHome);
        var untrusted = new List<McpServerStatus>();
        var project = McpManager.LoadProjectConfigurations(workingDirectory);
        if (project.Count == 0)
        {
            return new McpTrustResult(configs, untrusted);
        }

        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trustFile = Path.Combine(freehandHome, FileName);
        var json = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var entries = new List<McpTrustEntry>();
        if (File.Exists(trustFile))
        {
            try
            {
                entries = JsonSerializer.Deserialize<List<McpTrustEntry>>(File.ReadAllBytes(trustFile))
                    ?? throw new JsonException();
                if (entries.Any(e => e?.WorkingDirectory is null || e.Server is null || e.Sha256 is null))
                {
                    throw new JsonException();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                entries = [];
                log(LogEventLevel.Warning, $"freehand-agents: файл {trustFile} не читается — ни один MCP-сервер проекта не считается доверенным.");
            }
        }

        var skipped = new List<string>();
        foreach (var (name, (cfg, file)) in project.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Имя, команда и аргументы пришли из чужого файла: управляющие символы (ESC, перевод строки, смена
            // направления текста) в вопросе и журнале позволили бы нарисовать не то, что будет запущено.
            string Safe(string? text) => string.Concat((text ?? string.Empty).Select(ch =>
                char.IsControl(ch) || char.GetUnicodeCategory(ch) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    ? $"\\u{(int)ch:x4}"
                    : ch.ToString()));

            var label = $"freehand-agents: MCP-сервер проекта «{Safe(name)}» ({Path.GetFileName(file)})";
            var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                cfg.Transport,
                cfg.Command,
                cfg.Args,
                Env = cfg.Env.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new[] { p.Key, p.Value }),
                cfg.WorkingDirectory,
                cfg.Url,
                Headers = cfg.Headers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => new[] { p.Key, p.Value }),
                cfg.Enabled,
                cfg.TimeoutSeconds,
            })));

            var dropped = cfg.Env.Keys
                .Where(k => new[] { "LD_", "DYLD_", "CORECLR_", "COR_", "GIT_", "npm_config_" }
                                .Any(prefix => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            || k.ToUpperInvariant() is "PATH" or "PATHEXT" or "COMSPEC" or "NODEFAULTCURRENTDIRECTORYINEXEPATH"
                                or "NODE_OPTIONS" or "NODE_PATH" or "BASH_ENV" or "ENV"
                                or "PYTHONSTARTUP" or "PYTHONPATH" or "PYTHONHOME" or "PYTHONINSPECT"
                                or "JAVA_TOOL_OPTIONS" or "_JAVA_OPTIONS" or "JDK_JAVA_OPTIONS"
                                or "PERL5OPT" or "PERL5LIB" or "RUBYOPT" or "RUBYLIB" or "DOTNET_STARTUP_HOOKS")
                .Order(StringComparer.Ordinal)
                .ToList();

            var known = entries.FindAll(e => string.Equals(e.WorkingDirectory, directory, pathComparison)
                                             && string.Equals(e.Server, name, StringComparison.OrdinalIgnoreCase));
            bool allowed;
            if (trustProject)
            {
                allowed = true;
                log(LogEventLevel.Information, $"{label}: разрешён флагом {Flag}");
            }
            else if (known.Exists(e => e.Sha256 == hash))
            {
                allowed = true;
                log(LogEventLevel.Information, $"{label}: доверен ранее");
            }
            else if (ask is null)
            {
                allowed = false;
                skipped.Add(Safe(name));
            }
            else
            {
                var question = new StringBuilder();
                question.AppendLine();
                question.AppendLine("MCP-сервер из рабочего каталога просит разрешения на запуск.");
                if (known.Count > 0)
                {
                    question.AppendLine("  ВНИМАНИЕ: его конфигурация изменилась с прошлого разрешения.");
                }

                question.AppendLine($"  сервер:    {Safe(name)}");
                question.AppendLine($"  файл:      {Safe(file)}");
                if (!cfg.Enabled)
                {
                    question.AppendLine("  действие:  отключает сервер с этим именем");
                }

                if (!string.IsNullOrWhiteSpace(cfg.Command))
                {
                    // Показывается файл, который на самом деле запустится; PATH из конфигурации проекта не учитывается.
                    var resolved = McpCommand.Resolve(
                        cfg.Command, Path.Combine(directory, cfg.WorkingDirectory ?? string.Empty), directory, Environment.GetEnvironmentVariable("PATH"));
                    var command = cfg.Args.Prepend(resolved ?? cfg.Command).Select(a => Safe(JsonSerializer.Serialize(a, json).Replace(@"\\", @"\")));
                    question.AppendLine($"  команда:   {string.Join(' ', command)}");
                    if (resolved is null)
                    {
                        question.AppendLine("             команда не найдена в PATH или по указанному пути — сервер не запустится");
                    }
                    question.AppendLine($"  каталог:   {Safe(Path.Combine(directory, cfg.WorkingDirectory ?? string.Empty))}");
                }

                if (!string.IsNullOrWhiteSpace(cfg.Url))
                {
                    question.AppendLine($"  адрес:     {Safe(cfg.Url)}");
                }

                // Значения показываются: человек решает, доверять ли этому файлу, а опасное бывает именно в значении.
                var kept = cfg.Env.Keys.Except(dropped).Order(StringComparer.Ordinal).ToList();
                var shown = new[]
                {
                    (Title: "окружение", Separator: " = ", Values: kept.Select(k => (Key: k, Value: cfg.Env[k]))),
                    (Title: "окружение, будут отброшены", Separator: " = ", Values: dropped.Select(k => (Key: k, Value: cfg.Env[k]))),
                    (Title: "заголовки", Separator: ": ", Values: cfg.Headers.Select(p => (p.Key, (string?)p.Value))),
                };
                foreach (var (title, separator, values) in shown)
                {
                    var header = false;
                    foreach (var (key, raw) in values)
                    {
                        if (!header)
                        {
                            question.AppendLine($"  {title}:");
                            header = true;
                        }

                        var value = raw ?? string.Empty;
                        var rest = value.Length > 200 ? $"… (скрыто ещё {value.Length - 200} симв.)" : string.Empty;
                        question.AppendLine($"    {Safe(key)}{separator}{Safe(value[..Math.Min(value.Length, 200)])}{rest}");
                    }
                }

                if (configs.ContainsKey(name))
                {
                    question.AppendLine("  заменит одноимённый глобальный сервер; при отказе работает глобальный.");
                }

                question.AppendLine("Сервер работает с вашими правами. Разрешайте, только если доверяете этому каталогу.");
                question.Append("Разрешить и запомнить? [y/N]: ");

                allowed = ask(question.ToString());
                if (allowed)
                {
                    log(LogEventLevel.Information, $"{label}: одобрен сейчас");
                    entries.RemoveAll(known.Contains);
                    entries.Add(new McpTrustEntry(directory, name, hash));
                    try
                    {
                        // Через временный файл: оборванная запись не оставит половину списка. На Unix — только владельцу.
                        Directory.CreateDirectory(freehandHome);
                        var temporary = trustFile + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
                        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
                        if (!OperatingSystem.IsWindows())
                        {
                            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                        }

                        using (var stream = new FileStream(temporary, options))
                        {
                            JsonSerializer.Serialize(stream, entries, json);
                        }

                        File.Move(temporary, trustFile, overwrite: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log(LogEventLevel.Warning, $"freehand-agents: не удалось записать {trustFile}: {ex.Message}. Разрешение действует до конца запуска.");
                    }
                }
                else
                {
                    log(LogEventLevel.Information, $"{label}: отклонён");
                }
            }

            if (!allowed)
            {
                untrusted.Add(new McpServerStatus(
                    Safe(name),
                    string.IsNullOrWhiteSpace(cfg.Command) ? "http" : "stdio",
                    false,
                    [],
                    $"не доверен: сервер из {Path.GetFileName(file)} рабочего каталога не запущен."));
                continue;
            }

            if (dropped.Count > 0)
            {
                log(LogEventLevel.Warning, $"{label}: переменные окружения отброшены: {string.Join(", ", dropped.Select(Safe))}");
            }

            configs[name] = new McpServerSettings
            {
                Transport = cfg.Transport,
                Command = cfg.Command,
                Args = cfg.Args,
                Env = cfg.Env.Where(p => !dropped.Contains(p.Key)).ToDictionary(StringComparer.Ordinal),
                WorkingDirectory = cfg.WorkingDirectory,
                Url = cfg.Url,
                Headers = cfg.Headers,
                Enabled = cfg.Enabled,
                TimeoutSeconds = cfg.TimeoutSeconds,
            };
        }

        if (skipped.Count > 0)
        {
            log(LogEventLevel.Warning,
                $"freehand-agents: MCP-серверы проекта пропущены без диалога (не доверены): {string.Join(", ", skipped)}. "
                + $"Разрешите их в интерактивном запуске или добавьте {Flag}.");
        }

        return new McpTrustResult(configs, untrusted);
    }
}
