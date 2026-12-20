using System.Collections;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Freehand.Agents.Host;

/// <summary>子命令环境：主目录、工作目录、流和时钟——测试借此在不使用真实终端的情况下运行命令。</summary>
public sealed class CommandContext
{
    /// <summary>Freehand 主目录（<c>~/.freehand</c> 或 <c>FREEHAND_HOME</c>）。</summary>
    public string Home { get; init; } = FreehandPaths.Home();

    /// <summary>工作目录，项目和会话以此为起点查找。</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>命令输出的写入位置。</summary>
    public TextWriter Out { get; init; } = Console.Out;

    /// <summary>错误的写入位置。</summary>
    public TextWriter Error { get; init; } = Console.Error;

    /// <summary>密钥或确认的读取来源。</summary>
    public TextReader In { get; init; } = Console.In;

    /// <summary>环境变量（测试用——字典）。</summary>
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>是否存在活动终端（密钥读取时不回显）。</summary>
    public bool Interactive { get; init; }

    /// <summary>宿主的 appsettings.json 所在目录；<see langword="null"/> —— 程序所在目录。</summary>
    public string? SettingsDirectory { get; init; }

    /// <summary>供 <c>check</c> 等使用的模型客户端；<see langword="null"/> —— 真实提供方。</summary>
    public Func<ModelSelection, IChatClient>? ClientFactory { get; init; }

    /// <summary>命令取消。</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>从 appsettings.json 和环境加载宿主设置（不含 <c>--provider</c> 等参数）。</summary>
    /// <param name="arguments">对 <c>Freehand</c> 节的覆盖。</param>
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

        // 测试设置目录：进程环境被替换为上下文所提供的内容。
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
/// <c>freehand-agents</c> 的子命令（移植自 <c>freehand/cli.py</c>）：<c>login/logout/status/models/check/sessions/trace/
/// skills/mcp/gc/doctor/stats/update/acp/web/limits</c>。
/// </summary>
public static class Subcommands
{
    /// <summary>子命令名称。</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "login", "logout", "status", "models", "check", "sessions", "trace", "skills", "mcp",
        "gc", "doctor", "stats", "update", "acp", "web", "limits",
    ];

    /// <summary>子命令帮助（附加到总帮助中）。</summary>
    public const string Help = """
    子命令：
      login [服务] [--default] [--key-env NAME]     保存 API 密钥（openai、anthropic 等；ChatGPT 登录需要 Freehand.Auth）
      logout [服务] [--key-env NAME]                删除已保存的密钥或本地登录
      status                                        列出已有的凭据（不显示密钥本身）
      models [--provider 名称] [--sync]             连接的模型或内置目录
      check [服务] [--model M] [--provider P] [--base-url URL] [--api-key-env NAME] [--effort 强度]
                                                    在线检查：模型列表、一次微型智能体试运行
      sessions [list|export|rm] [ID] [--all] [--limit N] [-o 文件] [--html] [-y]
                                                    会话的列表、导出与删除
      trace [ID] [--request N] [--verify] [-o 文件] 发送给模型的内容与模型的回复（trace 日志）
      skills                                        此目录中的会话能发现的技能
      mcp [list|add|remove|tools|call] ...          MCP 服务器：列表、添加、删除、工具与调用
      gc [--days N] [--dry-run]                     清理 ~/.freehand（回收站、孤立的 trace、旧的 outputs）
      doctor                                        离线自检环境与安全设置（不调用 API）
      stats [--days N] [--by-model]                 Token 用量：Freehand、Codex 与 Claude Code
      limits                                        套餐限额余量（需要 Freehand.Auth）
      update                                        如何更新（来源为 git pull）
      acp                                           面向编辑器、基于 stdio 的 ACP v1
      web [--port N] [--no-open] [--json] [--background] [--daemon]
                                                    127.0.0.1 上的浏览器界面（Freehand.Web）
    """;

    /// <summary>第一个参数是否为子命令。</summary>
    /// <param name="name">命令行第一个参数。</param>
    public static bool IsCommand(string name) => Names.Contains(name, StringComparer.Ordinal);

    /// <summary>执行子命令；返回退出码。</summary>
    /// <param name="args">程序参数，从子命令名称开始。</param>
    /// <param name="context">运行上下文。</param>
    public static async Task<int> RunAsync(string[] args, CommandContext context)
    {
        var command = args[0];
        var rest = args[1..];
        try
        {
            // 损坏的 config.json 会停止除 web 之外的一切（与原版一致：浏览器恢复面板即使有损坏配置也能打开）。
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
