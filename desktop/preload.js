// 页面自己无法做到的事情：向系统请求文件夹，监听应用菜单，在后台
// 回合结束时向 Dock 发出提示，显示自己的通知并在被点击时跳到前台，获取
// 被拖放文件的路径。其余一切都通过与浏览器相同的本地 API 进行。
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
  // 被拖到页面上或选择的文件：其在磁盘上的路径（无路径的文件为 ""，例如来自剪贴板）
  pathFor: (file) => { try { return webUtils.getPathForFile(file) || ""; } catch { return ""; } },
  thumbnailFor: async (file) => {
    try {
      const path = webUtils.getPathForFile(file);
      return path ? await ipcRenderer.invoke("file-thumbnail", path) : "";
    } catch { return ""; }
  },
  onCommand: (listener) => ipcRenderer.on("command", (event, name, value) => listener(name, value)),
});
