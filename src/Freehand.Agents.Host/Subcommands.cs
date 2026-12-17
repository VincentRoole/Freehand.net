using System.Collections;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Freehand.Agents.Host;

/// <summary>Окружение подкоманды: дом, рабочий каталог, потоки и часы — так тесты запускают команды без реального терминала.</summary>
public sealed class CommandContext
{
    /// <summary>Домашний каталог Freehand (<c>~/.freehand</c> или <c>FREEHAND_HOME</c>).</summary>
    public string Home { get; init; } = FreehandPaths.Home();

    /// <summary>Рабочий каталог, от которого ищутся проект и сессии.</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>Куда писать вывод команды.</summary>
    public TextWriter Out { get; init; } = Console.Out;

    /// <summary>Куда писать ошибки.</summary>
    public TextWriter Error { get; init; } = Console.Error;

    /// <summary>Откуда читать ключ или подтверждение.</summary>
    public TextReader In { get; init; } = Console.In;

    /// <summary>Переменные окружения (для тестов — словарь).</summary>
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Есть ли живой терминал (секрет читается без эха).</summary>
    public bool Interactive { get; init; }

    /// <summary>Каталог с appsettings.json хоста; <see langword="null"/> — рядом с программой.</summary>
    public string? SettingsDirectory { get; init; }

    /// <summary>Клиент модели для <c>check</c> и подобных; <see langword="null"/> — настоящий провайдер.</summary>
    public Func<ModelSelection, IChatClient>? ClientFactory { get; init; }

    /// <summary>Отмена команды.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>Загружает настройки хоста из appsettings.json и окружения (без параметров <c>--provider</c> и т. п.).</summary>
    /// <param name="arguments">Перекрытия раздела <c>Freehand</c>.</param>
    public (FreehandSettings Settings, IConfigurationRoot Configuration) LoadSettings(IReadOnlyDictionary<string, string?>? arguments = null)
    {
        var environment = new Hashtable(StringComparer.OrdinalIgnoreCase);
        if (this.Home != FreehandPaths.Home())
        {
            environment["FREEHAND_HOME"] = this.Home;
        }

        if (this.SettingsDirectory is null)
        {
            return FreehandSettings.Load(AppContext.BaseDirectory, arguments ?? new Dictionary<string, string?>(), Environment.GetEnvironmentVariables());
        }

        // Тестовый каталог настроек: окружение процесса подменяется тем, что дал контекст.
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && name.StartsWith("FREEHAND_", StringComparison.OrdinalIgnoreCase))
            {
                environment[name] = entry.Value as string;
            }
        }

        return FreehandSettings.Load(this.SettingsDirectory, arguments ?? new Dictionary<string, string?>(), environment);
    }
}

/// <summary>
/// Подкоманды <c>freehand-agents</c> (порт <c>freehand/cli.py</c>): <c>login/logout/status/models/check/sessions/trace/
/// skills/mcp/gc/doctor/stats/update/acp/web/limits</c>.
/// </summary>
public static class Subcommands
{
    /// <summary>Имена подкоманд.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "login", "logout", "status", "models", "check", "sessions", "trace", "skills", "mcp",
        "gc", "doctor", "stats", "update", "acp", "web", "limits",
    ];

    /// <summary>Справка по подкомандам (добавляется к общей справке).</summary>
    public const string Help = """
    Подкоманды:
      login [служба] [--default] [--key-env NAME]  сохранить ключ API (openai, anthropic, ...; вход ChatGPT — нужен Freehand.Auth)
      logout [служба] [--key-env NAME]              удалить сохранённый ключ или локальный вход
      status                                        какие учётные данные есть (без показа ключей)
      models [--provider ИМЯ] [--sync]              модели подключения или встроенного каталога
      check [служба] [--model M] [--provider P] [--base-url URL] [--api-key-env NAME] [--effort УРОВЕНЬ]
                                                    живая проверка: список моделей, крошечный прогон агента
      sessions [list|export|rm] [ID] [--all] [--limit N] [-o ФАЙЛ] [--html] [-y]
                                                    список, экспорт и удаление сессий
      trace [ID] [--request N] [--verify] [-o ФАЙЛ] что отправлялось модели и что она вернула (лог trace)
      skills                                        навыки, о которых узнает сессия в этой папке
      mcp [list|add|remove|tools|call] ...          MCP-серверы: список, добавление, удаление, инструменты и вызов
      gc [--days N] [--dry-run]                     очистка ~/.freehand (корзина, осиротевшие trace, старые outputs)
      doctor                                        офлайн-самопроверка окружения и безопасности (без вызовов API)
      stats [--days N] [--by-model]                 расход токенов: Freehand, Codex и Claude Code
      limits                                        остаток тарифного плана (нужен Freehand.Auth)
      update                                        как обновить (источник — git pull)
      acp                                           ACP v1 поверх stdio для редакторов
      web [--port N] [--no-open] [--json] [--background] [--daemon]
                                                    браузерный интерфейс на 127.0.0.1 (Freehand.Web)
    """;

    /// <summary>Является ли первый аргумент подкомандой.</summary>
    /// <param name="name">Первый аргумент командной строки.</param>
    public static bool IsCommand(string name) => Names.Contains(name, StringComparer.Ordinal);

    /// <summary>Выполняет подкоманду; возвращает код выхода.</summary>
    /// <param name="args">Аргументы программы, начиная с имени подкоманды.</param>
    /// <param name="context">Контекст запуска.</param>
    public static async Task<int> RunAsync(string[] args, CommandContext context)
    {
        var command = args[0];
        var rest = args[1..];
        try
        {
            // Битый config.json останавливает всё, кроме web (как в оригинале: панель восстановления браузера открывается и с ним).
            if (command != "web")
            {
                _ = UserConfig.Read(context.Home);
            }

            return command switch
            {
                "login" => LoginCommands.Login(rest, context),
                "logout" => LoginCommands.Logout(rest, context),
                "status" => LoginCommands.Status(context),
                "models" => ModelsCommands.Models(rest, context),
                "check" => await ModelsCommands.CheckAsync(rest, context),
                "sessions" => SessionsCommands.Sessions(rest, context),
                "trace" => SessionsCommands.Trace(rest, context),
                "skills" => SessionsCommands.Skills(context),
                "mcp" => await McpCli.RunAsync(rest, context),
                "gc" => MaintenanceCommands.Gc(rest, context),
                "doctor" => MaintenanceCommands.Doctor(context),
                "stats" => MaintenanceCommands.Stats(rest, context),
                "update" => MaintenanceCommands.Update(context),
                "limits" => LoginCommands.Limits(context),
                "acp" => await AcpCommand.RunAsync(rest, context),
                "web" => await WebCommand.RunAsync(rest, context),
                _ => 2,
            };
        }
        catch (SettingsFileException ex)
        {
            context.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (ArgumentException ex)
        {
            context.Error.WriteLine($"freehand-agents: {ex.Message}");
            return 2;
        }
        catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested)
        {
            return 130;
        }
    }
}
