<div align="center">

# Freehand.NET

**基于 .NET 11、`Microsoft.Extensions.AI`、`Microsoft.Agents.AI` 与 MCP 的编程 Agent —— 带终端 TUI、浏览器界面、Electron 桌面壳与编辑器 ACP，核心思想来自 FreeHand：一个 shell 工具、一个可由模型自行编辑的上下文文件，以及每回合的状态计数器。**

[![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![CI](https://github.com/VincentRoole/Freehand.net/actions/workflows/ci.yml/badge.svg)](https://github.com/VincentRoole/Freehand.net/actions/workflows/ci.yml)
[![MCP](https://img.shields.io/badge/MCP-Model%20Context%20Protocol-00A67E)](https://modelcontextprotocol.io/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**中文** | [English](README.en.md)

</div>

---

Freehand.NET 是 [microsoft/FreeHand](https://github.com/microsoft/FreeHand) 的 C# / .NET 11 移植与演进。原版的原则保持不变：给模型一个 shell、它自己的记忆和一个计数器——其余由模型决定。一个 `bash` 工具、约 200 词的描述性系统提示、保存在模型自行编辑的文件中的上下文、用同一 shell 写入的记忆文件，以及每回合之后的一行计数器（回合、上下文大小、token、费用、耗时）。

在此核心之上，本移植还提供原版具有的界面：OpenCode 风格终端 TUI（`freehand-agents`）、由 `freehand-web` 提供的原版浏览器界面、Electron 桌面壳（`desktop/`）、基于 stdio 的 ACP（`Freehand.Acp`）、模型目录与图标（`Freehand.Catalog`）、HTML 预览库（`Freehand.Preview`）、ChatGPT / GitHub Copilot / Google Cloud 登录（`Freehand.Auth`）、可选 Valkey 存储、本地语音输入，以及 Harbor 基准运行器（`Freehand.Harbor`）。

> [!WARNING]
> **默认没有沙箱。** 模型生成的命令以当前用户权限在你的 shell 中执行，可读取、修改或删除任何可访问的文件并访问网络。可用 `--sandbox` 或 `sandbox: true` 显式开启操作系统写沙箱（只允许写工作目录与会话目录；Linux 需要 `bwrap`，macOS 使用 `sandbox-exec`，Windows 不支持并在执行任何命令前报错），但它不限制读取与网络。处理不受信任的任务时，请在隔离目录、虚拟机或容器中运行本 Agent。见 [docs/zh/security.md](docs/zh/security.md)。

---

## 功能

- **可靠的 Agent 循环** —— 被 API 拒绝的上下文编辑自动回滚（`context.last_good.json`）、工具调用/结果配对修复、带 `Retry-After` 的 HTTP/流重试、空回复重试、上下文压缩（阈值、窗口边缘、溢出并产生 `context_full`）、回合与费用限制、完整工具输出保存到 `log/outputs/`，以及 `meta.json` 中的持久计数器。
- **Provider** —— OpenAI Chat Completions、OpenAI Responses API 与 Anthropic Messages，支持提示缓存（`prompt_cache_key` + `session_id` 头、`x-session-id`、Anthropic/OpenRouter 的 `cache_control`）、推理强度（`off/low/medium/high/xhigh/max`，默认 `high`）、跨回合推理回传（加密推理项、带签名的 thinking 块、`reasoning_content`/`reasoning_details`），以及可读的 Provider 错误信息。
- **OpenCode 风格终端 TUI（`freehand-agents`）** —— 可滚动信息流、带历史的输入编辑器、模型选择（`Ctrl+P`/`Ctrl+M`）、流式输出、带上下文计量器的状态栏、语音输入（`Alt+D`），以及用于模型、推理、MCP、技能、上下文、会话详情、快照（`/undo`、`/rewind`）、导出、统计、Git 与连接的斜杠命令。
- **浏览器界面（`freehand-web`）** —— 在 `127.0.0.1` 上通过一次性令牌提供原版页面（`src/Freehand.Web/wwwroot`）：会话与项目、SSE 流式输出、附件与图片、模型选择、设置、文件/PDF/Markdown 预览、Git 面板、集成终端、文件快照与回滚、下一问题建议、MCP 工具发现、ChatGPT / GitHub Copilot / Google Cloud 登录、套餐限额、导出、搜索、回收站，以及本地工作台 API；`--daemon` 可后台运行（`web.json`、空闲退出）。详见 [docs/zh/web-ui.md](docs/zh/web-ui.md)。
- **桌面应用（`desktop/`）** —— Electron 窗口、原生菜单与快捷键、带声音的应用内通知卡片、草稿恢复与服务监管。它在空闲端口启动 C# `freehand-web` 可执行文件（不依赖 Python 运行时）并自行管理进程；见 [desktop/README.zh.md](desktop/README.zh.md)。
- **编辑器 ACP（`Freehand.Acp`）** —— 基于 stdio 的换行分隔 JSON-RPC 实现 Agent Client Protocol v1：`session/new`、`session/prompt`、`session/cancel`、`session/load`、图片与会话级 MCP 服务器；ACP 宿主以 `stream=false` 配置核心，因此回复以单个 `agent_message_chunk` 到达；见 [docs/zh/acp.md](docs/zh/acp.md)。
- **模型上下文协议（MCP）** —— 官方 `ModelContextProtocol` SDK、`stdio` 与 `http` 传输、来自 `appsettings.json`/`.mcp.json`/`~/.freehand/mcp.json` 的配置、项目服务器信任询问、环境清理与故障服务器隔离。
- **Agent 技能（`SKILL.md`）** —— 本地与全局技能，渐进式披露，`load_skill`、`/skills`、`/skill <name>` 与 `/<name>` 命令，以及项目命令文件（`/init`、`/review`、`~/.freehand/commands/*.md`）。
- **记忆（`MEMORY.md`）** —— 两个普通 Markdown 文件（全局与项目），新会话第一条消息中以随机边界的资料块载入；可选 Valkey 同步。
- **项目上下文** —— 会话第一条消息带 `<context>` 块，包含环境、受信任的 `AGENTS.md`/`CLAUDE.md` 指令与技能目录。
- **钩子** —— 通过 `Microsoft.Agents.AI.AgentHooks` 的 AGENT-HOOKS-0.1 拦截点（默认观察，按需强制执行），以及 `~/.freehand/config.json` 中的用户 shell 钩子（`on_session_start`、`pre_bash`、`post_bash`、`post_turn`）。
- **可选的写沙箱** —— `--sandbox` / `sandbox: true` 开启操作系统写沙箱（移植自 Neo）：只允许写工作目录、会话目录及其 `tmp`（`TMPDIR`/`TEMP`/`TMP` 指向它）与链接的 Git 目录，其余只读；Linux 用 `bwrap`，macOS 用 `sandbox-exec`，没有受支持的机制时在执行任何命令前报错。
- **环境策略** —— 模型命令与用户钩子默认拿不到名字像密钥的变量（`*KEY*`、`*SECRET*`、`*TOKEN*`、`*PASSWORD*`、`*CREDENTIAL*`）；`shell_environment_policy` 可按确切名字放行（`allow`）或退回继承全部（`ignore_default_excludes: true`），非法的策略值在读取配置时报错。
- **快照、导出、统计、Git** —— 供 `/undo`/`/rewind` 使用的按回合文件快照、HTML/Markdown 导出、跨 Freehand/Codex/Claude Code 的 token 统计，以及带确认与推送目标校验的 Git 操作。
- **Valkey（可选）** —— 记忆、技能、模型自有键值空间（`kv`）与 `--harness` 对话历史存储在 Valkey/Redis OSS 中，文件作为工作副本。
- **语音、目录、预览与登录** —— 本地 ONNX 语音转文字（`Freehand.Voice`）、内置模型元数据与品牌图标（`Freehand.Catalog`）、回环 HTML 预览库（`Freehand.Preview`，已接入 Web API），以及 Provider 登录与凭据：ChatGPT 套餐（Codex app-server RPC 与用量限额）、GitHub Copilot（官方 Copilot CLI runtime）、Google Cloud ADC 与 Vertex AI（`Freehand.Auth`）。

---

## 架构

```mermaid
flowchart TB
    subgraph Clients["Clients"]
        TUI["freehand-agents (TUI / plain / headless)"]
        WEB["freehand-web (Kestrel + wwwroot page)"]
        DESK["desktop/ (Electron shell)"]
        ACP["Freehand.Acp (ACP v1 stdio)"]
        HARBOR["Freehand.Harbor (benchmark runtime)"]
    end

    subgraph Agents["Freehand.Agents"]
        FA["FreehandAgent (AIAgent)"]
        HOOKS["FreehandHooks (AGENT-HOOKS-0.1)"]
    end

    subgraph Core["Freehand.Core"]
        Agent["Agent loop: tools, compaction, retries, context, meter"]
        Shell["Shell (bash / pwsh + job objects)"]
        Memory["MEMORY.md + ProjectContext + Skills"]
    end

    subgraph Providers["Providers"]
        OAI["Freehand.OpenAI (Chat Completions, Responses)"]
        ANT["Freehand.Anthropic (Messages)"]
    end

    subgraph Support["Support"]
        VALKEY["Freehand.Valkey"]
        VOICE["Freehand.Voice"]
        CATALOG["Freehand.Catalog"]
        PREVIEW["Freehand.Preview"]
        AUTH["Freehand.Auth (ChatGPT / Copilot / Google)"]
        WORKBENCH["Freehand.Workbench (file snapshots)"]
        MCP["MCP servers (ModelContextProtocol)"]
    end

    TUI --> FA
    FA --> HOOKS
    FA --> Agent
    ACP --> Agent
    HARBOR --> Agent
    WEB --> Agent
    DESK --> WEB
    Agent --> Shell
    Agent --> Memory
    Agent --> OAI
    Agent --> ANT
    Agent -. "AIFunction" .-> MCP
    TUI --> VALKEY
    TUI --> VOICE
    TUI --> CATALOG
    WEB --> CATALOG
    WEB --> PREVIEW
    TUI --> AUTH
    WEB --> AUTH
    TUI --> WORKBENCH
    WEB --> WORKBENCH
```

### 仓库布局

| 路径 | 说明 |
|---|---|
| `src/Freehand.Core/` | Agent 循环（`Agent`）、shell（`Shell`）、压缩（`Compaction`）、错误映射（`ModelErrors`）、价格表、项目上下文/信任（`ProjectContext`）、进度提醒、技能（`SkillRegistry`）、两级记忆。通过 `Microsoft.Extensions.AI` 与 Provider 解耦。 |
| `src/Freehand.Cli/` | 独立 `freehand` CLI（`-p`、交互行、模型检查、会话、技能、MCP、`limits`、`models --sync`、`acp`、`web`、`kv`；ChatGPT/Copilot/Google 登录与套餐限额在此未接入 `Freehand.Auth`，请用 `freehand-agents` 或 Web UI）。 |
| `src/Freehand.Agents/` | `Microsoft.Agents.AI` harness：`FreehandAgent : AIAgent`、`FreehandSession`、`FreehandHarnessAgent`、AGENT-HOOKS 接线。 |
| `src/Freehand.Agents.Host/` | `freehand-agents` 可执行文件：OpenCode TUI（深浅主题、`/theme`）、斜杠命令、快照、导出、统计、Git 流程、MCP 管理与信任、用户命令/钩子、附件/输入、建议、语音输入、ChatGPT/Copilot/Google 登录命令、`web` 与 `kv` 子命令、Serilog `Journal`。 |
| `src/Freehand.Auth/` | 凭据与登录：ChatGPT 套餐（Codex app-server JSON-RPC 客户端、用量限额）、GitHub Copilot（官方 Copilot CLI runtime 桥）、Google Cloud ADC / 带 PKCE 的 OAuth loopback 与 Vertex AI 客户端。 |
| `src/Freehand.Workbench/` | 按回合文件快照（`Snapshots`）：供 `/undo`、`/rewind` 与 Web `changes`/`rewind-preview` API 使用的私有影子 git 仓库。 |
| `src/Freehand.OpenAI/` | OpenAI Provider：Chat Completions 与 Responses API（`IChatClientProvider`）、提示缓存、厂商推理字段、错误翻译。 |
| `src/Freehand.Anthropic/` | Anthropic Messages Provider，支持自适应 thinking、提示缓存断点、带签名/脱敏的 thinking 块。 |
| `src/Freehand.Web/` | `freehand-web` 服务（ASP.NET Core/Kestrel，`127.0.0.1`，令牌 + 票据 + SSE）：会话、工作台 API、集成终端（ConPTY/pty）、快照、建议、MCP 发现、套餐限额、Provider 登录、可选 `--daemon` 后台模式（`web.json`），以及 `wwwroot/` 中的原版浏览器页面。 |
| `src/Freehand.Acp/` | `Freehand.Acp` 可执行文件：ACP v1 stdio 服务、会话 MCP 代理/桥、`mcp` CLI；`Preview/` 为 `Freehand.Preview`（回环 HTML 预览，已供 Web API 使用，尚未接入 ACP）。 |
| `src/Freehand.Catalog/` | 内置模型元数据与品牌图标（`ModelMetadata`、`ModelIcons`），数据取自原版；`freehand models --sync` 把内置目录写入 `~/.freehand/models.json`，不联网。 |
| `src/Freehand.Valkey/` | 可选 Valkey 存储：记忆/技能同步、`ValkeySession`、`kv` 命令、`ValkeyChatHistoryProvider`。 |
| `src/Freehand.Voice/` | 本地语音输入：WASAPI 采集、重采样、mel 频谱、ONNX GigaAM 模型、术语表。 |
| `src/Freehand.Mcp/` | 内置 MCP 搜索 Provider（`SerperSearch`、`McpSearch`）。 |
| `src/Freehand.Harbor/` | Harbor 基准运行时（`freehand-harbor`）：在任务容器内运行核心循环，写出 `log/result.md` 与 `.state/meta.json`。 |
| `integrations/harbor/` | Harbor 的 Python 适配器（`freehand.integrations.harbor:FreehandAgent`）、`publish.sh` 与文档。 |
| `desktop/` | 围绕 `freehand-web` 的 Electron 桌面壳：窗口、菜单、通知、草稿恢复、更新检查、打包配置。 |
| `docs/` | 英文文档：一致性报告、Web UI、ACP、配置、安全、Copilot、Google Vertex、基准；`docs/zh/` 为中文翻译。 |
| `tests/Freehand.Tests/` | xUnit v3 测试套件（1422 个测试：Windows 本机 1419 通过、3 跳过——符号链接权限与 Linux/macOS 沙箱），运行于 `Microsoft.Testing.Platform`，使用假 `IChatClient`/HTTP 处理器。 |

---

## 快速开始

### 前置条件

- [.NET 11 SDK](https://dotnet.microsoft.com/download)（`global.json` 要求 `11.0.100` 或更新的 11.0.x）
- `bash`（Windows 上用 Git Bash）或 PowerShell 7（`pwsh`）
- 仅桌面壳需要 Node 22.12+（`desktop/`）

### 构建与运行

```powershell
# 克隆并构建整个解决方案
git clone https://github.com/VincentRoole/Freehand.net.git
cd Freehand.net
dotnet build Freehand.slnx

# 交互式 OpenCode TUI（使用 appsettings.json 中的默认 Provider）
dotnet run --project src/Freehand.Agents.Host

# 使用 Anthropic 并开启扩展 thinking
dotnet run --project src/Freehand.Agents.Host -- --provider anthropic --thinking medium

# 单次无头任务（过程 → stderr，最终答案 → stdout）
dotnet run --project src/Freehand.Agents.Host -- --provider anthropic -p "找出当前目录中最大的文件"

# 浏览器界面（打印带一次性令牌的 URL）
dotnet run --project src/Freehand.Web

# 供编辑器使用的 ACP 服务（stdio 上的 JSON-RPC）
dotnet run --project src/Freehand.Acp
```

---

## 浏览器界面与桌面应用

`freehand-web` 在 `127.0.0.1` 上提供原版页面，启动地址中带令牌。主要功能：会话、项目与搜索；SSE 流式回合；消息队列/引导与中断；图片与文件附件；模型选择与连接；设置；文件、PDF、Markdown 与回环 HTML 预览；Git 面板；集成终端；按回合文件快照与回滚；下一问题建议；MCP 工具发现；ChatGPT / GitHub Copilot / Google Cloud 登录与套餐限额；导出；回收站；No-project 工作区；技能与项目脚本。API 面、安全检查与剩余限制见 [docs/zh/web-ui.md](docs/zh/web-ui.md)（例如 `workbench-ui.json` 状态没有修订排序，本仓库没有浏览器端到端测试）。

`desktop/` 中的 Electron 壳包装同一页面：查找并启动 `freehand-web --port 0 --cwd <文件夹>`，解析打印出的地址，监管并在失败时重启服务，退出时停止它。`freehand-web` 自身也有后台模式（`freehand-web --daemon`，地址写入 `~/.freehand/web.json`，空闲退出；`freehand-agents web --background` 复用或启动它），桌面壳目前尚未使用。它保留原版菜单与快捷键、带声音的应用内通知卡片、草稿恢复，以及未配置更新源时优雅降级的更新检查。见 [desktop/README.zh.md](desktop/README.zh.md)。

```powershell
cd desktop
npm install
npm start          # FREEHAND_WEB_BIN=... npm start 指定特定 freehand-web
npm run check      # 不依赖 Electron 的静态检查
```

---

## ACP

`Freehand.Acp` 在 stdin/stdout 上通过 Agent Client Protocol v1 暴露 Agent：`initialize`、`session/new`、`session/prompt`、`session/cancel`、`session/load`、文本/资源/图片内容，以及客户端提供的 stdio 或 Streamable HTTP MCP 服务器。模型与端点来自 `FREEHAND_MODEL`/`FREEHAND_API_KEY`/`FREEHAND_BASE_URL`（或 `OPENAI_*`）；CLI 的 `freehand acp` 使用已保存的 Provider 设置启动同一服务。ACP 宿主以 `stream=false` 创建核心，因此回答以单个 `agent_message_chunk` 到达。协议面、限制、MCP 代理、预览与差异（无 ACP 重试通知，预览仅接入 Web API）见 [docs/zh/acp.md](docs/zh/acp.md)。

---

## 交互式 TUI 控制

### 键盘快捷键

| 快捷键 | 操作 |
|---|---|
| `Ctrl+P` / `Ctrl+M` | 打开交互式模型选择器（会话中切换 Provider/模型） |
| `Enter` | 提交提示；模型工作时用于引导（下一步送达） |
| `Alt+Enter` / `Shift+Enter` | 在输入中换行 |
| `Tab` | 补全斜杠命令、`@file` 路径或技能名 |
| `↑` / `↓` | 浏览输入历史；回合进行中在空输入上按 `↑` 取回最后排队的消息 |
| `Esc` | 停止运行中的回合（空闲时清空输入） |
| `Ctrl+L` | 清屏并重绘 |
| `Ctrl+U` / `Ctrl+W` | 清空输入行 / 删除前一个词 |
| `Ctrl+V` | 附加剪贴板图片（`[Image #n]`，随消息发送） |
| `Alt+D` | 语音输入（开始/停止听写） |
| `Ctrl+C` | 取消运行中的任务（或清空输入 / 连按两次退出） |
| `Ctrl+D` | 空输入时退出 |

### 斜杠命令

| 命令 | 说明 |
|---|---|
| `/help` | 显示可用命令与快捷键 |
| `/model [query]` | 打开模型选择器或直接切换 |
| `/thinking [level]` | 推理强度与显示：`on`、`off`、`low`、`medium`、`high`、`extrahigh`、`show`、`hide` |
| `/voice [command]` | 语音输入状态、麦克风与 ASR 模型选择 |
| `/theme [dark\|light\|auto]` | 终端主题（深浅调色板） |
| `/mcp [reload]` | 显示已连接的 MCP 服务器与工具（或重连） |
| `/skills` | 列出发现的 `SKILL.md` 技能 |
| `/skill <name> [task]` | 激活指定技能运行任务（简写 `/<技能名> [task]`） |
| `/context` | 显示会话目录、模型与 token 统计 |
| `/details […]` | 会话详情与历史（SQLite/JSON） |
| `/undo` | 将文件恢复到上一条消息之前的状态（Host 快照） |
| `/rewind [number]` | 将文件恢复到选定的检查点 |
| `/export [file]` | 将会话导出为 HTML，或以 `.md` 文件名导出 Markdown |
| `/stats [days] [--by-model]` | 一段时间内的 token 用量（Freehand、Codex、Claude Code） |
| `/git` | 仓库状态与下一步建议 |
| `/commit <message>`、`/push`、`/pull`、`/branch <name>`、`/worktree <branch>`、`/merge-back` | Git 操作，带确认与推送目标校验 |
| `/connections` | 来自设置的命名连接 |
| `/suggest` | 按需预测下一条消息 |
| `/init`、`/review`、`/<自有命令>` | 内置命令与 `~/.freehand/commands/*.md`、`.freehand/commands/` 中的用户命令 |
| `/clear` | 开始新会话并重置 token 计数器 |
| `/exit` | 退出 `freehand-agents` |

`@file` 补全路径，`!command` 执行你自己的 shell 命令并把输出共享给模型（`!!command` 则不共享给模型）。

---

## 配置

设置位于 `src/Freehand.Agents.Host/appsettings.json`。API 密钥与个人覆盖配置放在 `src/Freehand.Agents.Host/appsettings.Local.json`（已 git 忽略）或 `FREEHAND_*` 环境变量中。

配置优先级（从低到高）：`appsettings.json` → `appsettings.Local.json` → `FREEHAND_*` 环境变量 → 命令行参数（`--provider`、`-m`、`--base-url`、`--context-window`、`--thinking`）。

### `appsettings.Local.json` 示例

```json
{
  "Freehand": {
    "Provider": "anthropic",
    "Providers": {
      "anthropic": {
        "Type": "Anthropic",
        "ApiKey": "sk-ant-..."
      },
      "openai": {
        "Type": "OpenAI Responses",
        "ApiKey": "sk-..."
      }
    }
  }
}
```

### 可选的模型价格与默认推理强度

在 `Providers.<name>.Models[]` 的任意模型中添加价格字段，即可在底部状态栏实时显示美元费用：

```json
{
  "Id": "claude-sonnet-5-5",
  "Name": "Claude Sonnet 5.5",
  "ContextLimit": 200000,
  "OutputLimit": 16000,
  "InputPricePerMillion": 3.0,
  "OutputPricePerMillion": 15.0,
  "CachedInputPricePerMillion": 0.3,
  "ReasoningEffort": "medium"
}
```

### CLI 参数（`freehand-agents`）

```text
-p, --prompt <text>         单次无头任务
    --provider <name>       Freehand:Providers 中的 Provider 键
-m, --model <id>            模型 ID
    --base-url <url>        覆盖端点 URL（如 http://localhost:11434/v1）
-C, --workdir <dir>         项目文件夹（默认当前目录）
    --session <file.json>   加载/保存序列化会话状态
    --timeout <sec>         默认 shell 命令超时（120）
    --context-window <n>    覆盖计量器的上下文窗口大小
    --thinking <level>      推理强度：off, low, medium, high, extrahigh (xhigh, max)
    --plain, --no-tui       使用经典逐行模式而非 OpenCode TUI
    --no-mcp                禁用 MCP 服务器连接
    --trust-project-mcp     本次运行无需询问即启动工作目录的 MCP 服务器
    --no-memory             不读取 MEMORY.md
    --harness               使用 Microsoft.Agents.AI.Harness 模式
    --hyperlight            启用 Microsoft.Agents.AI.Hyperlight 微型虚拟机沙箱（execute_code）
    --hyperlight-backend    客户机后端：python（默认）、js、wasm
    --hyperlight-module     wasm 后端使用的 .wasm/.aot 模块路径
    --mcp-skills            在 --harness 中从已连接 MCP 服务器加载远程技能（SEP-2640）
    --auto-approve          在 --harness 中自动批准工具调用
    --no-hooks              不运行 Agent 钩子（Freehand:Hooks:Enabled）
-h, --help                  显示帮助
```

完整设置（`config.json` 各键、Valkey、钩子、登录、Harbor）见 [docs/zh/config.md](docs/zh/config.md)。

---

## 项目

**项目**是 Agent 的工作文件夹：启动程序的目录，或 `-C` 指定的目录。系统提示给出其完整路径并告知模型：

- 在项目内，它按需读取和修改文件；
- 在项目外，只在你要求或任务无法完成时读取文件；
- 任何项目外的修改只在你的要求下进行——否则回合以向你提问结束。Agent 自己的记忆文件与上下文文件不受此限。

这是写在提示中的约定，**不是保护**：程序不会检查或阻止，模型也可能忽略。使用 `-p` 时没有对话，模型的提问会结束任务。

---

## MCP 服务器

在 `appsettings.json`（`Freehand:McpServers`）或标准 `.mcp.json` / `mcp.json` 文件（项目目录或 `~/.freehand/mcp.json`）中配置 MCP 服务器。本地项目配置覆盖全局配置。`Freehand.Mcp` 还包含在 `Freehand:McpProviders` 下配置的内置 Provider（`serper`、`mcp-search`）。

```json
{
  "mcpServers": {
    "filesystem": {
      "command": "npx",
      "args": ["-y", "@modelcontextprotocol/server-filesystem", "."]
    },
    "remote-docs": {
      "url": "https://example.com/mcp",
      "headers": {
        "Authorization": "Bearer ..."
      }
    }
  }
}
```

### 信任项目 MCP 服务器

MCP 服务器是以你的权限运行的命令，而工作目录可能属于别人的仓库。来自 `Freehand:McpServers` 与 `~/.freehand/mcp.json` 的服务器受信任；工作目录中 `.mcp.json` / `mcp.json` 的服务器不受信任：

- **交互运行**（TUI 或 `--plain`）：启动新的项目服务器前，Freehand 显示其名称、来源文件、完整命令行（或 URL）、工作目录以及环境变量和请求头及其值（长值截断），然后询问；默认答案为否。值只显示在屏幕上，日志只记录名称。
- **是**：启动该服务器，并在 `<FREEHAND_HOME>/trusted-mcp.json` 中按“该目录 + 服务器名 + 配置的 SHA-256”记住。命令、参数、env、URL 或请求头有任何变化都会再次询问。哈希只覆盖配置，不覆盖命令所运行脚本的内容。
- **否**：不启动（`/mcp` 显示为不受信任），且不记住。若项目服务器与全局服务器同名，则使用全局服务器。
- **`-p` 或 stdin 重定向**：无人可询问，因此跳过不受信任的项目服务器并给出警告。
- **`--trust-project-mcp`**：本次运行启动全部项目服务器且不保存任何内容。`--auto-approve` 不影响此行为。
- 对项目服务器，即使受信任，会改变代码加载的常见变量也总是从 `env` 移除：`PATH`、`PATHEXT`、`COMSPEC`、`NoDefaultCurrentDirectoryInExePath`、`NODE_OPTIONS`、`NODE_PATH`、`BASH_ENV`、`ENV`、`PYTHONSTARTUP`、`PYTHONPATH`、`PYTHONHOME`、`PYTHONINSPECT`、`JAVA_TOOL_OPTIONS`、`_JAVA_OPTIONS`、`JDK_JAVA_OPTIONS`、`PERL5OPT`、`PERL5LIB`、`RUBYOPT`、`RUBYLIB`、`DOTNET_STARTUP_HOOKS`、`LD_*`、`DYLD_*`、`CORECLR_*`、`COR_*`、`GIT_*`、`npm_config_*`。该列表不可能完备——批准前请先阅读这些值。
- 对每个 stdio 服务器（无论是否受信任），不带目录的命令（`npx`）只在 `PATH` 中查找，绝不在工作目录或当前目录查找；找不到则不启动。相对路径（`./tools/x`）对受信任服务器相对于 `~/.freehand/mcp.json` 或 `appsettings.json` 所在目录解析，对项目服务器相对于服务器的工作目录解析。每个 stdio 服务器还会得到 `NoDefaultCurrentDirectoryInExePath=1`，避免 Windows 上 `cmd` 在服务器按名称调用程序时从工作目录拾取同名文件。

---

## 记忆（`MEMORY.md`）

Freehand 用两个普通 Markdown 文件保存记忆。模型用自己的 shell 工具维护它们——没有独立记忆工具、没有自动事实提取、没有摘要。

| 层级 | 默认路径 | 适用 |
|---|---|---|
| 全局 | `<FREEHAND_HOME>/MEMORY.md`（`FREEHAND_HOME` 默认 `~/.freehand`） | 所有目录 |
| 项目 | `<工作目录>/.freehand/MEMORY.md` | 当前项目（Agent 的工作目录） |

- 在**新**会话开始时，两个文件都会包含在第一条消息中，分别标注层级与完整路径，与你的请求分开。缺失文件报告为空，并给出写入路径。超过 `MaxChars`（默认 20000 字符）的文件会被截断，并注明省略了多少。
- 从已有 `context.json` 继续的会话不会再次得到记忆：它已在上下文中。
- 系统提示只给出文件名并说明可以编辑；记什么由模型决定。
- 项目文件位于工作目录，可能属于别人的仓库：其内容作为用户消息中的数据传入，绝不放入系统提示。

**查看或清除** —— 文件是普通文本：用编辑器打开，或删除后重新开始（`Remove-Item ~/.freehand/MEMORY.md`、`Remove-Item .freehand/MEMORY.md`）。`freehand` 与 `freehand-agents` 的启动行（以及 Host 日志）显示两个路径及其大小，从不显示内容。

**关闭** —— `freehand` 与 `freehand-agents` 的 `--no-memory`，或在 `appsettings.json` 中：

```json
"Memory": { "Enabled": false, "GlobalPath": "", "ProjectPath": "", "MaxChars": 20000 }
```

`GlobalPath` 与 `ProjectPath` 覆盖默认值（相对路径分别相对于 `FREEHAND_HOME` 和工作目录解析）。记忆适用于 Freehand 模式；`--harness` 模式不使用它。

## Agent 技能（`SKILL.md`）

技能按优先级自动发现（本地覆盖全局）：
1. `<workdir>/.freehand/skills/`
2. `<workdir>/.claude/skills/`
3. `<workdir>/.agents/skills/`
4. `~/.freehand/skills/`
5. `~/.agents/skills/`
6. `Freehand:SkillDirectories` 中的自定义路径

每个技能是一个包含带 YAML frontmatter 的 `SKILL.md` 的文件夹：

```markdown
---
name: code-review
description: Review local git changes for bugs, security issues, and test coverage.
---
# Code Review Instructions

1. Run `git diff` to inspect all staged and unstaged changes.
2. Check for nullability, edge cases, and missing unit tests.
```

## Valkey 存储（可选）

记忆与技能可以存放在 Valkey（或 Redis OSS；不需要搜索模块）中，以便会话与机器共享。文件仍然保留：**Valkey 是事实来源，文件是工作副本**。模型仍以文件方式用 shell 编辑记忆；程序负责文件与存储之间的核对。

**启用** —— `appsettings.json` 中 `Freehand:Valkey:Enabled = true`，或 `FREEHAND_VALKEY=<host:port>`（对没有设置文件的 `freehand` CLI 同样生效）。密码**只能**来自 `FREEHAND_VALKEY_PASSWORD` 或 `appsettings.Local.json`；`appsettings.json` 中的值被忽略。密码不会进入日志或消息；地址显示时不带密码。

```json
"Valkey": {
  "Enabled": false, "Connection": "localhost:6379", "User": "", "UseSsl": false,
  "ConnectTimeoutMs": 500, "ResponseTimeoutMs": 1000, "KeyPrefix": "freehand", "ProjectId": "",
  "Memory": true, "Skills": true, "Kv": true, "KvMaxValueBytes": 262144,
  "HarnessChatHistory": false, "RetrySeconds": 60
}
```

| 内容 | Valkey 键 | 工作副本 |
|---|---|---|
| 全局记忆 | `freehand:global:memory` | `<FREEHAND_HOME>/MEMORY.md` |
| 项目记忆 | `freehand:project:<id>:memory` | `<project>/.freehand/MEMORY.md` |
| 技能（整个文件夹：`SKILL.md`、`scripts/…`） | `freehand:{global\|project:<id>}:skill:<name>` | `<FREEHAND_HOME>/skills/<name>`、`<project>/.freehand/skills/<name>` |
| 模型自己的键（`kv`） | `freehand:{global\|project:<id>}:kv:<key>` | 无 |
| `--harness` 历史（`HarnessChatHistory`） | `freehand:history:<conversation>` | 无 |

`<id>` 为 `ProjectId` 或项目文件夹完整路径的哈希（Windows 上不区分大小写）；设置 `ProjectId` 可在多台机器间共享项目记忆。技能的 `index.json` 不存储——由 `SKILL.md` 重建。

- **时机**：会话开始前与**每个任务结束后**（包括中断或失败的任务），不是任务内的每个模型步骤——长任务中途的记忆编辑在任务结束时才到达 Valkey。
- **方式**：比较三个版本——文件、Valkey 值与上次同步的哈希（`<FREEHAND_HOME>/` 与 `<project>/.freehand/` 中的 `valkey-sync.json`）。一方变化 → 复制到另一方。双方都变 → 文件得到 Valkey 版本，本地版本保留在旁（`MEMORY.local-<time>.md`、`skills-conflicts/<name>-<time>`），并在日志（以及会话开始时的提示）中注明。删除文件会删除键；Valkey 中缺失的键绝不删除文件——文件会被重新上传。
- 位于链接（符号链接、junction）后的项目记忆或技能既不读也不写；来自服务器且路径超出其文件夹的技能会被拒绝。首次同步时上传已有的 `MEMORY.md` 与技能。
- **未配置** → 不改变任何东西。**不可用** → 一次连接尝试（`ConnectTimeoutMs`）、一条警告，会话在文件上运行，提示不提及 Valkey。**会话中途丢失** → 不动文件、一条警告、`RetrySeconds` 后再试。Valkey.Glide 的原生日志关闭，stdout 只输出答案。
- 存储在运行时，模型会被告知记忆与技能是 Valkey 条目的工作副本，并且它有自己的键：`<program> kv --help`。不规定何时使用。`--harness` 中不添加（那里没有 shell）。

`kv` 是程序的独立运行——不需要模型、MCP、信任询问或 API 密钥：

```powershell
freehand-agents kv set notes/plan "step 1" --ttl 12h
freehand-agents kv get notes/plan
freehand-agents kv list notes/ --limit 50
freehand-agents kv del notes/plan --scope global
```

键最多 200 个字符，范围 `A-Z a-z 0-9 . _ : / -`，值最大 `KvMaxValueBytes`；默认项目作用域。退出码：0 成功，1 键不存在或值过大，2 参数错误或存储未启用，3 服务器不可用。

**安全**：没有密码或 TLS 的远程地址会在启动时警告。项目通过键前缀隔离，而不是通过权限——共享服务器上请使用 Valkey ACL。Valkey 内容像记忆文件一样到达模型：作为随机边界块中的数据，绝不放入系统提示。

**对照真实服务器检查**（测试使用内存存储）：步骤见 [docs/zh/config.md](docs/zh/config.md#valkey可选)。

---

## 钩子（`Microsoft.Agents.AI.AgentHooks`）

`freehand-agents` 在**两种**模式下都接入 `Microsoft.Agents.AI.AgentHooks`（核心：`ResponsibleAI.AgentHooks`）的 AGENT-HOOKS-0.1 拦截协议。每个任务触发八个点：

| 点 | 时机 | 普通模式 | `--harness` |
|-------|------|-------------|-------------|
| `agent_startup` | 任务开始 | ✓ | ✓ |
| `input` | 模型前的用户任务 | ✓ | ✓ |
| `pre_model_call` / `post_model_call` | 每次模型请求前后 | ✓ | ✓ |
| `pre_tool_call` / `post_tool_call` | 每次 shell 命令/工具调用前后 | ✓（来自核心事件） | ✓（函数中间件） |
| `output` | 最终回答 | ✓ | ✓ |
| `agent_shutdown` | 任务结束（`completed`、`cancelled`、`error`） | ✓ | ✓ |

该包自带的工厂（`AsAIAgentWithAgentHooks`）只构造 `ChatClientAgent`，因此 Freehand 在自己的接缝处调用包的公开 `InterceptionEmitter`。

两种模式（`Freehand:Hooks:Enforce`）：

- **观察**（`false`，默认）—— emitter 以 `EvaluateOnly` 运行。钩子子系统不会停止或改变任何运行：`deny`/`transform` 裁决、序列化错误、原生库失败都只变成一行警告（`⚑ hook <point> 返回 deny（…）——观察模式下不生效` / `⚑ hook <point> 未应用： …`），运行继续使用原始数据。模型流式输出不延迟；`pre_model_call` 只收到消息角色（实测：200 条消息 × 2 KB——带角色每次 1.5 ms，带全文 28 ms）。原生核心不可用时，启动时一条警告，程序不启用钩子继续运行。
- **强制执行**（`true`）—— 按包的方式应用裁决：`deny` 停止该步骤，拦截器异常或超时算 `host_error` deny，没有拦截器的点也被拒绝。代价：流式模型回复会缓冲到 `post_model_call` 裁决，且 `pre_model_call` 收到完整消息文本。等桩里有真实逻辑再开启。

开箱即用时每个点都是**桩**（`src/Freehand.Agents.Host/HookStubs.cs`），不阻止、不取消、不改变任何东西——始终返回 `Verdict.Allow`，只向日志（stderr + 日志文件；TUI 中写入对话记录；绝不写 stdout）写一行：

```text
⚑ hook pre_tool_call [14:02:11.305] bash: echo 钩子
⚑ hook post_tool_call [14:02:11.371] bash ok，66 毫秒：钩子 ↵ [exit 0, 0.1s]
```

详情截断到 200 字符；API 密钥与类似密钥的值（`api_key=…`、`--api-key …`、`Bearer …`、`sk-…`）会被遮蔽。用 `"Freehand": { "Hooks": { "Enabled": false } }` 或 `--no-hooks` 关闭钩子——此时不挂接任何东西。将自己的逻辑写入对应 `On…` 方法体（替换而非删除桩）。强制执行模式下 transform 裁决尚未回写：此类运行会以错误停止。

用户 shell 钩子是另一套机制：`~/.freehand/config.json` 中 `"hooks"` 下的 `on_session_start`、`pre_bash`、`post_bash`、`post_turn` 条目。`pre_bash` 接入核心 `AgentOptions.PreBashHook`（`src/Freehand.Core/UserHooks.cs`、Host `CoreIntegration.PreBashHook` 与 Web 会话），非零退出（或超时/启动失败）会在命令运行前拒绝它并告知模型原因（`bash: blocked by hook: …`）。它独立于 AGENT-HOOKS 的观察/强制模式，在 `-p`、TUI 与 Web 界面中生效；`--no-hooks` / `Freehand:Hooks:Enabled=false` 也会关闭用户钩子。

---

## 模型目录、语音、预览与基准

- **Freehand.Catalog** —— 内置 `model-metadata.json` / `model-icons.json` 中的 `ModelMetadata`（上下文窗口、能力、推理等级、价格）与 `ModelIcons`（sha256 与原版一致，不联网）；供 Web UI 与 ACP 使用，`models --sync` 将其写入 `~/.freehand/models.json`。
- **Freehand.Voice** —— 本地语音转文字：WASAPI 麦克风采集、16 kHz 重采样、mel 频谱、ONNX GigaAM 模型、术语表；TUI 中通过 `Alt+D` 与 `/voice` 使用。
- **Freehand.Preview** —— 回环 HTML 预览库（按文件夹授权、允许的内容类型、大小限制、sandbox CSP）；已接入 `Freehand.Web`（`preview_url`），尚未接入 ACP。
- **Freehand.Harbor / integrations/harbor** —— Harbor 基准适配器：`freehand-harbor` 在任务容器内运行，Python 适配器维持原版 Harbor 流程。见 [docs/zh/benchmarks.md](docs/zh/benchmarks.md) 与 [integrations/harbor/README.zh.md](integrations/harbor/README.zh.md)。

### 运行基准测试

**评测 Freehand 请使用它的无界面（headless）运行时**：与交互版相同的智能体回路和系统提示，只是不要求模型
向用户描述命令；进度提示与后续问题建议默认关闭。

- **Harbor 类基准**：使用内置的 [Harbor 适配器](docs/zh/benchmarks.md)。
- **其他评测框架**：在任务环境里直接运行 [`freehand-harbor` 运行时](src/Freehand.Harbor/)（读取
  `$FREEHAND_SESSION` 下的 `config.json` 与 `task.md`）。
- **简单自动化**：`freehand-agents -p "任务"` 用本地配置直接无交互运行。

安装与配置见[基准测试说明](docs/zh/benchmarks.md)。

---

## 作为库使用

### `Freehand.Core`

```csharp
using Freehand.Core;
using Microsoft.Extensions.AI;

IChatClient client = /* 任意 Microsoft.Extensions.AI Provider */;
var skills = SkillRegistry.Discover(workingDirectory: "work");

var agent = new Agent(client, new AgentOptions
{
    SessionDirectory = "session",
    WorkingDirectory = "work",
    Pricing = new ModelPricing(InputPerMillion: 3.0m, OutputPerMillion: 15.0m, CachedInputPerMillion: 0.3m),
    AdditionalTools = skills.Skills.Count > 0 ? [skills.CreateLoadTool()] : null,
    AdditionalSystemPrompt = skills.BuildSystemPromptSection(),
});

agent.Event += e => Console.Error.WriteLine(e);
var reply = await agent.RunAsync("Summarize this repository", cancellationToken);
```

### `Freehand.Agents`（`Microsoft.Agents.AI`）

```csharp
using Freehand.Agents;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

IChatClient client = /* 任意 Microsoft.Extensions.AI Provider */;
AIAgent agent = new FreehandAgent(
    client,
    sessionsRoot: "sessions",
    directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = "work" });

var session = await agent.CreateSessionAsync();
await foreach (var update in agent.RunStreamingAsync("Find the largest file", session))
{
    Console.Error.Write(update.Text);
}

var saved = await agent.SerializeSessionAsync(session);
```

---

## 测试

测试套件使用 **xUnit v3** 与 `Microsoft.Testing.Platform`，配合确定性的假 `IChatClient`/HTTP 处理器（不需要网络或 API 密钥）：

```powershell
dotnet test Freehand.slnx
```

当前解决方案构建为 0 警告，套件共 1422 个测试：Windows 本机上 1419 通过、3 跳过（符号链接权限，以及只在 Linux/macOS 上有意义的两个沙箱测试；本机装有 PowerShell 7，两个 `pwsh` 测试照常运行，未安装时它们会跳过，CI runner 上会运行）。GitHub Actions 工作流 `.github/workflows/ci.yml` 在 `ubuntu-latest` 与 `windows-latest` 上执行 Release 构建、全部测试与两个 Node 静态检查。界面的静态检查：

```powershell
node scripts/check-web.mjs          # 页面文件、引用与 node --check
node desktop/scripts/check.js       # 桌面壳文件与 node --check
```

---

## 文档

- [README.en.md](README.en.md) — English README（英文版）。
- [docs/parity-report.md](docs/parity-report.md) / [中文](docs/zh/parity-report.md) — 与原版 FreeHand 的对比：一致 / 有意不同 / 仍落后 / 不适用。
- [docs/config.md](docs/config.md) / [中文](docs/zh/config.md) — 各程序的设置、`config.json`、各键、Valkey、钩子。
- [docs/web-ui.md](docs/web-ui.md) / [中文](docs/zh/web-ui.md) — Web 服务、API 与界面限制。
- [docs/acp.md](docs/acp.md) / [中文](docs/zh/acp.md) — ACP 服务、会话 MCP 与预览。
- [docs/security.md](docs/security.md) / [中文](docs/zh/security.md) — 安全模型与已知差距。
- [docs/copilot.md](docs/copilot.md) / [中文](docs/zh/copilot.md) — GitHub Copilot 登录与官方 CLI runtime。
- [docs/google-vertex.md](docs/google-vertex.md) / [中文](docs/zh/google-vertex.md) — Google Cloud ADC 与 Vertex AI（Gemini、Claude）。
- [docs/benchmarks.md](docs/benchmarks.md) / [中文](docs/zh/benchmarks.md) — Harbor 基准运行。
- [integrations/harbor/README.md](integrations/harbor/README.md) / [中文](integrations/harbor/README.zh.md) — Harbor 适配器与运行时。
- [desktop/README.md](desktop/README.md) / [中文](desktop/README.zh.md) — 桌面壳。
- [src/Freehand.Acp/README.md](src/Freehand.Acp/README.md) / [中文](src/Freehand.Acp/README.zh.md)、[src/Freehand.Catalog/README.md](src/Freehand.Catalog/README.md) / [中文](src/Freehand.Catalog/README.zh.md) — 库说明。

---

## 许可与归属

基于 [MIT License](LICENSE) 授权。
原始 FreeHand 概念与基础系统提示来自 [microsoft/FreeHand](https://github.com/microsoft/FreeHand)，Copyright (c) Microsoft Corporation（MIT License）。
