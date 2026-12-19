using System.Globalization;
using Freehand.Cli;

namespace Freehand.Agents.Host;

/// <summary>
/// <c>freehand-agents</c> 的命令行选项（不带子命令）。<see cref="Prompt"/> 为 <see langword="null"/> 是对话模式；
/// 其余选项在 <see cref="ToConfiguration"/> 里映射为 <c>Freehand:*</c> 配置键，再由 <see cref="FreehandSettings.Load"/> 合并。
/// </summary>
public sealed record HostOptions(
    string? Prompt,
    string? Provider,
    string? Model,
    string? BaseUrl,
    string? Workdir,
    string? Session,
    int? Timeout,
    int? ContextWindow,
    string? Thinking,
    string? HyperlightBackend,
    string? HyperlightModule,
    bool Plain,
    bool NoMcp,
    bool TrustProjectMcp,
    bool NoMemory,
    bool Harness,
    bool Hyperlight,
    bool McpSkills,
    bool AutoApprove,
    bool NoHooks,
    bool Sandbox)
{
    private static readonly string[] Switches =
    [
        "--plain", "--no-tui", "--no-mcp", McpTrust.Flag, "--no-memory", "--harness", "--hyperlight", "--mcp-skills",
        "--auto-approve", "--no-hooks", "--sandbox",
    ];

    /// <summary>
    /// 解析命令行。开关不带值，其余选项与值成对出现；<c>-p</c> 不能是空白。错误文本带程序名。
    /// </summary>
    public static ParseResult<HostOptions> Parse(IReadOnlyList<string> args, string program)
    {
        string? prompt = null, provider = null, model = null, baseUrl = null, workdir = null, session = null, thinking = null;
        string? hyperlightBackend = null, hyperlightModule = null;
        int? timeout = null, contextWindow = null;
        var flags = Switches.ToDictionary(flag => flag, _ => false, StringComparer.Ordinal);

        string Fail(string message) => $"{program}: {message}. Справка: {program} --help";

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is "-h" or "--help" or "/?")
            {
                return ParseResult<HostOptions>.Usage();
            }

            if (flags.ContainsKey(name))
            {
                flags[name] = true;
                continue;
            }

            if (i + 1 >= args.Count)
            {
                return ParseResult<HostOptions>.Fail(Fail($"после {name} нужно значение"));
            }

            var value = args[++i];
            try
            {
                switch (name)
                {
                    case "-p" or "--prompt": prompt = value; break;
                    case "--provider": provider = value; break;
                    case "-m" or "--model": model = value; break;
                    case "--base-url": baseUrl = value; break;
                    case "-C" or "--workdir": workdir = value; break;
                    case "--session": session = value; break;
                    case "--timeout": timeout = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--context-window": contextWindow = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--thinking": thinking = value; break;
                    case "--hyperlight-backend": hyperlightBackend = value; break;
                    case "--hyperlight-module": hyperlightModule = value; break;
                    default:
                        return ParseResult<HostOptions>.Fail(Fail($"неизвестный параметр {name}"));
                }
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                return ParseResult<HostOptions>.Fail(Fail($"неверное значение «{value}» для {name}"));
            }
        }

        if (prompt is not null && string.IsNullOrWhiteSpace(prompt))
        {
            return ParseResult<HostOptions>.Fail(Fail("пустая задача: -p \"...\""));
        }

        bool On(string flag) => flags[flag];
        return ParseResult<HostOptions>.Ok(new HostOptions(
            prompt, provider, model, baseUrl, workdir, session, timeout, contextWindow, thinking, hyperlightBackend, hyperlightModule,
            Plain: On("--plain") || On("--no-tui"),
            NoMcp: On("--no-mcp"),
            TrustProjectMcp: On(McpTrust.Flag),
            NoMemory: On("--no-memory"),
            Harness: On("--harness"),
            Hyperlight: On("--hyperlight"),
            McpSkills: On("--mcp-skills"),
            AutoApprove: On("--auto-approve"),
            NoHooks: On("--no-hooks"),
            Sandbox: On("--sandbox")));

    }

    /// <summary>把给出的选项映射为 <c>Freehand</c> 节的配置键；没有给出的选项不出现。</summary>
    public IReadOnlyDictionary<string, string?> ToConfiguration()
    {
        var arguments = new Dictionary<string, string?>(StringComparer.Ordinal);
        void Set(string key, string? value)
        {
            if (value is not null)
            {
                arguments[key] = value;
            }
        }

        Set("Provider", this.Provider);
        Set("Model", this.Model);
        Set("BaseUrl", this.BaseUrl);
        Set("ContextTokenLimit", this.ContextWindow?.ToString(CultureInfo.InvariantCulture));
        Set("ReasoningEffort", this.Thinking);
        Set("Hyperlight:Backend", this.HyperlightBackend);
        Set("Hyperlight:ModulePath", this.HyperlightModule);
        Set("Harness:Enabled", this.Harness ? "true" : null);
        Set("Hyperlight:Enabled", this.Hyperlight ? "true" : null);
        Set("Harness:AutoApproveAllTools", this.AutoApprove ? "true" : null);
        Set("Harness:EnableMcpSkills", this.McpSkills ? "true" : null);
        Set("Hooks:Enabled", this.NoHooks ? "false" : null);
        Set("Sandbox", this.Sandbox ? "true" : null);
        return arguments;
    }
}
