using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>允许连接的服务器，以及工作目录中被拒绝启动的服务器。</summary>
/// <param name="Configs"><see cref="McpManager"/> 的配置。</param>
/// <param name="Untrusted">未启动的服务器状态：未被批准。</param>
public sealed record McpTrustResult(
    Dictionary<string, McpServerSettings> Configs,
    IReadOnlyList<McpServerStatus> Untrusted);

/// <summary><c>trusted-mcp.json</c> 中的一条已记住的许可记录。</summary>
/// <param name="WorkingDirectory">工作目录的完整路径。</param>
/// <param name="Server">服务器名称。</param>
/// <param name="Sha256">服务器完整配置的 SHA-256。</param>
public sealed record McpTrustEntry(string WorkingDirectory, string Server, string Sha256);

/// <summary>
/// 对工作目录中 <c>.mcp.json</c> 和 <c>mcp.json</c> 的 MCP 服务器的信任。工作目录可能是别人的
/// 仓库，而 stdio 服务器是任意命令，因此此类服务器只有在同意后才会启动。
/// 来自设置和 <c>FREEHAND_HOME/mcp.json</c> 的服务器是可信的。
/// </summary>
public static class McpTrust
{
    /// <summary><c>FREEHAND_HOME</c> 中的许可文件。</summary>
    public const string FileName = "trusted-mcp.json";

    /// <summary>不经询问直接启动工作目录服务器的标志。</summary>
    public const string Flag = "--trust-project-mcp";

    /// <summary>汇总 MCP 服务器配置，仅保留工作目录服务器中被允许的那些。</summary>
    /// <param name="fromSettings">来自 <c>Freehand:McpServers</c> 的服务器。</param>
    /// <param name="workingDirectory">代理的工作目录。</param>
    /// <param name="freehandHome">存放全局 <c>mcp.json</c> 和许可文件的目录。</param>
    /// <param name="trustProject">指定了 <see cref="Flag"/>：本次运行允许一切，且不做任何记录。</param>
    /// <param name="ask">向人提问并返回是否同意；<see langword="null"/> 表示无人可问。</param>
    /// <param name="log">决策日志。环境变量和请求头的值不会写入其中——只有人在提问中才能看到它们。</param>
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
            // 名称、命令和参数来自外部文件：问题与日志中的控制字符（ESC、换行、文本方向
            // 切换）会导致显示内容与实际运行的内容不一致。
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
                question.AppendLine("MCP-сервер из проекта просит разрешения на запуск.");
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
                    // 显示实际会运行的文件；不考虑来自项目配置的 PATH。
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

                // 显示各值：由人来决定是否信任此文件，而危险往往正藏在值里。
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

                question.AppendLine("Сервер работает с вашими правами. Разрешайте, только если доверяете этому проекту.");
                question.Append("Разрешить и запомнить? [y/N]: ");

                allowed = ask(question.ToString());
                if (allowed)
                {
                    log(LogEventLevel.Information, $"{label}: одобрен сейчас");
                    entries.RemoveAll(known.Contains);
                    entries.Add(new McpTrustEntry(directory, name, hash));
                    try
                    {
                        // 通过临时文件写入：写入中断不会留下半个列表。在 Unix 上仅文件所有者可访问。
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
                    $"не доверен: сервер из {Path.GetFileName(file)} проекта не запущен."));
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
