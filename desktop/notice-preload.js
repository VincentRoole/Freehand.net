// 通知卡片页面监听新通知，并报告是否有卡片、指针是否悬停在卡片上
// 以及点击了哪一张；除此之外什么都不做。
const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("freehandNotice", {
  onNotice: (listener) => ipcRenderer.on("notice", (event, note) => listener(note)),
  onClear: (listener) => ipcRenderer.on("clear", () => listener()),
  resize: (height) => ipcRenderer.send("notice-resize", Number(height) || 0),
  open: (id) => ipcRenderer.send("notice-open", String(id || "")),
  pointer: (over) => ipcRenderer.send("notice-pointer", Boolean(over)),
});
