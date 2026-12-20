# Freehand 桌面版（Electron）

[English](README.md) | **中文**

围绕本地 `freehand-web`（`src/Freehand.Web` 的浏览器界面服务）的窗口。桌面壳不包含 Agent 逻辑：它查找 `freehand-web` 可执行文件，在 `127.0.0.1` 的空闲端口上启动它，等待带一次性令牌的页面地址，并在 Electron 窗口中打开。会话、设置和密钥与终端、浏览器共用——位于 `~/.freehand`（`FREEHAND_HOME`）。

```
desktop app (Electron)  ──启动──▶  freehand-web --port 0 --cwd <文件夹>  ──▶  http://127.0.0.1:<端口>/?token=…
        │                                       │
        └──────── 显示页面 ◀───────────────────┘   src/Freehand.Web/wwwroot/（与浏览器相同的页面）
```

## 与原版的差异

- **服务端是 C# `freehand-web`。** 原版桌面壳调用 `freehand web --background`，并通过 `~/.freehand/web.json` 查找后台服务；C# 服务现在也有后台模式（`freehand-web --daemon`、`web.json`、空闲退出、`freehand-agents web --background`），但桌面壳目前仍在**前台**启动 `freehand-web --port 0 --cwd <文件夹>`，读取输出行 `Freehand web is running: http://127.0.0.1:<端口>/?token=…`，并自行管理进程：应用退出时通过 `POST /api/shutdown`（失败则强制）停止服务。窗口关闭时正在运行的回合随服务一起结束；会话与草稿留在磁盘上。
- **无 Python、无 PyInstaller。** 原版的 `scripts/bundle-cli.sh` 构建冻结的 PyInstaller CLI 并放入 `Resources/freehand/`。这里 `npm run publish:web`（`scripts/publish-web.js`）调用 `dotnet publish ../src/Freehand.Web -c Release -r <rid> --self-contained true -o runtime/freehand-web`；electron-builder 把该目录放进 `Resources/freehand-web/`。构建需要 .NET 11 SDK 与目标平台的 runtime 包；本环境未执行该构建。
- **更新检查可配置且优雅降级。** `package.json` 中的 `freehandUpdateApi`（GitHub API 基址，如 `https://api.github.com/repos/<owner>/<repo>/releases`）与 `freehandUpdateReleases`（发布页面基址，如 `https://github.com/<owner>/<repo>/releases`）默认为空，也可用 `FREEHAND_UPDATE_API` 与 `FREEHAND_UPDATE_RELEASES` 设置。它们为空时，**Help → Check for Updates…**（中文环境下为“帮助 → 检查更新…”）回答此构建没有配置更新（“此构建没有配置更新，请手动安装新版本。”，英文为 “Updates are not configured for this build. Install the new version manually.”），不下载也不安装任何内容。配置了更新源但 `electron-updater` 不可用或下载失败时，会提供手动下载安装包或打开发布页面。渠道（`freehandUpdateChannel`）与 macOS 签名标志（`freehandMacSigned`）与原版一致。发布更新（`scripts/release-updates.js`）需要 `freehandReleaseRepository` 或 `FREEHAND_RELEASE_REPO`；本仓库未配置。
- **窗口与通知** 原样移植：窗口大小与位置保存在 Electron 的 `state.json`，链接在系统浏览器打开，禁止离开服务页面的导航；自有通知卡片（`notice.js`、`notice.html`、`notice-sound.js`）展示后台完成的回合并可打开对应会话；`attention` 在 Dock 上显示圆点或闪烁任务栏按钮。
- **草稿恢复**（`recovery.js`）把未到达服务器的界面更改写入 `<userData>/draft-recovery.json`（0600，最大 96 MB），服务重启后通过 `POST /api/workbench/state` 重放。键为 `freehand.*`、`folded`、`next`、`noside`，与原版及 `Workbench.UiKeys` 一致。
- **开发模式**（`development.js`）：未打包启动时，页面取自本仓库的 `src/Freehand.Web/wwwroot/`，而不是服务端的内置副本；API、登录与事件流仍由服务提供。
- **菜单与快捷键** 相同：File（New Session、Open Folder…、Go Anywhere…、Settings…）、Edit（Find…、Find Next/Previous）、View（Files/Git/Terminal/Inbox/Service Health 面板、Toggle Sidebar、缩放）、Help（Service Health & Recovery、Check for Updates…）。页面通过 `window.freehandDesktop.onCommand` 接收菜单命令。快捷键可通过 IPC `set-shortcuts` 更改（同原版）。
- **桌面壳自己的文字只有中文和英文两份**（`words.js`，每种语言一张表，不引入 i18n 库）：菜单项、恢复与更新对话框、外壳让页面显示的提示、通知卡片。页面加载后跟随页面的语言（用户在页面设置里选的那种）；页面加载之前以及启动时的恢复对话框按系统语言决定——中文环境显示中文，其余显示英文。`npm run check` 会检查两张表的键一致。

## 从源码运行

需要 Node 22.12 或更高、.NET 11 SDK 以及已构建的 `freehand-web`。

```powershell
# 在仓库根目录
dotnet build Freehand.slnx

cd desktop
npm install
npm start          # FREEHAND_WEB_BIN=/path/to/freehand-web npm start —— 指定具体可执行文件
npm run check      # 不需要 Electron 与 node_modules 的静态检查
npm run smoke      # 在隐藏窗口中加载页面，打印一行 JSON 后退出
```

`main.js` 按以下顺序查找 `freehand-web`（Windows 为 `freehand-web.exe`）：

1. `FREEHAND_WEB_BIN`，然后 `FREEHAND_BIN`；
2. 仓库旁的构建输出：`src/Freehand.Web/bin/{Release,Debug}/<tfm>/freehand-web[.exe]`（及其中的 `publish/`），然后 `desktop/runtime/freehand-web/`；
3. 打包应用的 `Resources/freehand-web/`（`process.resourcesPath`）；
4. 恢复对话框曾选择的路径（`state.json` 的 `cli` 字段）；
5. `PATH` 与常见安装位置（`~/.local/bin`、`/opt/homebrew/bin`、`/usr/local/bin`）。

服务未启动时，对话框提供重试、选择文件、打开数据目录、查看构建提示或退出。窗口打开期间 `keepServer` 每分钟检查 `GET /api/ping`（带 Bearer 令牌），连续两次失败后重启服务；`restart-service` 与 Settings → Service Health 按需执行同样操作。若后台 `ensure` 响应出现 `stale` 字段，桌面壳会接受，但当前 `freehand-web` 的 `/api/ping` 并不返回该字段。

`FREEHAND_DESKTOP_SHOT=/路径/窗口.png npm run smoke`（或在 `node scripts/run-electron.js --smoke` 前设置该变量）会额外保存窗口截图。

## 验证

```powershell
npm run check      # 文件、package.json、所有 .js 的 node --check、图标哈希
```

`npm run check` 不需要 Electron 与 `node_modules`。`npm start`、`npm run smoke`、`npm run dist` 需要已安装的 npm 依赖和图形会话；在准备移植的环境中 Electron 未安装，因此窗口、通知、恢复与打包**未验证**——只检查了 `node --check` 语法以及 `updates.js`/`recovery.js` 在 Node 中的逻辑。

## 构建应用与安装程序

```bash
npm run app        # dotnet publish freehand-web + 解包的 Electron 应用（scripts/dev-app.js）
npm run dist       # dotnet publish freehand-web + electron-builder：macOS 的 dmg/zip，Linux 的 AppImage/deb/rpm
```

`npm run app` 是调试构建：在 macOS 上临时签名并禁用 hardened runtime 以便加载 Electron 框架，不能作为已签名发布分发。`npm run dist` 保留 hardened runtime 与公证。macOS 签名与公证需要 Apple Developer ID 凭据；`package.json` 中的 Windows 构建只配置了图标（`build.win.icon`），未配置安装程序和 Windows 更新。

`build/icon.png` 与 `build/icon-mac.png` 来自原版（MIT，`microsoft/FreeHand`），与 `src/Freehand.Web/wwwroot/favicon.svg` 一致；`build/icons.json` 的哈希已按移植路径重算。原版 `render-icons.py`（Python + Pillow/resvg）未移植——更改图标时可用任意方式生成并更新 `icons.json`。

## 文件

| 文件 | 用途 |
|---|---|
| `main.js` | 窗口、启动/重启 `freehand-web`、菜单、IPC、通知、更新 |
| `preload.js` | `window.freehandDesktop` 桥（文件夹、保存、通知、菜单命令、缩略图） |
| `recovery.js` | 服务不可用期间对草稿与界面设置的预写副本 |
| `updates.js` | 发布查找、更新安装、手动下载；未配置更新源时不做任何操作 |
| `words.js` | 外壳自己的中英两份文字（菜单、对话框、更新提示、通知卡片）；哪种语言算中文只在这里判断 |
| `notice.js`、`notice.html`、`notice-preload.js`、`notice-sound.js` | 自有通知卡片（回合完成） |
| `development.js` | 开发模式改用 `src/Freehand.Web/wwwroot/` 的页面文件 |
| `scripts/check.js` | 不依赖 Electron 的静态检查 |
| `scripts/run-electron.js` | 从 Node 启动 Electron，`--smoke` 设置 `FREEHAND_DESKTOP_SMOKE=1` |
| `scripts/publish-web.js` | `dotnet publish` 自包含 `freehand-web` 到 `runtime/freehand-web/` |
| `scripts/dev-app.js` | 调试版 electron-builder 构建（`freehandDevelopment=true`） |
| `scripts/release-updates.js` | 合并并发布发布产物（仓库未配置） |
| `build/` | 图标、`entitlements.mac.plist`、`icons.json` 哈希 |
