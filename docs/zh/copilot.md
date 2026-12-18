# Freehand.NET 中的 GitHub Copilot

[English](copilot.md) | 中文

Freehand.NET 通过**官方 Copilot CLI**（runtime `@github/copilot`，SDK 协议 v4）在 stdio 上使用 JSON-RPC 2.0 接入 GitHub Copilot 订阅。不使用第三方 IDE OAuth 客户端、外部令牌或未文档化的推理端点。桥接层是原版 `runtime/copilot.py` 与 `copilot_bridge.py` 的移植，以 C# 编写，不需要 Python。

## Runtime 的来源

CLI 版本固定为 `1.0.119`（与 `microsoft-copilot-sdk==2.0.6` 一致）。可执行文件按以下顺序查找：

1. `COPILOT_CLI_PATH` —— `copilot`/`copilot.exe` 的路径（为空或不存在时报错）；
2. 缓存 `copilot-sdk/cli/<版本>/prebuilds/<平台>/copilot[.exe]`（Windows 为 `%LOCALAPPDATA%`，Linux 为 `$XDG_CACHE_HOME` 或 `~/.cache`，macOS 为 `~/Library/Caches`——保留 Python SDK 布局）；
3. `PATH` 中的 `copilot`/`copilot.exe`；
4. 下载官方 `github/copilot-cli` 发布包（平台资源 + `SHA256SUMS.txt`，校验 SHA-256）并解压到缓存。可用 `COPILOT_SKIP_CLI_DOWNLOAD=1/true/yes` 关闭；下载基址可用 `COPILOT_CLI_DOWNLOAD_BASE_URL`（或 `FREEHAND_COPILOT_DOWNLOAD_BASE_URL`）覆盖。

进程以 `copilot --headless --no-auto-update --stdio` 启动，环境为 `COPILOT_HOME=<FREEHAND_HOME>/copilot-sdk`、`COPILOT_DISABLE_KEYTAR=1`；子进程环境中移除 `COPILOT_PROVIDER*`、`GITHUB_COPILOT_API_TOKEN` 与 `COPILOT_API_URL`，避免连接悄悄变为 BYOK/代理。

## 登录与存储

- 登录由官方 runtime 完成（GitHub 设备流程）。Freehand 显示 `https://github.com/login/device` 和一次性代码；在终端中 `freehand-agents login copilot` 会先询问是否同意把登录保存在文件中（或需要 `--allow-plaintext`）；Web 中为 `POST /api/login` 且 `allow_plaintext: true`（需先同意明文存储）。
- 系统钥匙串被禁用，因此登录保存在 `<FREEHAND_HOME>/copilot-sdk` 下的文件中。拒绝则不保存任何内容；环境令牌 `COPILOT_GITHUB_TOKEN`、`GH_TOKEN`、`GITHUB_TOKEN` 可在没有保存登录时使用（官方 runtime 优先）。
- `copilot-status.json` 只保存 `authenticated` 与 `login` 供界面使用。凭据不会进入 `auth.json`、日志或请求轨迹。状态文件变化会重启 runtime 进程。
- `freehand-agents logout copilot` / `POST /api/logout` 删除 runtime 管理的登录；撤销 GitHub 授权需在 **Settings → Applications → Authorized OAuth Apps** 手动操作。
- 支持的命令：`status`、`login`、`logout`、`models`、`call`：

```bash
freehand-agents login copilot --allow-plaintext [--no-browser] [--default]
freehand-agents models --provider copilot
freehand-agents status
freehand-agents logout copilot
```

独立 `freehand` CLI 不引用 `Freehand.Auth`；`freehand login copilot` 会提示不可用。请使用 `freehand-agents`、Host TUI 或 Web UI。

## 每次调用的过程

1. 创建一个空 SDK 会话，系统提示为 Freehand 提示（`mode: replace`），并声明工具（`defer: never`、`hasHandler: false`、`overridesBuiltInTool: true`、`availableTools: ["custom:<name>"]`）。
2. 关闭配置/指令发现、仓库与宿主钩子、记忆、技能、无限会话、跨会话存储和自动续跑；`maxToolTurns: 1`，开启流式事件。
3. Freehand 历史（user/assistant/tool 消息、工具调用与结果、内联图片 data URL）通过 `session.history.importConversation` 导入；SDK 内不执行工具。
4. 通过 `session.sendMessages` 发送空消息列表请求一个模型回合。文本、推理、用量与工具调用返回 Freehand；临时会话被中断并删除。
5. 若组织/设备设置了受管设置或策略不允许，连接会被拒绝（`403`）而不会绕过。服务错误文本不会越过桥接层——只返回固定说明。

推理（`reasoning_effort`）只传给 Copilot 报告 `capabilities.supports.reasoningEffort` 的模型。上下文窗口与导入上下文大小取自 `usage_info`/元数据归属并由核心用于计数器和压缩；不写入 `config.json`，下次运行重新测量。

## 限制

- 自定义 `api_base`、网关、替代 `auth`、`request_extra` 与 `max_output_tokens` 会被拒绝：Copilot 只使用官方 runtime 登录。
- 图片只支持内联 `data:` URL；不接受远程 URL 与路径。
- 首次启动需要网络下载 runtime（除非已安装或设置了 `COPILOT_CLI_PATH`）。
- Copilot 订阅配额、AI Credits 与策略生效；Freehand 的本地费用估算不是 Copilot 账单。
