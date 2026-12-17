// Страница карточки уведомления слышит новые уведомления и сообщает, есть ли карточки, наведён ли на них
// указатель и по какой нажали; больше ничего.
const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("freehandNotice", {
  onNotice: (listener) => ipcRenderer.on("notice", (event, note) => listener(note)),
  onClear: (listener) => ipcRenderer.on("clear", () => listener()),
  resize: (height) => ipcRenderer.send("notice-resize", Number(height) || 0),
  open: (id) => ipcRenderer.send("notice-open", String(id || "")),
  pointer: (over) => ipcRenderer.send("notice-pointer", Boolean(over)),
});
