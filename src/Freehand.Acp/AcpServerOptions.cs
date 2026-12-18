using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Acp;

/// <summary>代理设置器在第一个回合时获得的会话信息。</summary>
/// <param name="SessionId">会话标识符（其目录名称）。</param>
/// <param name="SessionDirectory">包含 <c>context.json</c> 的会话目录。</param>
/// <param name="WorkingDirectory">项目工作目录（ACP 中的 <c>cwd</c>）。</param>
/// <param name="McpServerNames">该会话中模型可见的 MCP 服务器名称。</param>
/// <param name="Broker">ACP 客户端的会话级 MCP 服务器代理。</param>
public sealed record AcpSessionInfo(
    string SessionId,
    string SessionDirectory,
    string WorkingDirectory,
    IReadOnlyList<string> McpServerNames,
    AcpMcpBroker Broker);

/// <summary>用于 ACP 会话的模型客户端和内核设置。</summary>
/// <param name="Client">所选模型的客户端。</param>
/// <param name="Options">内核设置；会话目录和 ACP 工作目录由系统自动填入。</param>
public sealed record AcpAgentSetup(IChatClient Client, AgentOptions Options);

/// <summary>ACP 服务器设置。</summary>
public sealed class AcpServerOptions
{
    /// <summary>创建会话的目录；默认为 <c>&lt;FREEHAND_HOME&gt;/sessions</c>。</summary>
    public string SessionsRoot { get; init; } = Path.Combine(FreehandPaths.Home(), "sessions");

    /// <summary>用于 <c>initialize</c> 的代理版本。</summary>
    public string Version { get; init; } = typeof(AcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    /// <summary>
    /// 为会话创建模型客户端和内核设置。在会话的第一个回合时调用（而非在
    /// <c>session/new</c> 时），以免缺少密钥妨碍会话的建立。缺少凭据时
    /// 抛出 <see cref="AcpAuthenticationException"/>。
    /// </summary>
    public required Func<AcpSessionInfo, AcpAgentSetup> Configure { get; init; }

    /// <summary>全局配置的 MCP 服务器名称：客户端不能占用这些名称。</summary>
    public IReadOnlyList<string> GlobalMcpServerNames { get; init; } = [];

    /// <summary>
    /// 模型通过外壳访问会话级 MCP 服务器所用的命令，连同子命令 <c>mcp</c>：
    /// 例如，<c>"freehand-acp mcp --session \"{session}\""</c>。占位符 <c>{session}</c> 会被替换为
    /// 会话目录（移植的内核不像原版那样向外壳传递 <c>FREEHAND_SESSION</c>）。它被插入
    /// <c>&lt;mcp_servers&gt;</c> 提示中，方式与原版一致（<c>own_command() + " mcp"</c>）。
    /// </summary>
    public string McpCommand { get; init; } = "freehand-acp mcp --session \"{session}\"";
}
