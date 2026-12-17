// То, что страница не может сделать сама: попросить у системы папку, услышать меню приложения, подать знак в Dock,
// когда ход закончился в фоне, показать своё уведомление и выйти вперёд при нажатии на него, узнать путь
// перетащенного файла. Всё остальное идёт через тот же локальный API, что и в браузере.
const { contextBridge, ipcRenderer, webUtils } = require("electron");

contextBridge.exposeInMainWorld("freehandDesktop", {
  platform: process.platform,
  pickFolder: () => ipcRenderer.invoke("pick-folder"),
  setShortcuts: (keys) => ipcRenderer.invoke("set-shortcuts", keys),
  saveAs: (name) => ipcRenderer.invoke("save-as", String(name)),
  restartService: () => ipcRenderer.invoke("restart-service"),
  checkUpdates: () => ipcRenderer.invoke("check-updates"),
  saveUIState: (changes) => ipcRenderer.invoke("save-ui-state", changes),
  ackUIState: (changes) => ipcRenderer.invoke("ack-ui-state", changes),
  lastFolder: () => ipcRenderer.invoke("last-folder"),
  rememberFolder: (folder) => ipcRenderer.send("folder", folder === null ? null : String(folder)),
  attention: () => ipcRenderer.send("attention"),
  focus: () => ipcRenderer.send("focus"),
  notify: (title, body, id, look) => ipcRenderer.send("notify", String(title || ""), String(body || ""),
    String(id || ""), { ok: Boolean(look?.ok), dark: Boolean(look?.dark), lang: String(look?.lang || "") }),
  // файл, брошенный на страницу или выбранный: его путь на диске ("" для файла без пути, например из буфера)
  pathFor: (file) => { try { return webUtils.getPathForFile(file) || ""; } catch { return ""; } },
  thumbnailFor: async (file) => {
    try {
      const path = webUtils.getPathForFile(file);
      return path ? await ipcRenderer.invoke("file-thumbnail", path) : "";
    } catch { return ""; }
  },
  onCommand: (listener) => ipcRenderer.on("command", (event, name, value) => listener(name, value)),
});
