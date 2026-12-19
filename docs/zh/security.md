# Freehand.NET 安全模型

[English](security.md) | 中文

Freehand 是以你的权限运行的本地工具。它默认没有沙箱，也没有确认提示：边界由你划定，模型在边界内做决定。这与原版（FreeHand 的 `docs/security.md`）一致；下文说明移植做了什么，以及与原版仍有哪些差异。

- **命令以你的身份运行。** 模型的任何命令都能读取或修改可访问的文件、访问网络、使用你的凭据（SSH 密钥、git、云 CLI）。没有人预先询问——无论终端、浏览器、桌面壳、无头运行还是 ACP。`~/.freehand/config.json` 的 `pre_bash` 钩子最先看到命令并可阻止它（非零退出码）：它接入核心 `AgentOptions.PreBashHook`，在 `-p`、TUI 与 Web 中于命令执行前触发；命令不会启动，模型会收到原因（`bash: blocked by hook: …`）。用户钩子是独立机制：AGENT-HOOKS 观察模式（`Freehand:Hooks:Enforce=false`）不会禁用它们，只有 `--no-hooks` / `Freehand:Hooks:Enabled=false` 会。
- **不受信任的代码放进容器或虚拟机。** 隔离依靠在容器中运行 Freehand，只带项目而不带其余主目录。
- **可选的写沙箱（`sandbox: true` / `--sandbox`）。** 需要显式开启，移植自 Neo 的 `bash.rs`：只限制*写入*（读取、网络与你的凭据不受影响）。模型命令可写工作目录、会话目录及其 `tmp` 子目录（`TMPDIR`/`TEMP`/`TMP` 指向它），工作目录是 `git worktree` 时再加上链接的 Git 目录；其余路径只读。Linux 通过 `bwrap` 运行命令（`--ro-bind / /`、`--dev`、`--proc`、`--tmpfs /tmp`，每个可写根目录一个 `--bind`），macOS 通过 `sandbox-exec` 与生成的 profile；Windows 没有受支持的机制。PATH 上没有 `bwrap`，或在 Windows 上开启沙箱，会在*执行任何命令之前*报错——Freehand 绝不悄悄无沙箱运行。这是相对原版 FreeHand 有意新增的能力。超时、取消与 Windows job object 的行为不变。见 [config.md](config.md)。
- **仓库内容是未受信任的输入。** 首次在文件夹中运行 `freehand` 时会询问是否信任；Web 在新文件夹中创建会话时返回 `409 needs_trust` 并等待 `POST /api/trust`。`AGENTS.md` / `CLAUDE.md`、项目技能和项目 `MEMORY.md` 只会在受信任的文件夹中接入（`~/.freehand/config.json` 的 `projects` 键）。ACP 会话永不自动信任文件夹。模型仍会读取它要求的任何内容，恶意文件/页面可以操纵它（提示注入）；没有沙箱时，被操纵的模型能做到命令能做的一切。
- **打开文件夹不会从其中启动任何东西。** 读取文件、Git 面板和快照使用无钩子、无外部 diff 的 Git：`-c core.fsmonitor=false`，读取时另有 `--no-optional-locks` 与指向空设备的 `core.hooksPath`、`core.quotePath=false`；环境中的 `GIT_*` 变量被移除，`GIT_TERMINAL_PROMPT=0`、`GIT_LITERAL_PATHSPECS=1`、`credential.interactive=false`。只有经人确认的操作（commit、push、pull、merge）才会运行钩子与签名。
- **Push 只发往已确认的位置。** Git 面板与 `/push` 在确认前显示远程分支；Web 传递 `expect`（“remote/branch”），配置变化时不推送；refspec 不允许远程扩大推送范围。
- **快照与清理不越出自己的目录。** `Snapshots`（`Freehand.Workbench`，供 Host 的 `/undo`、`/rewind` 以及 Web 的 `changes`/`rewind` API 使用）在 `~/.freehand/snapshots/`（或会话内的 `snapshots.git`）维护私有 git 仓库，不写项目索引与分支，不读写目录外的链接，跳过 `.gitignore` 文件、超过 1 MB 的文件与服务目录（`node_modules`、`.venv`、缓存）；工作目录为主目录或盘符根目录时禁用回滚。
- **环境默认被过滤，可用策略调整。** 模型命令和用户钩子（`~/.freehand/config.json` 中的 `pre_bash` 等钩子）拿到的是进程环境去掉名字含 `KEY`、`SECRET`、`TOKEN`、`PASSWORD`、`CREDENTIAL`（不区分大小写）的变量：API 密钥不会因偶然进入模型的 shell，而 `PATH`、`HOME`、`TEMP`/`TMPDIR`、`SystemRoot`、`COMSPEC`、`PATHEXT` 等其余变量照常保留。`shell_environment_policy`（`inherit`/`ignore_default_excludes`/`exclude`/`include_only`/`allow`/`set`，核心从会话 `config.json` 或主目录 `config.json` 读取，读取文件时即校验——非法值直接报错，不会悄悄放行）可以改变这一点：`allow` 按确切名字有意放行变量，`ignore_default_excludes: true` 退回原版的完整继承。`FREEHAND_SESSION` 始终加入命令环境；钩子使用它所配置的同一个主目录 `config.json` 中的策略。这是有意偏离原版 FreeHand（原版不设置时继承全部）。策略是过滤器而非沙箱——命令仍可读取进程可读的任何文件（例如文件里的密钥，或被放行变量的值出现在日志里）。MCP 服务器由你配置，沿用它自己的环境规则（见上文）。见 [parity-report.md](parity-report.md) 与 [config.md](config.md)。
- **`/undo` 是便利功能而非备份**（Web/`/undo`/`/rewind` 同样受上述快照规则限制）：不覆盖 `.gitignore` 文件、超过 1 MB 的文件、依赖与缓存、工作目录之外的内容以及网络变更。
- **Copilot 与 Google Cloud 登录。** GitHub Copilot 不把令牌复制到 `auth.json`：官方 Copilot CLI 以 `COPILOT_DISABLE_KEYTAR=1` 与 `COPILOT_HOME=<FREEHAND_HOME>/copilot-sdk` 运行，登录（在明确同意后）存放在该目录文件中；`copilot-status.json` 只保存登录名与标志。桥接层会从子进程环境移除 `COPILOT_PROVIDER*`、`GITHUB_COPILOT_API_TOKEN`、`COPILOT_API_URL`，也不打印 runtime stderr 或服务错误文本。Google Cloud 使用 gcloud ADC 文件或 `GOOGLE_APPLICATION_CREDENTIALS`（服务账号/`authorized_user`）；内置带 PKCE 的 OAuth loopback 把 `authorized_user` 写入 gcloud 文件，Unix 权限为 0600（Windows 使用配置文件 ACL），访问令牌只在内存中，刷新使用 refresh token/JWT/GCE 元数据。API 密钥和这些登录不会进入日志或模型轨迹。
- **本地文件。** `~/.freehand/sessions/` 中的会话是明文文本，包含模型看到的一切（包括命令输出中的机密）。Unix 上会话目录与 `~/.freehand/logs` 以 0700 创建（`Agent`、Host `Program.cs`）；Unix 上 `AuthStore`/Web `SecureHome` 会把 Freehand 主目录保持为 0700，`auth.json` 与 `web.json` 以 0600 写入；`config.json` 等其他文件沿用进程 umask。Unix 上的临时 Shell 脚本为 0600 且命令后删除；保存的技能脚本为 0700。对话 Provider 响应可能返回 `401`；错误文本不会包含密钥材料（`ProviderTests` 验证）。
- **浏览器界面仅限本机。** `freehand-web` 只监听 `127.0.0.1`，校验 `Host`/`Origin`，要求 Bearer 令牌（或图片/PDF/文件/SSE/`bootstrap.js` 的短期票据），下发 CSP 与 `nosniff`/`no-referrer`。知道带令牌地址的人只要服务在运行就能以你的身份运行命令。普通模式下令牌只打印到 stdout；`--daemon` 模式下地址与令牌写入 `~/.freehand/web.json`（0600），守护日志文件也为 0600。
- **桌面壳** —— 启用 `contextIsolation`、`sandbox`、无 `nodeIntegration` 的 Electron 窗口；页面不能离开服务 origin，外部链接在系统浏览器打开；IPC 处理程序检查请求来自期望 origin 的页面窗口。`<userData>/draft-recovery.json` 中的草稿恢复副本以 0600 写入且不超过 96 MB。未配置更新源时 `Check for Updates…` 不下载任何内容。
- **MCP 服务器由你掌控。** 它们来自 `appsettings.json`/`~/.freehand/mcp.json` 或项目的 `.mcp.json`/`mcp.json`（项目服务器须在展示命令、env 与请求头后确认；`-p` 或重定向 stdin 时跳过不受信任的项目服务器；`--trust-project-mcp` 只对当次运行有效；项目服务器会移除 `PATH`、`NODE_OPTIONS`、`LD_*`、`DYLD_*`、`DOTNET_STARTUP_HOOKS` 等加载代码的变量，无目录的程序只在 `PATH` 中查找）。调用 MCP 工具以你的权限运行。ACP 中的客户端服务器只存在于会话中，机密不写入磁盘。
- **ACP 客户端是受信任的本地应用。** `Freehand.Acp` 接受启动它的客户端给出的命令与 MCP 服务器，不增加沙箱，不使用 ACP 权限请求，也不代理客户端的文件/终端能力。
- **无遥测。** 除已配置的模型服务、添加的 MCP 服务器、已配置的登录 Provider 以及官方 Copilot runtime 下载（按发布 `SHA256SUMS.txt` 校验）外，网络请求只有：`wwwroot` 页面为答案中的站点获取 favicon（`https://www.google.com/s2/favicons`，带 `no-referrer`；私有地址与大型代码托管站点会跳过；模型图标内置）；desktop 更新检查仅在配置了更新源时（`freehandUpdateApi`/`FREEHAND_UPDATE_API`）。`Freehand.Catalog` 与模型元数据均在本地读取（`models.json`、内置 JSON）；目录同步不访问网络。
- **分类器拒绝会停止回合。** `ContentFilter` → 状态 `stopped_refusal`；回答不会保存也不会执行，且不会改换模型重试。
- **日志中的机密。** `Journal.cs` 会遮蔽 API 密钥和类似密钥的值；`ChatProviderSettings.ToString()` 与错误消息不打印密钥（`ProviderTests` 验证 401 响应不含密钥片段）。

## 在共享计算机上使用前的检查

在 Unix 上 Freehand 自行把 `~/.freehand` 设为 0700、把 `auth.json`/`web.json` 设为 0600（见上文）；Windows 上这些文件使用用户配置文件 ACL。通过环境变量传入的密钥默认不会进入模型命令，除非用 `shell_environment_policy` 的 `allow` 放行其名字。与他人共用同一账号前，请检查 `~/.freehand/config.json` 的钩子（`pre_bash`）与受信任的 `projects`。
