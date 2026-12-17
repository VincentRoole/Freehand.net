// Собственное уведомление Freehand об ответе, завершившемся не на виду: маленькая карточка в правом верхнем углу
// в стиле приложения, открывающая свою сессию по нажатию. macOS не даёт уведомлений приложению без подписи
// Apple, а системный серый баннер выглядит системно; этому не нужно ни то, ни другое. Карточка не забирает фокус
// у человека и уходит, когда он возвращается в приложение.
const path = require("node:path");

const WIDTH = 384;                                    // карточка шириной 344; остальное — место под тень
const HEIGHT = 320;                                   // три карточки с запасом под тень
const GAP = 6;                                        // отступа от угла рабочей области

// Окно сохраняет один размер и одно место, пока показано: прозрачное окно, которое меняет размер вслед за
// карточками или переезжает на экран с другим масштабом, может некоторое время показывать старый кадр (карточка
// обрезана снизу и сбоку). Где карточки нет, указатель проходит сквозь окно к тому, что под ним.
function createNotices({ BrowserWindow, screen, platform = process.platform, onOpen = () => {} }) {
  let win = null, ready = null;

  function place() {                                  // только пока скрыто: на экране, где сейчас человек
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
                        autoplayPolicy: "no-user-gesture-required",     // звон играет без предварительного клика
                        backgroundThrottling: false },                    // и страница рисуется сразу при показе
    });
    win.freehandNotice = true;
    if (win.setAlwaysOnTop) win.setAlwaysOnTop(true, "floating");
    if (win.setVisibleOnAllWorkspaces) {
      // на macOS приложение остаётся фоновым процессом, чтобы показ уведомления не убирал его значок из Dock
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
    // от страницы уведомления: есть ли карточки (о пустоте она сообщает только после отрисовки пустой страницы),
    // наведён ли указатель и по какой нажали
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
    clear() {                                         // человек вернулся в приложение: он увидит всё там
      if (win && !win.isDestroyed()) win.webContents.send("clear");
    },
    // Окно приложения закрыто. Если оставить это окно (оно только скрывается), приложение продолжит работать без
    // единого видимого окна и будет держать замок, мешающий следующему запуску.
    close() {
      if (win && !win.isDestroyed()) win.destroy();
    },
    get window() { return win; },
  };
}

module.exports = { createNotices };
