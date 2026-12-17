#!/usr/bin/env node
// Запуск Electron с папкой desktop. С ключом --smoke выставляет FREEHAND_DESKTOP_SMOKE=1 (проверка сборки).
const { spawn } = require("node:child_process");
const path = require("node:path");

let electron;
try { electron = require("electron"); } catch {
  console.error("run-electron: пакет electron не установлен — выполните npm install в каталоге desktop/");
  process.exit(1);
}
if (typeof electron !== "string") {
  console.error("run-electron: запускать нужно через Node, а не изнутри Electron");
  process.exit(1);
}
const root = path.resolve(__dirname, "..");
const args = process.argv.slice(2);
const smoke = args.includes("--smoke");
const env = { ...process.env };
if (smoke) env.FREEHAND_DESKTOP_SMOKE = "1";
const child = spawn(electron, [root, ...args.filter((arg) => arg !== "--smoke")], { stdio: "inherit", env });
child.on("exit", (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
