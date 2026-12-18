// Freehand 自有的后台完成回复通知：右上角一张应用风格的小卡片，
// 点击即可打开对应的会话。macOS 不允许未签名的应用发送通知，
// 而系统灰色横幅看起来过于系统化；这种方式两者皆不需要。卡片不会夺取焦点，
// 用户返回应用时它会自动消失。
const path = require("node:path");

const WIDTH = 384;                                    // 卡片宽度 344；其余是阴影的空间
const HEIGHT = 320;                                   // 三张卡片，外加阴影的余量
const GAP = 6;                                        // 距工作区角落的间距

// 窗口在显示期间保持固定的大小和位置：透明窗口若跟随卡片改变大小或
// 移动到不同缩放比例的屏幕，可能会有一段时间显示旧帧（卡片
// 在底部和侧边被裁剪）。在卡片之外的地方，指针会穿透窗口点到其下方的内容。
function createNotices({ BrowserWindow, screen, platform = process.platform, onOpen = () => {} }) {
  let win = null, ready = null;

  function place() {                                  // 仅在隐藏时：在人当前所在的屏幕上
    if (!win || win.isDestroyed()) return;
    const point = screen.getCursorScreenPoint();
    const area = screen.getDisplayNearestPoint(point).workArea;
    win.setBounds({ x: Math.round(area.x + area.width - WIDTH - GAP), y: Math.round(area.y + GAP),
                    width: WIDTH, height: HEIGHT });
  }

  function open() {
    if (win && !win.isDestroyed()) return ready;
    win = new BrowserWindow({
      width: WIDTH, height: HEIGHT, show: false, frame: false, transparent: true, backgroundColor: "#00000000",
      hasShadow: false, resizable: false, movable: false, minimizable: false, maximizable: false,
      fullscreenable: false, skipTaskbar: true, focusable: false, alwaysOnTop: true, acceptFirstMouse: true,
      title: "Freehand notice", ...(platform === "darwin" ? { type: "panel" } : {}),
      webPreferences: { preload: path.join(__dirname, "notice-preload.js"), contextIsolation: true,
                        nodeIntegration: false, sandbox: true,
                        autoplayPolicy: "no-user-gesture-required",     // 铃声无需预先点击即可播放
                        backgroundThrottling: false },                    // 且页面在显示时立即绘制
    });
    win.freehandNotice = true;
    if (win.setAlwaysOnTop) win.setAlwaysOnTop(true, "floating");
    if (win.setVisibleOnAllWorkspaces) {
      // 在 macOS 上应用保持为后台进程，以免显示通知导致其图标从 Dock 中消失
      win.setVisibleOnAllWorkspaces(true, { visibleOnFullScreen: true, skipTransformProcessType: true });
    }
    if (win.setIgnoreMouseEvents) win.setIgnoreMouseEvents(true, { forward: true });
    win.on("closed", () => { win = null; ready = null; });
    ready = new Promise((resolve) => win.webContents.once("did-finish-load", resolve));
    win.loadFile(path.join(__dirname, "notice.html"));
    return ready;
  }

  return {
    async show(note) {
      await open();
      if (!win || win.isDestroyed()) return;
      win.webContents.send("notice", note);
    },
    // 来自通知页面的信息：是否有卡片（空状态只有在绘制出空页面后才会告知），
    // 指针是否悬停以及点击了哪个卡片
    resized(sender, value) {
      if (!win || win.isDestroyed() || sender !== win.webContents) return;
      if (!Number(value)) { win.hide(); return; }
      if (win.isVisible()) return;
      place();
      win.showInactive();
    },
    pointer(sender, over) {
      if (!win || win.isDestroyed() || sender !== win.webContents || !win.setIgnoreMouseEvents) return;
      win.setIgnoreMouseEvents(!over, { forward: true });
    },
    clicked(sender, id) {
      if (!win || win.isDestroyed() || sender !== win.webContents) return;
      onOpen(String(id || ""));
    },
    clear() {                                         // 用户已回到应用：他会在那里看到一切
      if (win && !win.isDestroyed()) win.webContents.send("clear");
    },
    // 应用窗口已关闭。如果保留此窗口（它只是被隐藏），应用将在没有任何
    // 可见窗口的情况下继续运行，并持有阻止下次启动的锁。
    close() {
      if (win && !win.isDestroyed()) win.destroy();
    },
    get window() { return win; },
  };
}

module.exports = { createNotices };
