#!/usr/bin/env node
// 以 desktop 文件夹启动 Electron。带 --smoke 参数时会设置 FREEHAND_DESKTOP_SMOKE=1（构建检查）。
const { spawn } = require("node:child_process");
const path = require("node:path");

let electron;
try { electron = require("electron"); } catch {
  console.error("run-electron：尚未安装 electron 包——请在 desktop/ 目录执行 npm install");
  process.exit(1);
}
if (typeof electron !== "string") {
  console.error("run-electron：请通过 Node 运行，而不是在 Electron 内部运行");
  process.exit(1);
}
const root = path.resolve(__dirname, "..");
const args = process.argv.slice(2);
const smoke = args.includes("--smoke");
const env = { ...process.env };
if (smoke) env.FREEHAND_DESKTOP_SMOKE = "1";
const child = spawn(electron, [root, ...args.filter((arg) => arg !== "--smoke")], { stdio: "inherit", env });
child.on("exit", (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
