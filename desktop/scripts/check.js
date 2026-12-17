#!/usr/bin/env node
// Статическая проверка настольной оболочки без Electron и node_modules:
//   - обязательные файлы на месте, package.json корректен, файлы из build.files существуют;
//   - каждый .js в desktop/ (кроме node_modules) проходит `node --check`;
//   - хеши значков в build/icons.json совпадают с файлами.
const { execFileSync } = require("node:child_process");
const crypto = require("node:crypto");
const fs = require("node:fs");
const path = require("node:path");

const root = path.resolve(__dirname, "..");
const repo = path.resolve(root, "..");
const errors = [];
const fail = (message) => errors.push(message);

const REQUIRED = [
  "package.json", "main.js", "preload.js", "recovery.js", "updates.js", "development.js",
  "notice.js", "notice.html", "notice-preload.js", "notice-sound.js",
  "build/icon.png", "build/icon-mac.png", "build/entitlements.mac.plist", "build/icons.json",
  "scripts/check.js", "scripts/dev-app.js", "scripts/publish-web.js", "scripts/run-electron.js",
  "scripts/release-updates.js",
];
for (const name of REQUIRED) if (!fs.existsSync(path.join(root, name))) fail(`нет файла: ${name}`);

let pkg = null;
try { pkg = JSON.parse(fs.readFileSync(path.join(root, "package.json"), "utf8")); }
catch (error) { fail(`package.json не читается: ${error.message}`); }
if (pkg) {
  for (const name of pkg.build?.files ?? []) {
    const rel = name.replace(/^\.\//, "");
    if (!fs.existsSync(path.join(root, rel))) fail(`build.files: нет файла ${name}`);
  }
}

function walk(dir, out) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    if (entry.name === "node_modules" || entry.name === "runtime" || entry.name === "dist") continue;
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) walk(full, out);
    else if (entry.name.endsWith(".js")) out.push(full);
  }
  return out;
}
for (const file of walk(root, [])) {
  try {
    execFileSync(process.execPath, ["--check", file], { stdio: "pipe" });
  } catch (error) {
    fail(`node --check ${path.relative(root, file)}: ${(error.stderr || error.message).toString().trim()}`);
  }
}

try {
  const icons = JSON.parse(fs.readFileSync(path.join(root, "build", "icons.json"), "utf8"));
  for (const [name, expected] of Object.entries(icons.sha256 ?? {})) {
    const file = path.join(repo, name);
    if (!fs.existsSync(file)) { fail(`icons.json: нет файла ${name} (путь от корня репозитория)`); continue; }
    const actual = crypto.createHash("sha256").update(fs.readFileSync(file)).digest("hex");
    if (actual !== expected) fail(`icons.json: хеш ${name} не совпадает`);
  }
} catch (error) {
  fail(`build/icons.json не читается: ${error.message}`);
}

if (errors.length) {
  for (const message of errors) console.error(`ошибка: ${message}`);
  process.exit(1);
}
console.log("desktop: статическая проверка пройдена (файлы, package.json, node --check, значки)");
