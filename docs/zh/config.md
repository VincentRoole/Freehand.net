# Freehand.NET 设置

[English](config.md) | 中文

本移植保留原版的三层设置，并按程序划分：

| 位置 | 内容 | 程序 |
|---|---|---|
| `src/Freehand.Agents.Host/appsettings.json` + `appsettings.Local.json` | Provider 连接、模型与限额、MCP、记忆、钩子、Valkey、语音、日志 | `freehand-agents` |
| `~/.freehand/config.json`（`FREEHAND_HOME`） | 新会话与界面设置、Web 连接、文件夹信任、用户钩子、Shell 环境策略 | `freehand-web`、desktop、`freehand`、`freehand-agents`（部分键）、`Freehand.Acp`、`freehand-harbor` |
| 环境变量 | API 密钥、模型/地址选择、Valkey、`FREEHAND_HOME` | 所有程序 |

`FREEHAND_HOME` 默认为 `~/.freehand`。会话与设置文件沿用原版布局：`config.json`、`auth.json`、`sessions/<id>/`、`workspaces/`、`trash/`、`skills/`、`commands/`、`MEMORY.md`、`logs/`、`workbench-ui.json`、`models.json`、`web.json`（后台模式）。会话目录包含 `session.json`、`config.json`、`context.json`、`context.last_good.json`、`meta.json`、`prompt.md`、`messages.json`、`images/`、`log/`（`outputs/`、Web 的 `journal.jsonl`）、`.state/`。

## `freehand-agents`：`appsettings.json`

示例（有删节；完整文件见 `src/Freehand.Agents.Host/appsettings.json`）：

```json
{
  "Freehand": {
    "Provider": "local-ai",
    "Model": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M",
    "Providers": {
      "openai": { "Type": "OpenAI", "Name": "OpenAI", "ApiKey": "", "Models": [ { "Id": "gpt-5", "Name": "GPT-5" } ] },
      "anthropic": {
        "Type": "Anthropic", "Name": "Anthropic", "ApiKey": "",
        "Models": [ { "Id": "claude-sonnet-5-5", "ContextLimit": 200000, "OutputLimit": 16000 } ]
      },
      "local-ai": {
        "Type": "OpenAI", "Name": "local AI", "BaseUrl": "http://localhost:38000/v1", "ApiKey": "",
        "Models": [ { "Id": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M", "Name": "Qwen4 35B A3B (local)",
                      "ContextLimit": 65536, "OutputLimit": 16384 } ]
      }
    }
  }
}
```

- `Type` 是 `FreehandSettings.Types` 中的 Provider 类型：`OpenAI`（Chat Completions）、`OpenAI Responses`（Responses API）、`Anthropic`（Messages API）。Google Vertex 也可用 `Auth: "google"` 加 Vertex `BaseUrl` 配置，或使用直接类型 `GoogleVertex`/`VertexAnthropic`。
- `Provider` 与 `Model` 选择当前连接和模型；`Models[]` 为数组，避免模型 ID 中的 `:`、`/` 破坏配置键。可选模型字段：`ContextLimit`、`OutputLimit`、`InputPricePerMillion`、`OutputPricePerMillion`、`CachedInputPricePerMillion`、`ReasoningEffort`（`off`、`low`、`medium`、`high`、`extrahigh`、`xhigh`、`max`）。
- `BaseUrl` 指定自定义 OpenAI/Anthropic 兼容端点；带自己 `BaseUrl` 的连接不要求密钥。
- `ApiKey` 只放在 `appsettings.Local.json`（已 git 忽略）或 `FREEHAND_APIKEY`。
- 其他分区：`McpServers`（`{ "name": { "Command", "Args", "Url", "Headers", "Env" } }`）、`McpProviders`（`serper`、`mcp-search`）、`SkillDirectories`、`Harness`、`Hyperlight`、`Voice`、`Memory`（`Enabled`、`GlobalPath`、`ProjectPath`、`MaxChars = 20000`）、`Hooks`（`Enabled = true`、`Enforce = false`）、`Valkey`。
- `Serilog` 配置日志：默认输出到 stderr 与 `%FREEHAND_HOME%/logs/freehand-.log`（TUI 中只写文件）。

优先级：`appsettings.json` → `appsettings.Local.json` → `FREEHAND_*` 环境变量 → 命令行参数。`FREEHAND_NAME` 对应 `Freehand:Name`，`FREEHAND_Providers__openai__ApiKey` 对应 `Freehand:Providers:openai:ApiKey`（双下划线表示嵌套）。`FREEHAND_APIKEY` 与 `FREEHAND_API_KEY` 是同一个键；另有 `FREEHAND_MODEL`、`FREEHAND_BASE_URL`。云端 OpenAI 在使用默认端点且无自有密钥时还会读取 `OPENAI_API_KEY`、`OPENAI_BASE_URL`、`OPENAI_MODEL`；内置 MCP Provider 使用 `SERPER_API_KEY`、`MCP_SEARCH_API_KEY`、`MCP_SEARCH_BASE_URL`。Valkey 密码只能来自 `FREEHAND_VALKEY_PASSWORD` 或 `appsettings.Local.json`（`appsettings.json` 中的值被忽略）。

### `freehand-agents` 参数

```text
freehand-agents -p "任务" [参数]       单次任务：过程 → stderr，最终答案 → stdout
freehand-agents [参数]                 对话（OpenCode TUI 或 --plain）
freehand-agents kv <命令> ...          Valkey 键值存储，不调用模型
freehand-agents web [--background]     启动或复用 Web 服务
freehand-agents login|logout|status|models|limits|...   账号与模型命令

  -p, --prompt <text>       单次任务
      --provider <name>     Freehand:Providers 中的连接
  -m, --model <id>          模型 ID
      --base-url <url>      自定义端点
  -C, --workdir <dir>       项目目录（默认当前目录）
      --session <file.json> 序列化会话文件（存在则继续）
      --timeout <sec>       默认命令超时（120）
      --context-window <n>  计数器使用的上下文窗口
      --thinking <level>    off、low、medium、high、extrahigh（也支持 xhigh/max）
      --plain, --no-tui     不使用 TUI 的逐行模式
      --no-mcp              不使用 MCP 服务器
      --trust-project-mcp   本次运行信任并启动项目 MCP 服务器
      --no-memory           不使用 MEMORY.md
      --harness             Microsoft.Agents.AI.Harness 模式
      --hyperlight          微型虚拟机沙箱（execute_code）；--hyperlight-backend python|js|wasm，
                            --hyperlight-module <文件>
      --mcp-skills          --harness 中使用远程技能（SEP-2640）
      --auto-approve        --harness 中自动批准工具调用
      --no-hooks            关闭 AGENT-HOOKS / 用户钩子（Freehand:Hooks:Enabled）
      --sandbox            模型命令的操作系统写沙箱（Freehand:Sandbox）：可写工作目录、会话目录及其 tmp；
                            Linux 用 bwrap，macOS 用 sandbox-exec；Windows 或缺少 bwrap 时在执行任何命令前报错
  -h, --help
```

`login` 支持 `chatgpt`、`copilot`、`vertex`、`vertex-claude`；`limits` 在 Host CLI 中仍是占位实现（Web 有 `/api/workbench/limits`）。`freehand-agents web --background` 调用 `WebDaemon.EnsureAsync` 并打印运行中服务的 URL；`--daemon` 是该辅助程序启动的隐藏模式。

## `freehand`（CLI）

子命令：`login`、`logout`、`status`、`models [--provider] [--sync]`、`check`、`sessions`、`trace`、`skills`、`mcp [tools|call|list|gc]`、`doctor`、`stats`、`update`、`acp`、`web`、`limits`、`kv`。参数：`-p "任务"`、`-m/--model`、`--base-url`、`-C/--workdir`、`--session <dir>`、`--timeout`、`--context-window`、`--sandbox`、`--price-in`、`--price-out`、`--price-cached`、`--no-memory`。API 密钥来自 `FREEHAND_API_KEY` 或 `OPENAI_API_KEY`（以及 `auth.json` 中保存的密钥）。Valkey 用 `FREEHAND_VALKEY=<host:port>` 开启（密码 `FREEHAND_VALKEY_PASSWORD`）；CLI 不同步技能（`Skills = false`）。`models --sync` 将内置目录写入 `~/.freehand/models.json`（不联网）。CLI 不引用 `Freehand.Auth`：`login chatgpt|copilot|vertex|vertex-claude` 与 `limits` 会提示不可用——请使用 `freehand-agents` 或 Web UI。`freehand acp` 使用已保存的 Provider 设置启动 ACP stdio 服务，`freehand web` 转发到 Web 服务（`--port`、`--no-open`、`--json`、`-C`）。

## `~/.freehand/config.json`（Web、desktop、会话、ACP）

单个 JSON 对象；键由 Web 设置、`/api/settings`、`/api/workbench/advanced`、`/api/workbench/connection`、`/api/trust`、`freehand`（信任）、ACP 安装与 Host 写入。损坏的文件不会被默认值覆盖：Web 服务健康检查会报告它（`workbench/repair-config` 会把它重命名为 `config.<ticks>.json` 并从空配置开始）。

顶层键：

| 键 | 取值 | 在移植中的作用 |
|---|---|---|
| `provider` | `openai-responses`、`openai-chat`、`anthropic`、`copilot`、`github-copilot` | Provider 选择；Web 为 `anthropic` 创建 Anthropic 客户端，为 `copilot` 创建 Copilot 客户端，`auth: google` 时创建 Vertex 客户端，其余为 Responses 或 Chat Completions |
| `model` | 模型 ID | 写入请求；默认 `gpt-6.1-sol` / `claude-opus-5-5` |
| `reasoning_effort` | `off`、`low`、`medium`、`high`、`xhigh`、`max` | `ChatOptions.Reasoning` 与 Provider 字段（默认 `high`） |
| `api_base`、`api_key_env`、`auth` | URL、环境变量名、`auto`/`api_key`/`chatgpt`/`google`/`none` | 最终端点（不跟随重定向）与密钥来源（`SessionStore.ApiKey`：先环境变量，再 `auth.json`）；无密钥的自定义端点发送 `no-key`；`auth=none` 允许空密钥；`auth=google` 使用 Google Cloud ADC（Vertex AI，见 [google-vertex.md](google-vertex.md)）；`provider=copilot` 使用 GitHub Copilot 登录（见 [copilot.md](copilot.md)） |
| `bash_timeout_s` | 1..86400 | 默认 Shell 命令超时 |
| `context_window` | 整数 | 上下文窗口；新会话从 `ModelData.ContextWindow` 获取（`models.json` → 内置目录 → 表） |
| `max_output_tokens` | 整数 | 复制到会话配置；核心设置 `ChatOptions.MaxOutputTokens` 与 Provider 覆盖字段 |
| `request_extra`、`service_tier`、`compaction`、`retry_budget_s`、`request_max_retries`、`stream_max_retries`、`unbounded_connection_retries`、`stream_idle_timeout_ms`、`keep_reasoning_items`、`parallel_tool_calls`、`prompt_cache_key`、`image_max_bytes` | — | Web 设置会保存；新会话复制到 `config.json`，由 `Agent` 应用（`request_extra`、`service_tier`、`max_output_tokens`、压缩、重试、空闲超时、推理保留、`prompt_cache_key: false`、图片预算） |
| `model_options` | `{ "<model>": { "context_window", "max_output_tokens", "image_max_bytes", "reasoning_effort", "request_extra", "service_tier" } }` | 选择该模型时覆盖写入会话配置 |
| `sandbox` | 布尔 | 显式开启模型命令的操作系统写沙箱（`ShellSandbox`，移植自 Neo）：只能写工作目录、会话目录及其 `tmp`（`TMPDIR`/`TEMP`/`TMP` 指向它）与链接的 Git 目录；Linux 用 `bwrap`，macOS 用 `sandbox-exec`；Host 中用 `--sandbox` / `Freehand:Sandbox`，`freehand` 中用 `--sandbox`；Windows 或缺少 `bwrap` 时在执行任何命令前报错；默认 `false` |
| `shell_environment_policy` | `{ "inherit", "ignore_default_excludes", "exclude", "include_only", "allow", "set" }` | 核心先从会话 `config.json`、再从主目录 `config.json` 读取，并过滤模型命令与用户钩子的环境。未配置或 `ignore_default_excludes: false`（默认）时，名字含 `KEY`、`SECRET`、`TOKEN`、`PASSWORD`、`CREDENTIAL`（不区分大小写）的变量不会传出；`allow` 按确切名字有意放行，`ignore_default_excludes: true` 退回完整继承；`inherit` 为 `all`（默认）、`core` 或 `none`。非法值在读取文件时即报错 |
| `gateway` | 含 `api_base` 的对象 | 构建端点时使用 `gateway.api_base` |
| `progress_updates` | 布尔 | 进度更新；缺省时 `Agent` 使用 `Interactive` |
| `next_question` | 布尔 | 开启 `/api/sessions/{id}/suggestion`；否则返回 `disabled`；新会话默认 `false` |
| `project_instructions` | 布尔 | 允许会话使用项目 `AGENTS.md`/`CLAUDE.md` 与项目记忆（由文件夹信任设置） |
| `connections`、`active_connection` | 对象、字符串 | 命名连接（`name`、`config`、`models`）与当前连接 |
| `web_theme` | `system`、`light`、`dark` | 页面主题 |
| `show_thinking`、`notify` | `titles`/`full`/`off`、`bell`/`system`/`off` | 页面设置 |
| `web_projects` | `{ "added": [...], "hidden": [...] }` | 侧边栏项目列表 |
| `project_scripts` | `{ "<folder>": [{ "name", "command", "setup" }] }` | 项目脚本（最多 30 个，单行命令最多 4000 字符） |
| `mcp_servers` | `{ "<name>": { "command", "args", "env" } \| { "url", "headers" } }` | Web 用户 MCP 服务器 |
| `projects` | `{ "<key>": "trusted" \| "untrusted" }` | 文件夹信任（`ProjectContext.Trust`/`SessionStore.Trust`） |
| `hooks` | `{ "on_session_start"\|"pre_bash"\|"post_bash"\|"post_turn": "command" \| { "command", "timeout_s" } \| [...] }` | Host 与 Web 的用户钩子（`Freehand.Core/UserHooks.cs`），超时 1..120 秒（默认 15）；`pre_bash` 非零退出会在命令执行前阻止它 |
| `status_line` | `"命令"` 或 `{ "command", "timeout_s", "refresh_s" }` | 仅用户自己的 shell 命令：它在 Host 终端底栏上方显示一行 stdout 首行输出（保留 ANSI 颜色，按终端宽度截断）；在会话开始、每回合结束、`/model` 和 `/thinking` 之后于后台运行，空闲期间每 `refresh_s` 秒刷新一次（`footer_command` 是它的别名）。命令在 stdin 收到 JSON 对象：`session`、`cwd`、`model`、`provider`、`effort`、`last_context_tokens`、`context_window`、`input_tokens`、`output_tokens`、`cost_usd`、`elapsed_s`、`status`。非零退出、超时或空输出都不显示，绝不会让回合失败；`timeout_s` 为 0.1..120 秒（默认 5），`refresh_s` 至少 1 秒（省略或 0 表示只在事件时刷新）。与 `hooks` 一样只从你自己的 `config.json` 读取，绝不由仓库提供，模型永远看不到它的输出。会话自己的 `config.json` 里的布尔 `status_line` 是另一个设置，保持不变（`UserHooks.StatusLine`） |
| `instruction_fallbacks` | 文件名列表 | 项目指令后备文件：已信任的文件夹里，没有 `AGENTS.md` 的目录改为读其中第一个存在的后备文件，两者从不并用（默认 `["CLAUDE.md"]`；`[]` 关闭后备）。只收普通的可见文件名：不带路径分隔符、不以点开头、不重复；不是数组的值回退到默认。只从主目录 `config.json` 读取（`ProjectContext.InstructionFileNames`） |

在新会话页面，模型选择器按连接逐个浏览已保存的连接。搜索可以跨连接进行，收藏也分别保存在各自连接中。
浏览不会改变默认连接。从其他连接选择模型后，该连接会成为新会话的默认连接，并将所选模型作为本次新会话的模型。

原版原生 `config.json` 键：核心识别 `provider`、`model`、`api_base`、`api_key_env`、`auth`、`reasoning_effort`、`reasoning_summary`、`workdir`、`bash_timeout_s`、`tool_output_max_chars`、`context_window`、`max_output_tokens`、`request_extra`、`service_tier`、`accounts`、`send_reasoning`、`prompt_cache_key`、`stream`、`stream_idle_timeout_ms`、`retry_budget_s`、`request_max_retries`、`stream_max_retries`、`unbounded_connection_retries`、`compaction`、`max_turns`、`max_cost_usd`、`pricing_per_token`、`status_line`、`progress_updates`、`shell_environment_policy`、`keep_reasoning_items`、`parallel_tool_calls`、`image_max_bytes`、`trace_dir`。`freehand-harbor` 与 `Freehand.Core.AgentOptions` 使用同样的键（见 [benchmarks.md](benchmarks.md)）。Web 把界面管理的子集复制进每个新会话的 `config.json`；直接编辑会话的 `config.json` 可设置其余键（例如 `stream: true`）。

## `auth.json` 与密钥

```json
{ "api_keys": { "OPENAI_API_KEY": "sk-...", "ANTHROPIC_API_KEY": "sk-ant-..." } }
```

环境变量名 → 密钥。进程环境变量优先于保存的密钥。Web UI 通过 `/api/login` 或 `POST /api/workbench/endpoint-key` 保存密钥（`auth.json`，原子写入）。ChatGPT 登录保存在 `auth.json`（`accounts`/`active`）；GitHub Copilot 登录在 `<FREEHAND_HOME>/copilot-sdk` 下的官方 runtime 中（同目录的 `copilot-status.json` 只含登录名与标志，不含机密）；Google Cloud 使用 gcloud ADC 文件或 `GOOGLE_APPLICATION_CREDENTIALS`。`/api/login` 支持 `chatgpt`、`copilot`（需要 `allow_plaintext` 同意）与 `google`/`vertex`/`vertex-claude`（回环 OAuth）。`auth.json` 在 Unix 上以 0600 写入（主目录保持 0700），见 [security.md](security.md)。

## Copilot 与 Google Vertex Provider

- **GitHub Copilot**：`provider: copilot`、`auth: auto`、`api_base: https://api.githubcopilot.com`，默认模型 `auto`。登录——`freehand-agents login copilot [--allow-plaintext] [--default]` 或 Web UI；模型列表——`freehand-agents models --provider copilot`；详情见 [copilot.md](copilot.md)。
- **Google Vertex AI**：`provider: openai-chat`（Gemini，默认 `google/gemini-4-neon`）或 `anthropic`（Claude，`claude-opus-5-5`），配 `auth: google` 与形如 `https://aiplatform.googleapis.com/v1/projects/<project>/locations/global[/endpoints/openapi]` 的 `api_base`。登录——`freehand-agents login vertex --project <id>` / `login vertex-claude`、ADC、GCE 元数据或内置 OAuth loopback；详情见 [google-vertex.md](google-vertex.md)。

## 模型目录

- 内置 `model-metadata.json` 与 `model-icons.json` 位于 `src/Freehand.Catalog/Data`（嵌入资源，sha256 与原版一致）。路径可用 `FREEHAND_MODEL_METADATA`、`FREEHAND_MODEL_ICONS` 或 `WebServerOptions` 覆盖。
- `~/.freehand/models.json` 是本地模型缓存：`ModelData` 优先从中读取上下文窗口/能力，否则用内置目录与已知窗口表。`freehand models --sync` 与 `freehand-agents models --sync` 把内置目录写入 `~/.freehand/models.json`；没有网络目录同步（忽略 `model_catalog_url`）。

## 记忆

全局 `<FREEHAND_HOME>/MEMORY.md` 与项目 `<工作目录>/.freehand/MEMORY.md` 都是普通 Markdown 文件，由模型用 Shell 编辑。新会话开始时两个文件以独立随机边界的块写入第一条消息（不是系统提示），上限 `MemoryMaxChars`（20000 字符），不跟随链接。`freehand`/`freehand-agents` 用 `--no-memory` 关闭，appsettings 中用 `Freehand:Memory:Enabled=false`；Web 没有总开关，项目记忆取决于 `project_instructions`。

## Valkey（可选）

`appsettings.json` 中的 `Freehand:Valkey` 分区（`freehand` 只用 `FREEHAND_VALKEY=<host:port>`）：

```json
"Valkey": {
  "Enabled": false, "Connection": "localhost:6379", "User": "", "UseSsl": false,
  "ConnectTimeoutMs": 500, "ResponseTimeoutMs": 1000, "KeyPrefix": "freehand", "ProjectId": "",
  "Memory": true, "Skills": true, "Kv": true, "KvMaxValueBytes": 262144,
  "HarnessChatHistory": false, "RetrySeconds": 60
}
```

键：`freehand:global:memory`、`freehand:project:<id>:memory`、`freehand:{global|project:<id>}:skill:<name>`、`freehand:{global|project:<id>}:kv:<key>`、`freehand:history:<conversation>`。`<id>` 是 `ProjectId` 或项目路径的哈希。同步在会话开始前与每个任务结束后执行；冲突时保留本地副本（`MEMORY.local-<time>.md`、`skills-conflicts/<name>-<time>`）。服务器不可用时只在文件上工作并给出一条警告；密码只来自 `FREEHAND_VALKEY_PASSWORD` 或 `appsettings.Local.json`；无密码或无 TLS 的远程地址会给出警告。模型自己的键通过 `kv` 子命令访问：

```powershell
freehand-agents kv set notes/plan "step 1" --ttl 12h
freehand-agents kv get notes/plan
freehand-agents kv list notes/ --limit 50
freehand-agents kv del notes/plan --scope global
```

键最多 200 个字符，取 `A-Z a-z 0-9 . _ : / -`；值不超过 `KvMaxValueBytes`；默认项目作用域。退出码：0 成功，1 键不存在或值过大，2 参数错误或存储未启用，3 服务器不可用。

## 钩子

- **AGENT-HOOKS-0.1**（`Freehand:Hooks:Enabled`、`Freehand:Hooks:Enforce`、`--no-hooks`）：八个点（`agent_startup`、`input`、`pre_model_call`/`post_model_call`、`pre_tool_call`/`post_tool_call`、`output`、`agent_shutdown`）；默认观察模式（`Enforce=false`），桩实现只记录 `⚑ hook <point>`。
- **用户钩子**（`~/.freehand/config.json` → `hooks`：`on_session_start`、`pre_bash`、`post_bash`、`post_turn`）：以用户身份运行的 Shell 命令（`Freehand.Core/UserHooks.cs`）。`pre_bash` 在 `-p`、TUI 与 Web 中接入核心 `AgentOptions.PreBashHook`；非零退出（或超时/启动失败）会阻止命令并向模型报告 `bash: blocked by hook: …`。被阻止的命令不会调用 `post_bash`。用户钩子独立于 AGENT-HOOKS 模式；`--no-hooks` / `Freehand:Hooks:Enabled=false` 会同时关闭两者。

## Harbor

`freehand-harbor` 读取 `$FREEHAND_SESSION/config.json`（原版运行时键：`provider`、`model`、`api_base`、`api_key_env`、`auth`、`reasoning_effort`、`pricing_per_token`、`workdir`、`bash_timeout_s`、`tool_output_max_chars`、`max_turns`、`max_cost_usd`、`context_window`、`compaction`、`send_reasoning`、`request_extra`、`service_tier`、`max_output_tokens`、`prompt_cache_key`、`stream`、重试键）与 `task.md`。详见 `integrations/harbor/README.md`。

## 移植设置中不存在的部分

- `cache_keepalive_s` 与 `cache_keepalive_max` 在 `config.json` 中被接受，但不会触发保活请求；
- `model_catalog_url` 未使用，目录同步不访问网络；
- 没有单独的 `freehand config` 命令；Host TUI 有 `/theme`，两个 CLI 都有 `models --sync`。
