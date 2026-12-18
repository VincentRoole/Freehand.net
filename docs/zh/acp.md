# ACP：在编辑器或其他客户端中使用 Freehand.NET

[English](acp.md) | 中文

`src/Freehand.Acp` 把原版 `src/freehand/acp.py`、`acp_mcp.py` 与 `html_preview.py` 移植到 [Agent Client Protocol v1](https://agentclientprotocol.com/)。客户端启动本地进程，在 stdin/stdout 上交换 JSON-RPC 2.0 行（每行一条消息）。它不是网络服务器：stdout 只承载协议，诊断输出到 stderr。

## 启动

```powershell
dotnet build Freehand.slnx
dotnet run --project src/Freehand.Acp            # 或构建产物 src/Freehand.Acp/bin/Debug/net11.0/Freehand.Acp
freehand acp [-m <model>] [--base-url <url>] [--thinking <level>]   # CLI 子命令，使用已保存的 Provider 设置
```

```text
Freehand.Acp [acp]                 ACP 服务：stdin/stdout 上的 JSON-RPC 行
Freehand.Acp mcp tools <server> [tool] [--json]
Freehand.Acp mcp call <server> <tool> ['<JSON>'|-]
Freehand.Acp mcp list
Freehand.Acp --version | --help
```

模型像 `freehand` 一样来自环境变量：`FREEHAND_MODEL`/`OPENAI_MODEL`、`FREEHAND_API_KEY`/`OPENAI_API_KEY`、`FREEHAND_BASE_URL`/`OPENAI_BASE_URL`（经 `OpenAIChatClientProvider` 使用 OpenAI Chat Completions）。没有密钥时 `session/new` 仍可打开，但第一个 `session/prompt` 会以认证错误结束并提示设置密钥。会话位于 `<FREEHAND_HOME>/sessions`（默认 `~/.freehand/sessions`）；两级 `MEMORY.md` 都会接入；上下文窗口按模型名从 `Freehand.Catalog.ModelMetadata` 获取。

CLI 的 `freehand acp` 使用配置好的 Provider（包括保存的密钥、`config.json` 的模型和 base URL）构造同一服务，并接受 `-m/--model`、`--base-url`、`--thinking`。

客户端配置示例（Zed，格式取自原版文档）：

```json
{
  "agent_servers": {
    "Freehand": {
      "type": "custom",
      "command": "/absolute/path/to/Freehand.Acp",
      "args": [],
      "env": {}
    }
  }
}
```

## 支持的协议面

- `initialize` — 协议 v1；`agentInfo`（`freehand`、版本）、`agentCapabilities`：`loadSession: true`、`promptCapabilities: { image: true, embeddedContext: true }`、`mcpCapabilities: { http: true, sse: false }`、`authMethods: []`。重复 `initialize` 报错。
- `session/new` — 在已存在的绝对路径 `cwd` 中新建会话；接受客户端的 `mcpServers`。
- `session/load` — 按精确 `sessionId` 加载已保存会话；`cwd` 必须与保存的工作目录一致；历史以 `session/update` 回放而非执行；下一回合更新模型可见的 MCP 服务器列表。
- `session/prompt` — 一个回合，产生 `session/update` 流（`agent_message_chunk`、推理时的 `agent_thought_chunk`、`tool_call`/`tool_call_update`）。接受文本、资源链接、内嵌 UTF-8 资源与图片（`image`、带图片内容的 `resource`）；每次请求最多 8 张图片。图片通过 `AcpImageChatClient` 以 `DataContent` 片段插入用户消息，因此保存在 `context.json` 中。
- `session/cancel` — 取消模型请求、命令与进行中的 MCP 调用；原 `session/prompt` 以 `cancelled` 结束，会话仍可用于下一回合。
- 向忙碌会话发送第二个 `session/prompt` 会被拒绝，而不是转为 steering。不同会话可并行（每进程最多 64 个打开会话）。

## 会话级 MCP 服务器

客户端可在 `session/new`/`session/load` 中传入 **stdio** 服务器（`name`、`command`、`args`、`env`）和 **Streamable HTTP** 服务器（`type: "http"`、`name`、`url`、`headers`）；`env`/`headers` 为 `{ "name", "value" }` 数组。由 `AcpMcpBroker`、`AcpMcp`、`AcpMcpBridge`、`AcpMcpCli` 实现：

- 客户端服务器只属于当前会话；名称会校验（字母、数字、`_ . -`，最多 128 字符），与全局名称（`AcpServerOptions.GlobalMcpServerNames`）冲突或重复会被拒绝；
- 模型看到名称并通过 Shell 的 `McpCommand` 桥调用工具（`Freehand.Acp mcp --session "{session}" …`）；`{session}` 占位符替换为会话目录，核心也会向 Shell 命令导出 `FREEHAND_SESSION`；
- 连接与 stdio 进程在会话内复用、不跨会话复用；对同一服务器的并发调用按忙碌拒绝；`env` 值与请求头按字面使用，不做 `${VAR}` 展开；
- 规格与机密只存在内存和私有通道中；磁盘上只有名称、删除标记和私有套接字地址；传输错误会去掉请求头和 URL；被移除/禁用的绑定按 fail closed 处理，不会回退到同名全局服务器；
- 限制：入站 ACP 帧 16 MiB，64 个打开会话，每会话 64 个客户端 MCP 服务器，MCP 调用最多等待 120 秒；输出队列有界（卡住的客户端会在 `stallTimeout`（默认 5 秒）后断开）。

## HTML 预览（`Freehand.Preview`）

`src/Freehand.Acp/Preview` 是独立的 `Freehand.Preview` 库（`html_preview.py` 的移植）。`Freehand.Web` 已引用它（Web API 为符合条件的文件返回回环 `preview_url`），尚未接入 `AcpServer`/`AcpSession`。`HtmlPreviews` 在首次调用 `Url(path)` 时于 `127.0.0.1:0` 启动回环服务器，为该文件所在目录发放随机授权，并且只提供该目录下允许类型的静态文件：最多 30 MB、无隐藏路径段、校验 `Host`、CSP 为不含 `allow-same-origin` 的 `sandbox allow-scripts`、`Access-Control-Allow-Origin: *`、`Cache-Control: no-store`、`X-Content-Type-Options: nosniff`、`Referrer-Policy: no-referrer`。授权发放和文件 API 仍由 Web 后端负责。

## 与原版的差异

- ACP 宿主构造 `AgentOptions` 时未开启流式，会话配置的 `stream` 也保持默认 `false`：回复以单个 `agent_message_chunk` 到达，命令输出为最终的 `tool_call_update`（没有中间 `tool_output`）。核心（`Freehand.Core.Agent`）本身支持流式；ACP 尚未启用。
- 不发送请求重试通知（`retry`/`transport_fallback`），也没有 `stopped_refusal`/`context_full` 的 ACP 状态通知。
- 会话第一条消息只有 `<mcp_servers>` 提示：环境、`AGENTS.md` 与技能不会为 ACP 组装进 `<context>` 块（与原版 `AcpServer` 一致，原版由 `session.py` 完成）。
- `session.json`/`config.json` 按原版布局创建（`workdir`、`project`、`interactive`、`project_instructions=false`），不含 Provider 设置字段。
- 未在 Zed/JetBrains/浏览器宿主中做实机检查；`AcpTests`、`AcpMcpTests`、`AcpStdioTests`、`HtmlPreviewTests` 使用假模型与 MCP 服务器。

## 安全

ACP 是集成层，不是沙箱或审批层：命令仍以用户权限执行，没有 ACP 权限请求；客户端的 stdio MCP 服务器以同一用户运行。打开 ACP 会话不会自动信任文件夹——信任来自 `config.json`（由在该文件夹中的交互式 Freehand 运行决定），否则不会接入项目指令和技能。详见 [security.md](security.md)。
