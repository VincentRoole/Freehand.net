#!/usr/bin/env node
// 在 desktop/runtime/freehand-web 下为当前操作系统和架构构建自包含的 freehand-web。
// 结果放入打包的 extraResources 中（参见 package.json 中的 build.extraResources）。
const { spawnSync } = require("node:child_process");
const path = require("node:path");

const arch = process.arch === "arm64" ? "arm64" : "x64";
const rid = { win32: "win", darwin: "osx", linux: "linux" }[process.platform];
if (!rid) {
  console.error(`publish-web: платформа ${process.platform} не поддерживается`);
  process.exit(1);
}
const project = path.resolve(__dirname, "..", "..", "src", "Freehand.Web");
const output = path.resolve(__dirname, "..", "runtime", "freehand-web");
const args = ["publish", project, "-c", "Release", "-r", `${rid}-${arch}`, "--self-contained", "true", "-o", output];
const result = spawnSync("dotnet", args, { stdio: "inherit" });
if (result.error) {
  console.error(`publish-web: не удалось запустить dotnet: ${result.error.message}`);
  process.exit(1);
}
process.exit(result.status ?? 1);
