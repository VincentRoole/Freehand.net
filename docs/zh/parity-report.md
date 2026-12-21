# Freehand.NET 与原版 FreeHand 一致性报告

[English](parity-report.md) | 中文

移植状态截至 2026-12-21（`master`）。原版仅作为只读参考（`microsoft/FreeHand`，Python）；下文路径分别相对于两个仓库的根目录。评级：

- **一致** — 行为与原版相同（或差异无人可观察）；
- **有意不同** — Windows / .NET / `IChatClient` / C# 服务端的实现选择；
- **仍然落后** — 模型或人可以感知的差距；
- **不适用** — 移植中没有对应子系统。

第一版一致性报告（“回滚、重试、上下文压缩、缓存、推理均未实现”）已经过时：核心、Provider 与各界面现已覆盖这些领域。

## 概要

- **核心（`Freehand.Core`）** 基本补齐了第一版报告的缺口：`context.last_good.json` 回滚、工具调用/结果配对修复、带 `Retry-After` 的 HTTP/流重试、上下文压缩（阈值、窗口边缘、溢出并产生 `context_full`）、`max_turns`/`max_cost_usd`、`<session>/meta.json` 中的状态行、`log/outputs/` 中的完整命令输出、两级 `MEMORY.md`、包含环境、`AGENTS.md`/`CLAUDE.md` 与技能目录的 `<context>` 块、用户钩子（`on_session_start`、`pre_bash`、`post_bash`、`post_turn`）、空回复重试、分类器拒绝（`stopped_refusal`）、含缓存写入与长上下文费率的计价。
- **会话配置** 由 `Agent` 直接从 `config.json` 读取：`shell_environment_policy`（`inherit`/`ignore_default_excludes`/`exclude`/`include_only`/`allow`/`set`；默认隐藏名字像密钥的变量——有意偏离，见「安全模型」；且始终向 shell 传入 `FREEHAND_SESSION`）、`retry_budget_s`、`request_max_retries`、`stream_max_retries`、`unbounded_connection_retries`、`stream_idle_timeout_ms`、`stream`（流式默认关闭）、`keep_reasoning_items`、`parallel_tool_calls`、`prompt_cache_key: false`、`image_max_bytes`、`progress_updates`、`compaction`、`pricing_per_token`、`service_tier`、`send_reasoning`、`max_output_tokens`、`request_extra`、`accounts`、`reasoning_effort`、`reasoning_summary`、`workdir`、`bash_timeout_s`、`tool_output_max_chars`、`context_window`、`status_line`、`trace_dir`；`instruction_fallbacks`（官方 #770）为没有 `AGENTS.md` 的已信任文件夹选择后备指令文件（默认 `["CLAUDE.md"]`；只收普通可见文件名）。
- **Provider（`Freehand.OpenAI`、`Freehand.Anthropic`、`Freehand.Auth`）** 发送提示缓存键与会话头（Responses 中的 `prompt_cache_key`，Chat Completions 的 `x-session-id`；现在 `prompt_cache_key: false` 会同时关闭两者）、缓存断点、默认 `high` 的推理强度（含 `off`/`xhigh`/`max`）、推理回传与保存（加密推理项、带签名的 thinking 块、`reasoning_content`/`reasoning_details`）、`service_tier`、`max_output_tokens`、`request_extra`、`accounts` 部署映射。
- **使用登录的界面**：Web UI（`/api/login`）与 Host TUI/CLI（`freehand-agents login`）支持 ChatGPT 套餐、GitHub Copilot、Google Cloud/Vertex AI；独立 `freehand` CLI 对上述登录和 `limits` 仍输出未接入提示。
- **Web（`Freehand.Web`）** 现已集成终端（Windows 为 ConPTY，Unix 为 `pty`，最多 12 个）、文件快照与回滚、下一问题建议（`next_question`）、MCP 工具发现、`/api/workbench/limits` 与 `limits-install`、ChatGPT/Copilot/Google 登录、回环 HTML 预览（`Freehand.Preview` 提供 `preview_url`）、后台模式（`freehand-web --daemon`、`web.json`、空闲退出、`web --background`/ensure 结果中的 `stale`；`freehand-agents web --background` 复用或启动它），以及按需分页的会话历史索引（官方 #780：`GET /api/sessions/{id}?history=recent|sent&before=`）、打开快照与 `said`+`seq` 及过期重放整体替换（官方 #856：页面加载与事件流之间不漏字、不重字）、原始大小写并跨行内标签的页内查找与重绘后重新执行（#848、#853）、可被滚轮/按键/指针打断的缓动时间线跳转（#871）、折叠时锚定可见回复（#858）、草稿跟着新会话走（#851）与按会话保存草稿附件（#852）、手动「标为未读」与 Activity 分开统计运行中/待查看（#868），以及 `asked_count`（#824：回退预览与导出计数不重建时间线）。
- **ACP（`Freehand.Acp`）** 实现了协议面（会话、提示、取消、加载、图片、stdio/HTTP 的会话级 MCP、`mcp` 桥）。ACP 宿主创建核心时 `stream=false`，因此回复是单个 `agent_message_chunk`；重试/传输事件以及 `stopped_refusal`/`context_full` 状态不会作为 ACP 通知发出。`Freehand.Preview` 已接入 Web API，尚未接入 ACP。
- **测试与 CI**：716 个 xUnit v3 测试（Windows 本机 713 通过、3 跳过：符号链接权限与缺少 `pwsh`）。此前偶发失败的 `LimitsTests.RealCodexProcess_SpeaksJsonRpcOverStdio` 不再依赖 `cmd.exe` 的 `set /p` 管道行为（假 Codex 服务器改为 PowerShell 脚本）。`.github/workflows/ci.yml` 在 `ubuntu-latest` 与 `windows-latest` 上构建、运行全部测试与两个 Node 静态检查。

## 汇总表

| 领域 | 状态 | 说明 |
|---|---|---|
| Agent 循环、上下文文件、计数器 | 一致 | 回滚、配对修复、重试、压缩、限额、输出、状态行 |
| 记忆（`MEMORY.md`）、上下文块、技能 | 一致 | 两级记忆，`<context>` 含环境/指令/技能 |
| Shell 与环境 | 一致 / 有意不同 | `bash`/`pwsh` 探测、进程树终止、`shell_environment_policy`（默认隐藏名字像密钥的变量，`allow` 按名放行，用户钩子用同一份策略）、`FREEHAND_SESSION` |
| 用户钩子与 AGENT-HOOKS | 一致 / 有意不同 | AGENT-HOOKS 默认观察并带桩；用户 `pre_bash` 可阻止命令 |
| Provider（Chat Completions、Responses、Anthropic） | 一致 | 提示缓存、推理回传、`service_tier`、`max_output_tokens`、`request_extra`、`accounts` |
| ChatGPT 套餐登录与限额 | Host/Web 一致；`freehand` CLI 仍落后 | Codex app-server RPC，用量窗口缓存；CLI `login chatgpt`/`limits` 仍是桩 |
| GitHub Copilot | 一致（官方 CLI runtime） | `COPILOT_HOME` 文件存储、信任询问、模型列表；`freehand` CLI 未接入 |
| Google Cloud / Vertex AI | 一致 / 仍落后 | ADC `authorized_user`/`service_account`、OAuth loopback、Gemini/Claude 客户端；不支持 `external_account`/`impersonated` |
| `freehand` CLI | 有意不同的子集 | 子命令丰富；登录与 `limits` 未接入 `Freehand.Auth`；模型客户端仅 Chat Completions |
| `freehand-agents` TUI | 一致 / 有意不同 | 主题/品牌、`/theme`、快照、导出、统计、Git 流程、语音、建议；消息中间补全技能并在发送时展开（#772）；底栏上方的个人状态行（#739）；主题检测仅用 `COLORFGBG`（无 OSC 11/2031 查询） |
| Web 服务与页面 | 一致 / 有意不同 | 原版 `wwwroot`、终端、快照、建议、MCP 发现、限额、登录、后台模式、会话历史索引与分页（#780）；`workbench-ui.json` 无修订排序 |
| HTML 预览（`Freehand.Preview`） | Web 一致；ACP 不适用 | 回环授权与 CSP；Web `preview_url` 可用；ACP 未暴露 |
| ACP | 一致 / 仍落后 | 完整 v1 协议面与会话 MCP；非流式配置，无重试/传输事件 |
| 桌面壳 | 有意不同 | Electron 前台启动并监管 `freehand-web --port 0`；未使用 `--daemon`；打包未验证 |
| Harbor 与基准运行时 | 一致 / 有意不同 | C# 运行时、Python 适配器；适配器不再固定平价定价，费用未知时 `cost_usd` 为 `null`，`pricing_per_token` 作为覆盖（#794、#796）；核心已支持 `prompt_cache_key=false`；Docker 与 linux-x64 发布未验证 |
| 安全模型 | 一致 / 有意不同 | 默认无沙箱；可选的操作系统写沙箱移植自 Neo（`sandbox: true` / `--sandbox`，Linux 用 `bwrap`，macOS 用 `sandbox-exec`，Windows 拒绝），名字像密钥的变量默认不交给命令——两者都是有意偏离；信任询问、仅本机监听；Unix 上 `~/.freehand`/`auth.json` 已设 0700/0600 |
| CI 与测试 | 一致（新增） | GitHub Actions Ubuntu + Windows；偶发测试已修 |

## 分区详情

### 1. 核心（`src/Freehand.Core`）

- 会话状态：`session.json`、`config.json`、`context.json`、`context.last_good.json`、`meta.json`、`prompt.md`、`messages.json`、`images/`、`log/outputs/`、`log/journal.jsonl`（Web）、`.state/`（会话锁，`session.lock` 使用 `FileShare.None`）。
- 请求参数从 `config.json` 读取（见概要）。模型可编辑 `context.json`；无效或被 API 拒绝的编辑会回滚到 `context.last_good.json`。
- 上下文压缩沿用原版策略（`compaction.enabled`、`threshold_tokens`、`reserve_tokens`、`keep_recent_tokens`、Provider/模型窗口、溢出）。
- 流式：核心支持流式响应与空闲超时；`stream` 默认为 `false`。
- 钩子：AGENT-HOOKS-0.1 八个点（默认观察，`Enforce` 时应用裁决）；`~/.freehand/config.json` 的 `pre_bash` 在命令执行前阻止，并向模型返回 `bash: blocked by hook: …`。
- 个人状态行（官方 #739）：`UserHooks.StatusLine` 只从主目录 `config.json` 解析 `status_line`（或别名 `footer_command`）；`UserHooks.RunStatusLine` 运行一次并在退出码为 0 时返回 stdout 首行（否则视为没有）；`StatusLineRunner` 在后台运行（绝不阻塞打字），非零退出、超时或空输出清空那一行，空闲期间按 `refresh_s` 刷新（最小 1 秒，回合进行中等待）。
- `shell_environment_policy` 过滤模型命令与用户钩子的环境；`FREEHAND_SESSION` 始终加入命令环境。**有意偏离原版**：原版在未设置 `ignore_default_excludes: false` 时继承全部；这里默认移除名字含 `KEY`、`SECRET`、`TOKEN`、`PASSWORD`、`CREDENTIAL` 的变量（与 Neo 一致），`allow` 按确切名字有意放行，`ignore_default_excludes: true` 退回原版行为，非法的策略值在读取文件时报错而不是悄悄关闭过滤。

### 2. Provider（`Freehand.OpenAI`、`Freehand.Anthropic`、`Freehand.Auth`）

- Chat Completions：`max_completion_tokens`/厂商字段、推理强度字段、`service_tier`、`request_extra`、`accounts` 部署映射、通过 `x-session-id` 发送 `prompt_cache_key`。
- Responses API：请求头与请求体的 `session_id`/`prompt_cache_key`，`prompt_cache_key: false` 时关闭；`reasoning.encrypted_content`、推理摘要、`service_tier`、`max_output_tokens`、`request_extra`。
- Anthropic：Messages API、自适应 thinking、带签名/脱敏的 thinking 块、`cache_control` 断点（包括 OpenRouter 上的 Anthropic 模型）、`max_tokens`。
- 登录：ChatGPT 设备/app-server 流程、Copilot 官方 CLI runtime（禁用系统钥匙串，文件存放在 `copilot-sdk`）、Google ADC 与带 PKCE 的 OAuth loopback，以及 Gemini/Claude 的 Vertex AI 客户端。
- 已知差距：Google 凭据类型 `external_account` 与 `impersonated_service_account` 会被明确拒绝。

### 3. `freehand` CLI（`src/Freehand.Cli`）

- 子命令：`login`、`logout`、`status`、`models [--provider] [--sync]`、`check`、`sessions`、`trace`、`skills`、`mcp`（含 `gc`）、`doctor`、`stats`、`update`、`acp`、`web`、`limits`，以及 `kv`。
- `models --sync` 把内置 `Freehand.Catalog` 元数据写入 `~/.freehand/models.json`（不联网）。
- CLI 项目不引用 `Freehand.Auth`：`login chatgpt`、`login copilot`、`login vertex`、`login vertex-claude` 和 `limits` 会报告不可用；请使用 `freehand-agents` 或 Web UI。
- CLI 的模型客户端为 OpenAI Chat Completions（SDK `ChatClient`）。

### 4. Host TUI（`src/Freehand.Agents.Host`）

- OpenCode 风格 TUI，含深浅色调色板、品牌 logo/slogan、`/theme [dark|light|auto]`；自动主题检测只读 `COLORFGBG`（不做 OSC 11/2031 查询），否则使用默认值。
- 斜杠命令、快照（`/undo`、`/rewind`）、导出、统计、Git 流程、建议（`/suggest`）、语音（`Alt+D`、`/voice`）、MCP 管理与信任询问、技能、连接、`web [--background]`、`kv`，以及 ChatGPT/Copilot/Vertex/Vertex Claude 的 `login`/`logout`。
- 消息中间的技能（官方 #772）：消息里词边界上的 `/词` 只补全技能（`Inputs.Complete` + `Completion.Tab`；已点名的不再出现；反引号与围栏代码里的词经 `UserCommands.Prose` 跳过），发送时展开（`UserCommands.ExpandInline` / `Expand`）：每个点名的技能附一行「读它的 SKILL.md」，开头的 `/技能` 保留参数，普通消息不再读取技能目录。
- 个人状态行（官方 #739）：控制台在启动、每回合结束、`/model` 与 `/thinking` 之后运行配置的命令；那一行画在底栏上方，保留 ANSI 颜色、去掉 OSC 转义、按终端宽度截断；显示期间滚动区让出一行。
- `freehand-agents login limits` 仍是占位实现（“Plan usage limits are unavailable…”）；ChatGPT 套餐用量请在 Web UI/API 中查看。
- TUI 与交互式 `--plain` 模式传入 `Interactive = true`，因此进度更新与交互式提示生效。

### 5. Web 服务与界面（`src/Freehand.Web`）

- ASP.NET Core/Kestrel 仅监听 `127.0.0.1`，使用原版 `wwwroot` 页面（25 个文件），具备令牌/票据校验、CSP、`Host`/`Origin` 校验、带 `Last-Event-ID` 的 SSE。
- 会话历史（官方 #780）：`HistoryIndex`（`HistoryIndex.cs`）为每个会话保存 `log/journal.jsonl` 的轮次边界、已解析的尾部和文件状态（`SessionController.HistoryIndex`）；追加只解析新写的部分，被重写或替换的日志从头重建索引，写了一半的最后一行不缓存。`GET /api/sessions/{id}?history=recent` 返回最近的一页（`history`、`previews`、`older`），`&before=<游标>` 返回更早的一页（只有这一页），`?history=sent&before=` 返回该段中此人的输入供输入框使用；过期的游标返回 `409 history_changed`，格式不对返回 `400`；不带 `history` 时仍返回完整历史。页面用一个 `DocumentFragment` 一次渲染一页（`replay`/`olderFragment`），点击按钮、滚到顶部、时间线轨道和页内查找都会按需加载更早的页（`loadThrough`），↑ 通过 `history=sent` 分页。C# 没有 `os.path.samestat`：索引用长度、写入时间和已解析前缀末尾 1 KB 的字节（而非 inode）判断"同一个文件变长了"。
- 工作台：文件、Git 面板、脚本、技能、CSV 预览、按回合快照/回滚、集成终端（Windows 为 ConPTY，Unix 为 `pty`，最多 12 个）、MCP 工具发现（`/api/mcp/{name}/tools`）、设置、回收站、工作区、用量、任务、模型元数据/图标、连接、高级设置、状态（`workbench-ui.json`）。
- 会话：`SessionStore` 把高级设置复制到每个新会话的 `config.json`，核心按此应用（`request_extra`、`service_tier`、`max_output_tokens`、`compaction`、重试键、`stream_idle_timeout_ms`、`unbounded_connection_retries`，`shell_environment_policy` 通过 home 配置读取等）。聊天进行中可实时修改 `model`、`reasoning_effort`、`progress_updates`、`next_question`。
- 登录与 Provider：`/api/login` 支持 `chatgpt`、`copilot`（需先同意明文存储）、`google`/`vertex`/`vertex-claude`（回环 OAuth）与 API 密钥。`ResolveChatClient` 根据会话配置创建 Anthropic、Copilot、Vertex Gemini/Claude、Responses 或 Chat Completions 客户端。
- 限额：`/api/workbench/limits` 读取套餐用量（Codex app-server RPC，带缓存）；`limits-install` 可通过 npm 安装 Codex CLI。
- 建议：会话设置 `next_question` 开启时 `/api/sessions/{id}/suggestion` 工作（否则返回 `disabled`）。
- 后台模式：`freehand-web --daemon` 写入 `~/.freehand/web.json`（0600），记录构建 id，空闲退出；`WebDaemon.EnsureAsync` 复用同构建的存活服务或替换空闲的旧构建服务。桌面壳目前仍以前台方式启动服务。
- 打开快照（官方 #856）：首页带 `said` 与 `seq`；连接 `/api/sessions/{id}/events?after=<seq>` 先订阅再取快照，超出环形缓冲的过期重放由 hello 快照整体替换，缓冲内的按序补发，`seq` 不大于快照的事件被跳过——页面加载与事件流之间不漏字、不重字。
- 提问计数（官方 #824）：`SessionJournal.AskedCount` 按日志种类扫描计数（user 不带 `context_only`/`queued`，rewind 收缩计数），按字节切行；回退预览与 `asked_count` 用它而不重建时间线。
- 差异：`POST /api/workbench/state` 写入 `workbench-ui.json`；`client`/`seq` 会校验但不做修订排序（后写覆盖）。本仓库没有浏览器端到端测试。

### 6. ACP（`src/Freehand.Acp`、`Freehand.Preview`）

- `initialize`、`session/new`、`session/load`、`session/prompt`、`session/cancel`；文本、资源链接、内嵌 UTF-8 资源与图片（最多 8 张）；stdio 与 Streamable HTTP 会话 MCP 服务器，带代理与 `mcp` 桥；CLI 的 `freehand acp` 使用已保存的 Provider 设置启动同一服务。
- ACP 宿主构造 `AgentOptions` 时未启用流式，会话配置的 `stream` 默认 `false`，因此回复以单个 `agent_message_chunk` 到达；核心本身可流式，但 ACP 尚未启用。
- 重试/`transport_fallback` 事件与 `stopped_refusal`/`context_full` 状态不会作为 ACP 通知发送。
- `Freehand.Preview` 是独立库（回环授权、允许的内容类型、30 MB 上限、sandbox CSP）；`Freehand.Web` 通过 `preview_url` 提供预览；ACP 尚未接入。
- MCP 命令保留 `{session}` 占位符替换以保持兼容；核心现在也会为 shell 命令设置 `FREEHAND_SESSION`。

### 7. 目录、语音、工作台

- `Freehand.Catalog`：内置 `model-metadata.json` 与 `model-icons.json`（sha256 与原版一致）；`freehand models --sync` 与 `freehand-agents models --sync` 将内置目录写入 `~/.freehand/models.json`。
- `Freehand.Voice`：WASAPI 采集、16 kHz 重采样、mel 频谱、ONNX GigaAM 模型与术语表；在 TUI 中使用；ONNX 模型未随仓库打包，本次未做端到端验证。
- `Freehand.Workbench`：Host 与 Web 共用的按回合文件快照。

### 8. 桌面（`desktop/`）

- Electron 窗口、原生菜单/快捷键、带声音的通知卡片、草稿恢复、未配置更新源时优雅降级的更新检查。
- 查找 `freehand-web`，以 `--port 0 --cwd <folder>` 启动，解析打印出的 URL，用 `/api/ping` 监管，退出时通过 `/api/shutdown` 停止。不使用 `freehand-web --daemon`/`web.json`。
- Electron GUI、smoke 运行、打包与安装程序未在本环境执行。

### 9. Harbor 与基准运行时（`src/Freehand.Harbor`、`integrations/harbor`）

- `freehand-harbor` 读取 `$FREEHAND_SESSION/{config.json,task.md}`，运行一个核心回合，写出 `log/result.md`、`log/harness.log`、`log/outputs/`、`context.json`、`meta.json` 和 `.state/meta.json`。
- Python 适配器沿用原版 Harbor 流程（setup、run、轮询 `.state/meta.json`、下载日志）。
- 核心对 Responses 与 Chat Completions 均支持 `prompt_cache_key=false`；此前运行时打印的差异说明已删除。
- Docker、`harbor run` 与自包含 `linux-x64` 发布未在此执行。

### 10. 测试、CI 与验证

- xUnit v3 + `Microsoft.Testing.Platform` 共 1466 个测试：本机 Windows 全部通过、5 跳过（符号链接权限等环境项）。GitHub runner 同样带 `pwsh`；符号链接测试在无权限时仍可能跳过。
- 本批次新增：`AskedCountJournalTests`（#824：日志边界、分隔符、损坏文件、与控制器计数一致）、`OpeningSnapshotTests`（#856：`said`/`seq` 字段、回合结束清空 `said` 并推进 `seq`、hello 快照整体替换过期重放、缓冲内补发不重不漏）、`StatusLineTests`（#739：解析含 `footer_command` 别名与 1 秒下限、只取首行、失败/超时/空输出清空、空闲刷新在回合进行中等待），以及 `UserCommandsTests` 的行内技能与 `CompletionTests` 的消息中间补全测试（#772）。
- 新增 `SessionHistoryTests`（对应官方 `tests/test_session_history.py`）：分页窗口拼起来等于完整历史（排队消息、图片、回退）、`previews` 数量、`history=sent` 不带游标为 `400`、非法游标 `400`、回退后旧游标 `409`、追加只解析新增的行（`ParsedLines`）、被重写/替换的日志重建、超大一轮保持完整、写了一半的最后一行可重试。
- 修复的偶发测试：`LimitsTests.RealCodexProcess_SpeaksJsonRpcOverStdio` 原先用 `codex.cmd` 模拟服务器，通过 `cmd.exe` 的 `set /p` 读取 stdin；连续到达的管道行有时会丢失，导致 RPC 超时。Windows 测试夹具现改用 PowerShell 假服务器（`[Console]::In.ReadLine()`），已连续运行 20 次并做 5 次完整测试验证（添加新缓存键测试前后分别为 3 次与 2 次）。
- 新增 `ProviderCacheTests.PromptCacheKeyFalse_OmitsCacheKeyAndSessionHeaders`：`prompt_cache_key = false` 时 Responses 与 Chat Completions 都不发送缓存键和会话头。
- `.github/workflows/ci.yml`：在 `ubuntu-latest` 与 `windows-latest` 上执行 Release 构建 `Freehand.slnx`、`dotnet test --project … -c Release --no-build`、`node scripts/check-web.mjs`、`node desktop/scripts/check.js`；.NET SDK 来自 `global.json`（`11.0.100`，`rollForward: latestFeature`），Node 22。

## 已知差异与差距

1. `freehand` CLI：`login chatgpt|copilot|vertex|vertex-claude` 与 `limits` 仍是占位实现；Host CLI/TUI 与 Web 已有完整实现。
2. `freehand-agents login limits` 仍是占位实现；套餐用量可通过 Web API/UI 查看。
3. ACP 以 `stream=false` 运行核心，不发送重试/传输通知；预览未接入 ACP。
4. TUI 主题检测只使用 `COLORFGBG`，无 OSC 11/2031 查询。
5. Web 工作台界面状态没有修订排序；没有浏览器端到端测试。
6. 桌面壳未使用服务端后台模式；Electron 打包与签名未验证。
7. 不支持 Google `external_account` 与 `impersonated_service_account` 凭据。
8. Unix 上 `~/.freehand` 与 `auth.json` 已按 0700/0600 处理，其他文件（如 `config.json`）沿用进程 umask（见 [security.md](security.md)）。
9. Harbor Docker 流程与 `linux-x64` 发布未验证；`Freehand.Voice` ONNX 推理未验证。
10. `SessionJournal.Timeline` 不会像原版那样从 `transcript.json` 还原 0.1 之前被截断在日志里的回复和工具参数（`_known_calls`，#780 将其改为按需读取）：本移植写出的日志从不像那样截断，只有这类旧原版会话的日志会显示截断后的文本。

## 本次未验证

- Ubuntu CI 运行与 `pwsh` 测试（本机无 PowerShell 7）；
- Electron 窗口、通知、smoke 运行与安装包；
- Harbor + Docker、发布的 `freehand-harbor` 运行时；
- 真实 API 端点、真实 Valkey 服务、语音 ONNX 模型；
- Web 页面的浏览器端到端测试。
