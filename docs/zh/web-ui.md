# 浏览器界面（`freehand-web`）

[English](web-ui.md) | 中文

`src/Freehand.Web` 是原版 `src/freehand/server.py` 在 ASP.NET Core（Kestrel）上的移植，页面为原版 `wwwroot`（`src/freehand/web/` 的原样副本，位于 `src/Freehand.Web/wwwroot`）。浏览器与 `desktop/` 中的 Electron 壳使用同一页面。界面面向人：它不会给模型增加工具，也不改变对话上下文。

## 启动

```powershell
dotnet run --project src/Freehand.Web
# 或已构建的可执行文件：
src/Freehand.Web/bin/Debug/net11.0/freehand-web [--port <端口>] [--cwd <目录>] [--static-root <目录>] [--daemon]
```

- `--port`（`-p`）：`127.0.0.1` 上的端口；`0` 或省略时为随机空闲端口。
- `--cwd`（`-C`）：启动工作目录（新会话和项目查找的默认文件夹）。
- `--static-root`：页面目录；默认查找程序旁的 `wwwroot` 或向上找到 `src/Freehand.Web/wwwroot/`。
- `--daemon`：桌面壳使用的后台模式——把地址和令牌写入 `~/.freehand/web.json`（Unix 上 0600），没有会话/终端时视为空闲，空闲超时后退出（`FREEHAND_WEB_IDLE_S`，默认 600 秒），并记录构建 id 以替换旧构建的服务。
- `-h`、`--help`：帮助。

服务启动时打印带一次性令牌的地址：

```text
Freehand web is running: http://127.0.0.1:<port>/?token=<token>
Press Ctrl+C to stop.
```

在浏览器打开该地址。`Ctrl+C` 或 `POST /api/shutdown`（Bearer 令牌；有任务运行时返回 409）停止服务；其会话、设置、密钥和文件夹信任位于 `FREEHAND_HOME`（默认 `~/.freehand`），布局与原版一致：`config.json`、`auth.json`（`api_keys`、ChatGPT 账号）、`sessions/<id>/...`、`workspaces/`、`trash/`、`skills/`、`workbench-ui.json`、`web.json`（仅后台模式）。

`freehand-agents web --background` 通过 `WebDaemon.EnsureAsync` 复用同构建的运行中服务或启动一个，并打印其地址（JSON）；`freehand-web --daemon` 是它拉起的服务进程。Electron 桌面壳目前仍以前台方式启动 `freehand-web --port 0 --cwd <文件夹>` 并自行管理该进程。

## 服务访问与安全

- 只监听 `127.0.0.1`；不发送 `Server` 响应头。
- 每个请求校验 `Host`（`127.0.0.1:<端口>` 或 `localhost:<端口>`），存在时也校验 `Origin`；外部 `Origin`/`Host` 返回 403。
- 写操作必须为 `POST`、`Content-Type: application/json` 且带 `Authorization: Bearer <token>`。
- 页面 `GET` 的 `?token=` 错误返回 403；没有令牌时只返回登录页（`index.html` 由 `auth.js` 校验令牌）。
- 图片、PDF、文件、事件流与 `bootstrap.js` 使用短期票据（`GET /api/ticket?scope=…`，默认 1800 秒；作用域为 `/api/workbench/bootstrap.js` 或 `/api/sessions/<id>/`，其中仅含 `images`、`queued-images`、`file`、`pdf`、`events`）。
- 请求体最大 64 MB；响应头含 `Cache-Control: no-store`、`X-Content-Type-Options: nosniff`、`Referrer-Policy: no-referrer`；页面 CSP 为 `default-src 'self'; img-src 'self' data: blob: https://www.google.com https://*.gstatic.com; frame-src 'self' blob: http://localhost:* http://127.0.0.1:*; frame-ancestors 'none'`。
- 作为附件/PDF/图片返回的文件额外带 `Content-Security-Policy: sandbox`（PDF 为 `sandbox; frame-ancestors 'self'`）。
- 返回 `/` 时把页面主题（`web_theme`）写入 `<html … data-theme="…">`。

威胁模型见 [security.md](security.md)。

## 页面与服务能力

页面与原版前端一致：侧边栏（New conversation、快速切换 `Cmd/Ctrl-K`、带运行中/待查看两个徽标与手动「标为未读」的 Activity、Pinned、Conversations、Projects、会话与内容搜索、归档）、带工作区概览与侧边栏的会话标题栏、经 SSE 流式输出的对话流（打开快照携带 `said`+`seq`，页面加载与事件流之间不漏字不重字，官方 #856）、折叠的模型“工作”步骤（bash 步骤及其说明）、输入区（Enter 发送/引导，`Cmd/Ctrl-Enter` 排队，Shift+Enter 换行）、队列与撤回消息、附件（最多 8 张 PNG/JPEG/GIF/WebP 图片，输入 20 MB，发送预算 4 MB，客户端优化）、本地文件链接、按连接逐个浏览且各自保存收藏的模型选择器、设置（General、Appearance、Shortcuts、Models、Context、MCP、Skills、Usage、Workspaces、Trash、Advanced、About/Service health）、工作台面板（Files、Changes、Git、Terminal、Preview）、文本/代码/Markdown/图片/PDF 查看器、指向人工输入本地站点的 iframe Preview 标签（CSP 允许 `frame-src http://localhost:* http://127.0.0.1:*`；与 `Freehand.Preview` 是两回事）、对话导出、回收站、“No project”工作区（`~/.freehand/workspaces/<id>`）、项目脚本、技能、Git 面板操作（stage/unstage/discard、commit、commit-push、带 `expect` 校验的 push、pull、fetch、分支、worktree、stash、remote、PR、merge-back）、CSV 预览（最大 2 MB、1000×100）、搜索、`@` 文件、`/init`、`/review`、用户命令与技能。

API（所有路由均需令牌；摘要）：

| 方法 | 路由 | 用途 |
|---|---|---|
| GET | `/api/ping` | `build`、`version`、`busy`、`pid` |
| GET | `/api/state` | 概览：项目、会话、置顶、新会话设置、主题 |
| GET | `/api/models`、`/api/settings`、`/api/commands`、`/api/archived`、`/api/search`、`/api/files` | 列表、设置、命令、归档、搜索、文件 |
| GET | `/api/sessions/{id}` | 状态、完整历史、资源票据；`?history=recent` / `?history=sent&before=` 按页取（见下文） |
| GET | `/api/sessions/{id}/events` | SSE 流（`hello`、按 `Last-Event-ID`/`after` 补发遗漏事件、心跳） |
| GET | `/api/sessions/{id}/context`、`/changes`、`/rewind-preview`、`/export`、`/models`、`/file-info`、`/file-preview`、`/download`、`/file`、`/pdf`、`/images/{name}`、`/queued-images/{name}` | 上下文、差异/快照、导出、文件、PDF、图片 |
| POST | `/api/sessions`、`/api/sessions/{id}/{message,shell,config,title,flag,branch,delete,interrupt,unqueue,suggestion,file-action}` | 创建会话、回合/排队、Shell 命令、设置、分支、建议等 |
| GET/POST | `/api/settings`、`/api/trust`、`/api/projects`、`/api/login`、`/api/provider`、`/api/logout`、`/api/mcp`、`/api/shutdown` | 设置、信任、项目、登录、Provider、登出、MCP 服务器、停止 |
| GET | `/api/workbench/{state,health,trash,workspaces,usage,tasks,limits,model-metadata,advanced,skills,connections,git-summary,scripts,files,git,git-commit,git-diff,terminals,csv}` | 读取工作台数据 |
| POST | `/api/workbench/{connection-models,connection,state,restore,cleanup,purge,endpoint-key,advanced,skill,repair-config,scripts,terminal,open-folder,editor,save-as,promote,git,limits-install}` | 工作台操作 |
| GET/POST | `/api/model-icons/<slug>.svg`、`/api/model-icons` | 来自 `Freehand.Catalog` 的模型图标 |
| GET | `/api/mcp/{name}/tools` | 已配置 MCP 服务器的工具列表（发现） |

### 会话历史分页

打开长对话时不再一次发送整个历史（对应官方 #780）。服务器为每个会话保存一份 `HistoryIndex`（`src/Freehand.Web/HistoryIndex.cs`），
记录 `log/journal.jsonl` 的轮次边界、少量已解析的尾部和文件状态。日志追加时只解析新写的部分，不重读旧前缀；被重写或替换的日志
从头重建索引；最后一行还在写入时不缓存那个边界。

- `GET /api/sessions/{id}?history=recent` → `{state, history, previews, older, asset_ticket, asset_ticket_expires_in}`。
  `history` 是最近的一页：最多 32 轮、420 行日志或 512 KB，结尾是文件末尾，开头是一条可见的提问，因此排队消息和它的工作在一起
  （单独一轮超限时整轮发送）。`previews` 是这一页之前每一轮的 `[{text, at}]`；`older` 是这一页第一轮的游标 `"<轮次>:<偏移>"`，
  整个对话都在时为 `null`。
- `GET /api/sessions/{id}?history=recent&before=<older>` → 只返回这一页 `{history, previews: [], older}`：更早的一段。
  页面把它连同"加载更早的消息"按钮插到已显示内容之上，保持阅读位置；时间线轨道和页内查找会按需取完所需的页。
- `GET /api/sessions/{id}?history=sent&before=<older>` → `{sent, older}`：这一段中此人发送的消息（包括排队中的），
  供输入框 ↑ 回忆。`history=sent` 不带游标返回 `400`。
- 游标与索引不一致——对话被回退，或日志被重写——返回 `409`、code 为 `history_changed`（"Conversation changed. Reopen it to
  see earlier messages."）；游标格式不对返回 `400`（"Invalid history cursor."）。不带 `history` 参数时该路由仍返回完整历史。

## 功能与限制

- **集成终端**：`POST /api/workbench/terminal` 的 `action: "start"` 为会话文件夹打开 ConPTY（Windows）或 `pty`（Unix）Shell（可选启动命令，每个进程最多 12 个终端；支持输入、调整大小、关闭）；`GET /api/workbench/terminals` 列出它们。钩子和 `bash` 工具仍执行各自命令；终端是交互式会话 Shell。
- **文件快照**：按回合的快照位于 `Freehand.Workbench.Snapshots`；`changes` 与 `rewind-preview` 展示待恢复/回滚变更，`restore`/`undo`/`rewind` 操作恢复文件。分支（`branch`）在存在快照时复制快照文件。快照不覆盖 `.gitignore` 文件、超过 1 MB 的文件、依赖/缓存以及工作目录之外的内容（见 [security.md](security.md)）。
- **下一问题建议**：仅当会话设置 `next_question` 为 `true` 时 `/api/sessions/{id}/suggestion` 才运行，否则返回 `status: "disabled"`。新会话默认 `next_question: false`。
- **登录与 Provider**：`/api/login` 支持 `chatgpt`、`copilot`（先同意明文存储，再走设备码；`POST` 带 `allow_plaintext: true` 表示确认同意）、`google`/`vertex`/`vertex-claude`（回环 OAuth、ADC 文件）以及 API 密钥；`logout` 对 `copilot` 删除 runtime 登录。`WebHub.ResolveChatClient` 为 `anthropic` 创建 Anthropic 客户端，为 `copilot` 创建 Copilot 客户端，为 `auth: google` 创建 Google Vertex 客户端（Gemini Chat Completions / Claude Messages，使用 ADC 令牌），为 `openai-responses` 创建 Responses，其余为 Chat Completions。连接预设包含 `copilot`、`vertex`、`vertex-claude` 及 `places`/`address`/`signin`；Vertex 不做模型发现（手动输入模型 ID），Copilot 从官方 runtime 获取模型列表。
- **套餐限额**：`GET /api/workbench/limits` 读取 ChatGPT 套餐用量（Codex app-server RPC，带缓存）；`limits-install` 通过 npm 安装 Codex CLI。
- **MCP**：设置中的服务器配置与 `/api/mcp` 可用，`GET /api/mcp/{name}/tools` 返回工具列表。
- **高级设置**：`request_extra`、`service_tier`、`max_output_tokens`、`compaction`、重试键、`stream_idle_timeout_ms`、`unbounded_connection_retries`、`image_max_bytes`、`model_options`、`shell_environment_policy`（按内核的规则校验）与 `sandbox` 保存在 `~/.freehand/config.json`；新会话把按会话生效的键复制进自己的 `config.json`，由核心应用（`shell_environment_policy` 与 `sandbox` 从主目录配置读取）。聊天进行中可实时修改 `model`、`reasoning_effort`、`progress_updates`、`next_question`。
- **界面状态**：`POST /api/workbench/state` 写入 `<FREEHAND_HOME>/workbench-ui.json`（不是原版的 SQLite `workbench.sqlite3`）；`client`/`seq` 会校验，但不做修订排序（后写覆盖）。
- **页面预览**：Preview 标签是人工输入本地 URL 的 iframe；`Freehand.Preview` 的回环预览由 Web API 提供（符合条件文件的 `preview_url`）。

## 验证

```powershell
node scripts/check-web.mjs          # wwwroot 静态检查与所有页面 .js 的 node --check
dotnet test Freehand.slnx           # 全部测试，包括 WebServerTests
```

`WebServerTests` 在 `127.0.0.1` 的随机端口上启动真实服务，使用假 `IChatClient` 与临时 `FREEHAND_HOME`：静态文件与令牌、票据、`ping`、信任与会话 SSE、队列/中断、工作台（文件、Git、脚本、技能、状态）、图片/文件/PDF、设置/模型/回收站。`SessionHistoryTests` 对照整份日志检查历史分页（排队消息、图片、回退、`400`/`409`、索引增量扩展、超大一轮和写了一半的最后一行），
即原版 `tests/test_session_history.py` 的场景。原版的浏览器端到端测试（Chrome）未迁入本仓库；`desktop/` 通过 `/api/ping`、`/api/shutdown`、`/api/workbench/state` 检查同一协议。
