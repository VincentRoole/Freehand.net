// Freehand.NET 桌面应用：围绕本地 `freehand-web` 的窗口。
//
// 外壳不包含任何代理逻辑。它只负责启动 freehand-web 可执行文件（浏览器界面的服务器
// Freehand.Web）并显示其页面。在原版中，服务器通过 `freehand web --background` 在后台运行并能
// 在应用关闭后继续存在；freehand-web 没有这种模式，因此进程由应用自身管理：
// 服务器随窗口一起结束，重启和恢复由这个外壳完成。
// 会话、设置和密钥与终端相同，位于 ~/.freehand。
const { app, BrowserWindow, Menu, dialog, ipcMain, shell, nativeImage, nativeTheme, screen } = require("electron");
const { spawn } = require("node:child_process");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");

const ICON = path.join(__dirname, "build", "icon.png");
// macOS 会按原样绘制图标，因此 Dock 中的图标需要留白边距，与其他 Mac 图标一致
const DOCK_ICON = path.join(__dirname, "build", "icon-mac.png");
const DEVELOPMENT = !app.isPackaged || Boolean(require("./package.json").freehandDevelopment);
const SMOKE = process.env.FREEHAND_DESKTOP_SMOKE === "1";   // 加载页面、打印报告、退出：构建检查
const recovery = require("./recovery");
const { createNotices } = require("./notice");
const WEB_EXE = process.platform === "win32" ? "freehand-web.exe" : "freehand-web";
const BUILD_HINT = "Соберите сервер из исходников: dotnet build Freehand.slnx (или dotnet publish src/Freehand.Web); "
  + "путь к freehand-web можно задать переменной FREEHAND_WEB_BIN.";
let win = null;
let unseenTurns = 0;
let serviceBin = null, restarting = null, serviceStale = false, serviceProcess = null, quitting = false;
let address = null;                                   // 页面地址及令牌
let allowedOrigin = null;                             // 每次服务器在新端口启动时都会更新

// 可执行文件是否存在（Windows 上不检查 X_OK，有读取权限即可）。
function existingExecutable(file) {
  if (!file) return null;
  try { fs.accessSync(file, fs.constants.X_OK); return file; } catch { return null; }
}

// 从快捷方式启动的应用不会继承外壳的 PATH，因此除了 PATH 之外还会查找常见的安装
// 位置以及仓库旁的构建产物。FREEHAND_WEB_BIN（或 FREEHAND_BIN）可显式指定命令。
function findWebServer() {
  if (process.env.FREEHAND_WEB_BIN) return process.env.FREEHAND_WEB_BIN;
  if (process.env.FREEHAND_BIN) return process.env.FREEHAND_BIN;
  const repo = path.join(__dirname, "..");
  const candidates = [];
  if (!app.isPackaged) {
    const bin = path.join(repo, "src", "Freehand.Web", "bin");
    for (const config of ["Release", "Debug"]) {
      const dir = path.join(bin, config);
      try {
        for (const tfm of fs.readdirSync(dir)) {
          candidates.push(path.join(dir, tfm, WEB_EXE));
          candidates.push(path.join(dir, tfm, "publish", WEB_EXE));
        }
      } catch { /* 这个配置还不存在 */ }
    }
    candidates.push(path.join(__dirname, "runtime", "freehand-web", WEB_EXE));
  }
  candidates.push(path.join(process.resourcesPath || __dirname, "freehand-web", WEB_EXE));
  const chosen = readState().cli;
  if (chosen) candidates.push(chosen);
  for (const candidate of candidates) {
    if (existingExecutable(candidate)) return candidate;
  }
  const dirs = [...(process.env.PATH || "").split(path.delimiter), path.join(os.homedir(), ".local", "bin"),
                "/opt/homebrew/bin", "/usr/local/bin"].filter(Boolean);
  for (const dir of dirs) {
    const found = existingExecutable(path.join(dir, WEB_EXE));
    if (found) return found;
  }
  return null;
}

const statePath = () => path.join(app.getPath("userData"), "state.json");

// 应用在多次运行之间记住的内容：最近一次工作的文件夹、窗口位置和快捷键。
function readState() {
  try {
    const state = JSON.parse(fs.readFileSync(statePath(), "utf8"));
    return state && typeof state === "object" ? state : {};
  } catch {
    return {};                                        // первый запуск
  }
}

function remember(changes) {
  try {
    fs.mkdirSync(path.dirname(statePath()), { recursive: true });
    fs.writeFileSync(statePath(), JSON.stringify({ ...readState(), ...changes }) + "\n");
  } catch {
    // 因此不应停止
  }
}

const isFolder = (folder) => {
  try {
    return typeof folder === "string" && fs.statSync(folder).isDirectory();
  } catch {
    return false;
  }
};
const selectedFolder = () => {
  const { folder } = readState();
  return isFolder(folder) ? folder : null;
};
const lastFolder = () => selectedFolder() || os.homedir();
const rememberFolder = (folder) => { if (folder === null || isFolder(folder)) remember({ folder }); };

// 启动 freehand-web 并等待包含页面地址的行。服务器在前台运行，直到被
// 停止；旧格式的响应（`{"url", "stale"}` 作为未来后台模式输出的首行）同样被接受。
function startServer(bin) {
  return new Promise((resolve, reject) => {
    let out = "", err = "", settled = false, timer = null;
    const run = spawn(bin, ["--port", "0", "--cwd", lastFolder()],
      { cwd: lastFolder(), stdio: ["ignore", "pipe", "pipe"], windowsHide: true });
    const fail = (error) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      try { run.kill(); } catch { /* 已经退出 */ }
      reject(error);
    };
    timer = setTimeout(() => fail(new Error("Локальный сервис не запустился за 45 секунд.")), 45000);
    run.on("error", (error) => fail(error));
    run.stdout.on("data", (chunk) => {
      out += chunk;
      if (settled) return;
      let found = null, stale = false;
      for (const rawLine of out.split(/\r?\n/)) {
        const line = rawLine.trim();
        if (!line) continue;
        if (line.startsWith("{")) {
          try {
            const reply = JSON.parse(line);
            if (reply && typeof reply.url === "string") { found = reply.url; stale = reply.stale === true; break; }
          } catch { /* 该行尚未写完，或者不是 JSON */ }
        }
        const match = /freehand web is running:\s*(http\S+)/i.exec(line);
        if (match) { found = match[1]; break; }
      }
      if (!found) return;
      try {
        const url = new URL(found);
        if (url.protocol !== "http:" || url.hostname !== "127.0.0.1" || !url.searchParams.get("token"))
          throw new Error("Сервер вернул неверный локальный адрес.");
        settled = true;
        clearTimeout(timer);
        serviceProcess = run;
        resolve({ url: url.href, stale });
      } catch (error) {
        fail(error instanceof Error ? error : new Error(String(error)));
      }
    });
    run.stderr.on("data", (chunk) => { err = (err + chunk).slice(-4000); });
    run.on("exit", (code) => {
      if (serviceProcess === run) serviceProcess = null;
      if (!settled) fail(new Error(err.trim() || `freehand-web завершился с кодом ${code}`));
    });
  });
}

// 等待服务器进程结束；如果它在 timeoutMs 内没有自行关闭，则强制终止。
function endServer(child, timeoutMs = 3000) {
  return new Promise((resolve) => {
    if (!child || child.exitCode !== null || child.signalCode !== null) return resolve();
    const timer = setTimeout(() => {
      try { child.kill(); } catch { /* 已经退出 */ }
      resolve();
    }, timeoutMs);
    child.once("exit", () => { clearTimeout(timer); resolve(); });
  });
}

// 通过 /api/shutdown 停止服务器（有任务运行时的 409 拒绝会向上抛出），并等待进程退出。
async function shutdownAndWait() {
  const child = serviceProcess;
  if (!child) return;
  if (address) await callService("/api/shutdown", {}, address, 5000);
  await endServer(child);
  if (serviceProcess === child) serviceProcess = null;
}

// Выход из приложения: сервер freehand-web не работает в фоне сам по себе, поэтому его нужно остановить.
async function stopOnQuit() {
  const child = serviceProcess;
  if (!child) return;
  try {
    await shutdownAndWait();
  } catch {
    try { child.kill(); } catch { /* уже завершился */ }
    if (serviceProcess === child) serviceProcess = null;
  }
}

// Пока окно открыто, приложение следит за сервером и поднимает его заново, если тот перестал отвечать.
// Занятый сервер старой сборки заменяется после завершения работы (для freehand-web поле stale сейчас всегда false).
function keepServer(bin) {
  let misses = 0, checking = false;
  setInterval(async () => {
    if (!address || !win || restarting || checking) return;
    checking = true;
    try {
      let replace = false;
      const url = new URL(address);
      try {
        const reply = await fetch(`${url.origin}/api/ping`,
          { headers: { Authorization: `Bearer ${url.searchParams.get("token")}` }, signal: AbortSignal.timeout(5000) });
        misses = reply.ok ? 0 : misses + 1;
        if (reply.ok && serviceStale) replace = (await reply.json()).busy === false;
      } catch {
        misses += 1;
      }
      if (replace || misses >= 2) {
        misses = 0;
        try {
          await restartService(false, bin);
        } catch {
          // повторим через минуту
        }
      }
    } finally { checking = false; }
  }, 60_000);
}

function showServiceUpdate() {
  if (!win || !serviceStale) return;
  win.webContents.executeJavaScript("notice(document.documentElement.lang === 'zh-CN' ? " +
    "'应用已更新，本地服务将在当前任务结束后自动切换到新版。' : " +
    "'The app was updated. The local service will switch to the new version when running tasks finish.');")
    .catch(() => {});
}

// Просит страницу сделать то, что у неё есть и на клавишах: "new", "settings", "find" (сессии), "findtext",
// "findnext", "findprev" (разговор), "sidebar" или "folder" с путём.
const tell = (name, value) => { if (win) win.webContents.send("command", name, value); };

async function pickFolder() {
  const picked = await dialog.showOpenDialog(win, { properties: ["openDirectory", "createDirectory"] });
  if (picked.canceled || !picked.filePaths.length) return null;
  rememberFolder(picked.filePaths[0]);
  return picked.filePaths[0];
}

function buildMenu() {
  const mac = process.platform === "darwin";
  const shortcuts = readState().shortcuts || {};
  const accelerator = (name, fallback) => (shortcuts[name] || fallback).replace("Mod", "CmdOrCtrl");
  const settings = { label: "Settings…", accelerator: accelerator("settings", "Mod+,"), click: () => tell("settings") };
  Menu.setApplicationMenu(Menu.buildFromTemplate([
    ...(mac ? [{ role: "appMenu", submenu: [{ role: "about" }, { type: "separator" }, settings,
                                             { type: "separator" }, { role: "hide" }, { role: "hideOthers" },
                                             { role: "unhide" }, { type: "separator" }, { role: "quit" }] }] : []),
    { label: "File", submenu: [
      { label: "New Session", accelerator: accelerator("new", "Mod+N"), click: () => tell("new") },
      { label: "Open Folder…", accelerator: "CmdOrCtrl+O",
        click: async () => { const folder = await pickFolder(); if (folder) tell("folder", folder); } },
      { label: "Go Anywhere…", accelerator: accelerator("switcher", "Mod+K"), click: () => tell("find") },
      ...(mac ? [] : [{ type: "separator" }, settings, { type: "separator" }, { role: "quit" }]),
    ] },
    { label: "Edit", submenu: [
      { role: "undo" }, { role: "redo" }, { type: "separator" }, { role: "cut" }, { role: "copy" },
      { role: "paste" }, { role: "selectAll" }, { type: "separator" },
      // своего поиска у Electron нет: поиск страницы смотрит по разговору, включая свёрнутую работу
      { label: "Find…", accelerator: "CmdOrCtrl+F", click: () => tell("findtext") },
      { label: "Find Next", accelerator: "CmdOrCtrl+G", click: () => tell("findnext") },
      { label: "Find Previous", accelerator: "CmdOrCtrl+Shift+G", click: () => tell("findprev") },
    ] },
    { label: "View", submenu: [
      ...[["files", "Files", "Alt+1"], ["git", "Git", "Alt+2"], ["terminal", "Terminal", "Alt+3"],
        ["tasks", "Inbox", "Alt+4"], ["health", "Service Health", "Alt+5"]].map(([key, label, fallback]) => ({
          label, accelerator: accelerator(key, fallback), click: () => tell("workbench", key),
        })),
      { type: "separator" }, { label: "Toggle Sidebar", accelerator: accelerator("sidebar", "Mod+B"),
        click: () => tell("sidebar") },
                               { type: "separator" }, { role: "reload" }, { role: "toggleDevTools" },
                               { type: "separator" },
                               { role: "resetZoom" }, { role: "zoomIn" }, { role: "zoomOut" },
                               { type: "separator" }, { role: "togglefullscreen" }] },
    { role: "windowMenu" },
    { label: "Help", submenu: [
      { label: "Service Health & Recovery", click: () => tell("workbench", "health") },
      { label: "Check for Updates…", click: async () => {
        const result = await checkUpdates();
        dialog.showMessageBox(win, { type: "info", message: result.message });
      } },
    ] },
  ]));
}

function createWindow(url) {
  allowedOrigin = new URL(url).origin;
  const bounds = readState().bounds || {};
  win = new BrowserWindow({
    width: bounds.width || 1280, height: bounds.height || 860, x: bounds.x, y: bounds.y, minWidth: 420,
    // показывается после первой отрисовки страницы, а не пустым окном; до этого и при изменении размера окно
    // окрашено в цвет системной темы
    minHeight: 480, show: false, title: "Freehand", icon: ICON,
    backgroundColor: nativeTheme?.shouldUseDarkColors ? "#0f0f11" : "#ffffff",
    // на macOS страница рисует свой верхний край, а кнопки окна стоят в боковой панели
    ...(process.platform === "darwin" ? { titleBarStyle: "hiddenInset" } : {}),
    webPreferences: { preload: path.join(__dirname, "preload.js"), contextIsolation: true, nodeIntegration: false,
                      sandbox: true },
  });
  if (!app.isPackaged) {
    require("./development").install(win.webContents.session,
      path.join(__dirname, "..", "src", "Freehand.Web", "wwwroot"), () => allowedOrigin);
  }
  win.on("close", () => { if (!SMOKE && !win.isFullScreen()) remember({ bounds: win.getNormalBounds() }); });
  win.on("focus", () => {
    notices.clear();
    unseenTurns = 0;
    if (app.dock) app.dock.setBadge("");
    win.flashFrame(false);
  });
  // Окно показывает только собственную страницу Freehand: ссылки модели открываются в браузере.
  win.webContents.setWindowOpenHandler(({ url: target }) => {
    if (/^https?:\/\//.test(target)) shell.openExternal(target);
    return { action: "deny" };
  });
  win.webContents.on("will-navigate", (event, target) => {
    let targetOrigin = "";
    try { targetOrigin = new URL(target).origin; } catch { targetOrigin = ""; }
    if (targetOrigin !== allowedOrigin) {
      event.preventDefault();
      if (/^https?:\/\//.test(target)) shell.openExternal(target);
    }
  });
  if (SMOKE) {
    win.webContents.once("did-finish-load", async () => {
      await win.webContents.executeJavaScript("new Promise(resolve => {const started = Date.now(); " +
        "const check = () => typeof view !== 'undefined' && view.overview || Date.now() - started > 10000 " +
        "? resolve() : setTimeout(check, 100); check();})");
      const report = await win.webContents.executeJavaScript(
        "({title: document.title, page: Boolean(document.getElementById('app')), " +
        "bridge: typeof window.freehandDesktop?.pickFolder, about: document.getElementById('about')?.textContent, " +
        "headerButtons: document.querySelectorAll('.head-tools > button').length, " +
        "workspaceOverview: Boolean(document.querySelector('.workspace-menu.icon')), " +
        "ready: typeof view !== 'undefined' && Boolean(view.overview), " +
        "signedIn: !location.search.includes('token=')})");
      if (process.env.FREEHAND_DESKTOP_SHOT) {        // 用于查看构建版本的窗口快照
        fs.writeFileSync(process.env.FREEHAND_DESKTOP_SHOT, (await win.webContents.capturePage()).toPNG());
      }
      console.log(JSON.stringify(report));
      await stopOnQuit();
      app.exit(report.page && report.ready && report.bridge === "function" ? 0 : 1);
    });
  }
  if (!SMOKE) {
    let shown = false;
    const reveal = () => {
      if (shown || !win || win.isDestroyed()) return;
      shown = true;
      win.show();
    };
    win.once("ready-to-show", reveal);
    // 未加载或未渲染完成的页面仍然会获得窗口
    win.webContents.once("did-finish-load", reveal);
    win.webContents.once("did-fail-load", reveal);
  }
  win.webContents.on("did-finish-load", showServiceUpdate);
  win.loadURL(url);
  win.webContents.on("did-navigate-in-page", (_event, target, isMainFrame) => {
    if (isMainFrame) {
      const url = new URL(target);
      if (url.origin === allowedOrigin) remember({ session: url.hash });
    }
  });
  win.on("closed", () => { win = null; notices.close(); });
}

ipcMain.handle("pick-folder", (event) => { assertTrusted(event); return pickFolder(); });
ipcMain.handle("last-folder", (event) => { assertTrusted(event); return selectedFolder(); });
ipcMain.on("folder", (event, folder) => { if (trusted(event)) rememberFolder(folder); });
ipcMain.on("focus", (event) => {                     // 点击了页面的通知
  if (!trusted(event) || !win) return;
  if (win.isMinimized()) win.restore();
  win.show();
  win.focus();
});
// 窗口不在焦点时回合已结束，且通知已启用：使用自己的 Freehand 卡片（notice.js），它不需要
// 应用签名。
const notices = createNotices({ BrowserWindow, screen, platform: process.platform, onOpen(id) {
  if (!win) return;
  if (win.isMinimized()) win.restore();
  win.show();
  win.focus();
  if (id) tell("session", id);
} });
ipcMain.on("notify", (event, title, body, id, look) => {
  if (!trusted(event) || !win || win.isFocused()) return;
  look = look && typeof look === "object" ? look : {};
  void notices.show({ title: String(title || "Freehand").slice(0, 200), body: String(body || "").slice(0, 500),
                      id: String(id || ""), ok: Boolean(look.ok), dark: Boolean(look.dark),
                      lang: String(look.lang || "en").slice(0, 16) });
});
ipcMain.on("notice-resize", (event, height) => notices.resized(event.sender, height));
ipcMain.on("notice-open", (event, id) => notices.clicked(event.sender, id));
ipcMain.on("notice-pointer", (event, over) => notices.pointer(event.sender, over));
ipcMain.on("attention", (event) => {                 // 在人看着其他窗口时回合结束了
  if (!trusted(event) || !win || win.isFocused()) return;
  unseenTurns += 1;
  if (app.dock) app.dock.setBadge(String(unseenTurns)); else win.flashFrame(true);
});

// 构建检查是一个独立的应用程序：如果使用应用文件夹，它会找到已打开应用的锁并立即
// 退出，不做任何提示，就像检查通过了一样。
if (SMOKE) app.setPath("userData", fs.mkdtempSync(path.join(os.tmpdir(), "freehand-smoke-")));
if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on("second-instance", () => { if (win) { if (win.isMinimized()) win.restore(); win.focus(); } });
  app.on("before-quit", (event) => {
    if (quitting) return;
    quitting = true;
    if (!serviceProcess) return;
    event.preventDefault();
    void stopOnQuit().finally(() => app.quit());
  });
  app.on("window-all-closed", () => app.quit());
  app.whenReady().then(async () => {
    if (app.dock && !app.isPackaged) app.dock.setIcon(DOCK_ICON);   // 从源码运行时 Dock 会显示 Electron 图标
    buildMenu();
    await launchWithRecovery();
  });
}
// 如果进程异常终止，不要让服务器成为孤儿进程。
process.on("exit", () => { try { serviceProcess?.kill(); } catch { /* 已经退出 */ } });

const recoveryPath = () => path.join(app.getPath("userData"), "draft-recovery.json");
function trusted(event) {
  const source = event?.senderFrame?.url || "";
  try { return event.sender === win?.webContents && new URL(source).origin === allowedOrigin; } catch { return false; }
}
function assertTrusted(event) {
  if (!trusted(event)) throw new Error("Untrusted window");
}
async function callService(route, body, url = address, timeoutMs = 10000) {
  const base = new URL(url);
  const result = await fetch(base.origin + route, { method: body === undefined ? "GET" : "POST",
    headers: { Authorization: `Bearer ${base.searchParams.get("token")}`, "Content-Type": "application/json" },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }), signal: AbortSignal.timeout(timeoutMs) });
  const data = await result.json();
  if (!result.ok) throw new Error(data.error || "The local service refused this operation.");
  return data;
}
async function replayRecovery() {
  const changes = recovery.read(recoveryPath());
  if (Object.keys(changes).length) {
    await callService("/api/workbench/state", { changes });
    recovery.ack(recoveryPath(), changes);
  }
}
async function restartService(stop = true, bin = serviceBin) {
  if (restarting) return restarting;
  restarting = (async () => {
    const hash = win ? new URL(win.webContents.getURL()).hash : readState().session || "";
    if (win) await win.webContents.executeJavaScript(
      "keepDraft(); saveDrafts(); document.body.inert = true; notice('Reconnecting to the local service…'); " +
      "window.freehandStorage?.flush()");
    if (stop && address) {
      await shutdownAndWait();
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
    const server = await startServer(bin);
    serviceStale = server.stale;
    if (server.stale && server.url === address) {
      showServiceUpdate();
      return;                                         // сервер снова занят: оставить его страницу и поток на месте
    }
    address = server.url;
    allowedOrigin = new URL(address).origin;
    await replayRecovery();
    if (win) await win.loadURL(address + hash);
  })();
  try { await restarting; } finally {
    restarting = null;
    if (win) win.webContents.executeJavaScript("document.body.inert = false").catch(() => {});
  }
}
async function launchWithRecovery() {
  let error = "";
  while (true) {
    serviceBin = findWebServer();
    if (serviceBin) {
      try {
        const server = await startServer(serviceBin);
        address = server.url;
        serviceStale = server.stale;
        await replayRecovery();
        createWindow(address + (readState().session || ""));
        keepServer(serviceBin);
        if (!DEVELOPMENT && !SMOKE) setTimeout(() => checkUpdates(), 15000);
        return;
      } catch (failure) { error = failure.message; }
    } else error = "Исполняемый файл freehand-web не найден. " + BUILD_HINT;
    const answer = await dialog.showMessageBox({ type: "error", title: "Freehand recovery",
      message: "The local service could not start",
      detail: error + "\n\nConversations and credentials were not removed.",
      buttons: ["Retry", "Choose CLI…", "Open data folder", "Installation help", "Quit"], defaultId: 0, cancelId: 4 });
    if (answer.response === 4) { app.quit(); return; }
    if (answer.response === 1) {
      const chosen = await dialog.showOpenDialog({ title: "Choose the freehand-web executable", properties: ["openFile"] });
      if (!chosen.canceled && chosen.filePaths[0]) remember({ cli: chosen.filePaths[0] });
    }
    if (answer.response === 2) await shell.openPath(process.env.FREEHAND_HOME || path.join(os.homedir(), ".freehand"));
    if (answer.response === 3) await dialog.showMessageBox({ type: "info", message: "Development installation",
      detail: "Released builds include freehand-web. For a source checkout build it with:\n\n"
        + "dotnet build Freehand.slnx\n\ndotnet publish src/Freehand.Web -c Release -o desktop/runtime/freehand-web\n\n"
        + "or point FREEHAND_WEB_BIN to an existing freehand-web executable." });
  }
}
ipcMain.handle("file-thumbnail", async (event, file) => {
  if (!trusted(event)) throw new Error("Untrusted window");
  // Спрашиваем у ОС миниатюру, никогда не запускаем файл и приложение документа. Неподдерживаемые типы остаются значками.
  if (!["darwin", "win32"].includes(process.platform) || typeof file !== "string" || file.includes("\0")
    || !path.isAbsolute(file) || /^(?:\\\\|\/\/)/.test(file)
    || !/\.(pdf|xlsx?|ods|docx?|odt|pptx?|odp|pages|numbers|key)$/i.test(file)) return "";
  try {
    const stat = await fs.promises.stat(file);
    if (!stat.isFile() || stat.size > 64_000_000) return "";
    const image = await nativeImage.createThumbnailFromPath(file, { width: 320, height: 180 });
    return image.isEmpty() ? "" : image.toDataURL();
  } catch { return ""; }
});
ipcMain.handle("save-as", async (event, name) => {
  if (!trusted(event)) throw new Error("Untrusted window");
  const result = await dialog.showSaveDialog(win, { defaultPath: path.basename(String(name || "artifact")) });
  return result.canceled ? null : result.filePath;
});
ipcMain.handle("restart-service", async (event) => {
  if (!trusted(event)) throw new Error("Untrusted window");
  await restartService(true);
  return { ok: true };
});
ipcMain.handle("save-ui-state", (event, changes) => {
  if (!trusted(event)) throw new Error("Untrusted window");
  recovery.save(recoveryPath(), changes);
});
ipcMain.handle("ack-ui-state", (event, changes) => {
  if (!trusted(event)) throw new Error("Untrusted window");
  recovery.ack(recoveryPath(), changes);
});
let installedUpdates = null;
async function checkUpdates() {
  if (DEVELOPMENT) return { message: "Updates are available in installed releases, not development builds." };
  if (!installedUpdates) {
    const metadata = require("./package.json");
    let packageType = process.env.APPIMAGE ? "AppImage" : "";
    if (process.platform === "linux" && !packageType) {
      try { packageType = fs.readFileSync(path.join(process.resourcesPath, "package-type"), "utf8").trim(); }
      catch { /* 解包的 Linux 构建版本需要手动下载 */ }
    }
    const { createUpdates, prepareMacInstall } = require("./updates");
    installedUpdates = createUpdates({ currentVersion: app.getVersion(),
      channel: metadata.freehandUpdateChannel, macSigned: metadata.freehandMacSigned === true,
      platform: process.platform, arch: app.runningUnderARM64Translation ? "arm64" : process.arch, packageType,
      getUpdater: () => require("electron-updater").autoUpdater,
      showDialog: (options) => dialog.showMessageBox(win, options), openExternal: (url) => shell.openExternal(url),
      callService, prepareInstall: () => prepareMacInstall(require("electron").autoUpdater),
      recoverService: () => restartService(false), saveDrafts: async () => {
        if (!win || win.isDestroyed()) throw new Error("No window to save");
        await win.webContents.executeJavaScript("keepDraft(); saveDrafts(); window.freehandStorage?.flush()");
      },
    });
  }
  return installedUpdates();
}
ipcMain.handle("check-updates", (event) => {
  if (!trusted(event)) throw new Error("Untrusted window");
  return checkUpdates();
});

ipcMain.handle("set-shortcuts", (event, keys) => {
  if (!trusted(event) || !keys || typeof keys !== "object") throw new Error("Untrusted shortcut request");
  const allowed = new Set(["new", "switcher", "settings", "sidebar", "files", "git", "terminal", "tasks", "health",
    "panel"]);
  const values = Object.values(keys);
  if (new Set(values).size !== values.length || Object.entries(keys).some(([key, value]) => !allowed.has(key)
    || typeof value !== "string" || !/^(?:Mod\+)?(?:Alt\+)?(?:Shift\+)?[A-Z0-9,./;`=-]$/.test(value)
    || !value.includes("+") || ["Mod+Q", "Mod+W", "Mod+R", "Mod+L", "Mod+T", "Mod+C", "Mod+V", "Mod+X",
      "Mod+Z", "Mod+A"].includes(value))) throw new Error("Invalid or conflicting shortcut");
  remember({ shortcuts: keys });
  buildMenu();
});
