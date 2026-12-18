# Freehand.Acp

[English](README.md) | **中文**

ACP v1（`src/freehand/acp.py`、`acp_mcp.py`）在 stdio 上基于 JSON-RPC 2.0 的移植。

## 公开入口

- `AcpServer` —— 消息解析与处理（`Receive`、`ReceiveUtf8`）、会话、`session/update`、取消、历史加载；传输通过 `send` 委托提供。
- `AcpStdio.RunAsync(Stream input, Stream output, AcpServerOptions options, ...)` —— stdio 传输，帧上限 16 MiB，输出队列有界（卡住的客户端在 `stallTimeout`（默认 5 秒）后释放）。
- `AcpMcpBroker`、`AcpMcp`、`AcpMcpBridge`、`AcpMcpCli` —— 校验客户端 `mcpServers`、带墓碑的会话绑定、代理私有套接字、通过 `ModelContextProtocol` 的 stdio/Streamable HTTP 连接，以及供模型使用的 `mcp tools/call` CLI 桥。
- `Freehand.Acp` 可执行文件：无参数（或 `acp`）时在 stdio 上启动 ACP（模型来自环境 `FREEHAND_*`/`OPENAI_*`）；`mcp ...` 是通过 `FREEHAND_SESSION`/`--session` 访问会话 MCP 服务器的桥。

## 从 Host/CLI 接入

```csharp
var options = new AcpServerOptions
{
    SessionsRoot = Path.Combine(FreehandPaths.Home(), "sessions"),
    Version = MyVersion,
    GlobalMcpServerNames = mcpConfigs.Keys,          // 客户端不可占用的全局 MCP 名称
    McpCommand = "\"dotnet\" \"path/Freehand.Acp.dll\" mcp --session \"{session}\"",
    Configure = info =>
    {
        // 检查密钥/连接；缺少凭据时抛出 AcpAuthenticationException。
        var selection = settings.Resolve();
        return new AcpAgentSetup(
            selection.Provider.CreateChatClient(selection.Connection),
            selection.CreateAgentOptions(
                info.SessionDirectory, info.WorkingDirectory, commandTimeout,
                additionalTools, combinedSystemPrompt, memory: settings.Memory));
    },
};
return await AcpStdio.RunAsync(
    Console.OpenStandardInput(), Console.OpenStandardOutput(), options, cancellationToken);
```

`Configure` 在会话第一个回合调用（不在 `session/new` 中），因此缺少密钥不会阻止打开会话。会话目录与工作目录由 ACP 自动填入。`McpCommand` 中的 `{session}` 替换为会话目录；核心也会向 Shell 命令传入 `FREEHAND_SESSION`。CLI 的 `freehand acp` 子命令使用同样的选项和已保存的 Provider 设置。

## 与原版的差异

- ACP 宿主构造 `AgentOptions` 时关闭流式（会话配置的 `stream` 也保持 `false`）：回复以单个 `agent_message_chunk` 到达，命令输出为最终的 `tool_call_update`（没有中间 `tool_output`）。核心支持流式；ACP 尚未启用。
- 不发送请求重试通知（`retry`/`transport_fallback`），也没有 `stopped_refusal`/`context_full` 的 ACP 状态通知。
- 会话第一条消息只有 `<mcp_servers>` 提示（环境、`AGENTS.md` 与技能不会为 ACP 组装进 `<context>` 块）；加载会话时按原版在下一回合插入 MCP 更新提示。
- `session.json`/`config.json` 按原版格式创建（`workdir`、`project`、`interactive`、`project_instructions=false`），不含 Provider 设置字段。
- `Preview/` 是独立的 `Freehand.Preview` 库；`Freehand.Web` 已使用它，`AcpServer` 尚未接入。
