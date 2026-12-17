#!/usr/bin/env node
// Статическая проверка фронтенда src/Freehand.Web/wwwroot:
//   - все файлы страницы на месте;
//   - index.html ссылается только на существующие файлы с корня сайта (/) и сохраняет <html lang="en">;
//   - литеральные ссылки на ассеты в JS/CSS и относительные ссылки на файлы wwwroot существуют;
//   - каждый .js проходит `node --check`;
//   - нет путей, характерных только для Python-сервера (/static/, /web/, file:///).
// Ключ --list-api печатает инвентарь путей /api/... из JS (для отчёта о протоколе).
import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { spawnSync } from "node:child_process";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const web = join(root, "src", "Freehand.Web", "wwwroot");
const listApi = process.argv.includes("--list-api");
const errors = [];
const fail = (message) => errors.push(message);
const rel = (path) => path.slice(web.length + 1).replaceAll("\\", "/");
const insideWeb = (url) => {
  const clean = decodeURIComponent(url.split(/[?#]/)[0]);
  const target = join(web, clean.replace(/^\/+/, ""));
  return target.startsWith(web) && existsSync(target) && statSync(target).isFile();
};

const REQUIRED = [
  "index.html", "app.js", "app.css", "auth.js", "favicon.svg", "file-icons.css", "file-icons.js",
  "file-icons.LICENSE", "i18n.js", "logo-on-dark.svg", "logo-on-light.svg", "md.js", "panels.css", "panels.js",
  "pen.js", "splash.js", "splash.svg", "state.js", "suggestions.js", "terminal.js", "timeline.js",
  "welcome-motion.js", "welcome-tagline.svg", "workbench.css", "workbench.js",
];

if (!existsSync(web)) {
  console.error(`Нет каталога ${web}`);
  process.exit(2);
}
const files = readdirSync(web).sort();
for (const name of REQUIRED) if (!files.includes(name)) fail(`нет обязательного файла: ${name}`);
for (const name of files) if (!REQUIRED.includes(name)) console.log(`лишний файл (не из оригинального web/): ${name}`);

// ---- index.html ---------------------------------------------------------------------------------------------------
const html = readFileSync(join(web, "index.html"), "utf8");
if (!html.includes('<html lang="en">')) fail('index.html: нет точной строки <html lang="en"> (её заменяет themed() сервера)');
if (!html.includes('<html lang="en"')) fail("index.html: не найден корневой <html>");
const refs = [];
for (const m of html.matchAll(/<(script|link|img)\b[^>]*?\b(src|href)="([^"]+)"/g)) {
  refs.push({ tag: m[1], attr: m[2], url: m[3] });
}
for (const { tag, attr, url } of refs) {
  if (/^(data:|https?:|#)/.test(url)) continue;
  if (!url.startsWith("/")) fail(`index.html: <${tag} ${attr}="${url}"> — путь не от корня сайта (/)`);
  else if (!insideWeb(url)) fail(`index.html: <${tag} ${attr}="${url}"> — файла нет в wwwroot`);
}
const scripts = refs.filter((r) => r.tag === "script" && r.attr === "src").map((r) => r.url);
const sheets = refs.filter((r) => r.tag === "link" && r.attr === "href").map((r) => r.url);
if (scripts.length < 14) fail(`index.html: найдено только ${scripts.length} <script src>`);

// ---- синтаксис JS -------------------------------------------------------------------------------------------------
const jsFiles = files.filter((name) => name.endsWith(".js"));
for (const name of jsFiles) {
  const run = spawnSync(process.execPath, ["--check", join(web, name)], { encoding: "utf8" });
  if (run.status !== 0) fail(`node --check ${name}: ${(run.stderr || run.stdout).trim()}`);
}

// ---- ссылки на ассеты в JS ----------------------------------------------------------------------------------------
const knownAssets = files.filter((name) => /\.(svg|css|js|png|jpe?g|gif|ico|webp|woff2?|html|LICENSE)$/.test(name));
for (const name of jsFiles) {
  const source = readFileSync(join(web, name), "utf8");
  // литералы вида "/splash.svg" (не /api/...)
  for (const m of source.matchAll(/(["'`])(\/(?!api\/)[A-Za-z0-9_./-]+\.(?:svg|css|js|html|png|jpe?g|gif|ico|webp|woff2?))\1/g)) {
    if (!insideWeb(m[2])) fail(`${name}: ссылка на ассет ${m[2]} — файла нет в wwwroot`);
  }
  // шаблон `/logo-on-${theme}.svg` проверяем по конкретным темам
  if (source.includes("/logo-on-${theme}.svg")) {
    for (const theme of ["light", "dark"]) {
      if (!insideWeb(`/logo-on-${theme}.svg`)) fail(`${name}: нет /logo-on-${theme}.svg`);
    }
  }
  // относительные ссылки на файлы wwwroot (например "splash.svg" без ведущего слэша)
  for (const asset of knownAssets) {
    const escaped = asset.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    const re = new RegExp(`(["'\`])${escaped}\\1`);
    if (re.test(source)) fail(`${name}: относительная ссылка "${asset}" (нужно "/${asset}")`);
  }
  // пути, характерные для Python-сервера
  for (const m of source.matchAll(/(["'`])(\/(?:static|web|src)\/[^"'`]*)\1/g)) {
    fail(`${name}: путь Python-сервера ${m[2]}`);
  }
  if (/["'`]file:\/\//.test(source)) fail(`${name}: литерал file://`);
}

// ---- CSS url(...) -------------------------------------------------------------------------------------------------
for (const name of files.filter((f) => f.endsWith(".css"))) {
  const source = readFileSync(join(web, name), "utf8");
  for (const m of source.matchAll(/url\(\s*(?:"([^"]*)"|'([^']*)'|([^)"']+))\s*\)/g)) {
    const url = (m[1] ?? m[2] ?? m[3] ?? "").trim();
    if (!url || /^(data:|#|https?:)/.test(url)) continue;
    if (!insideWeb(url.startsWith("/") ? url : "/" + url)) fail(`${name}: url(${url}) — файла нет в wwwroot`);
  }
}

// ---- инвентарь /api -----------------------------------------------------------------------------------------------
const api = new Map();
for (const name of jsFiles) {
  const source = readFileSync(join(web, name), "utf8");
  for (const m of source.matchAll(/\/api\/[A-Za-z0-9_./${}()-]*/g)) {
    const path = m[0].replace(/\$\{[^}]*\}/g, ":x").replace(/\$\{.*$/, "")
      .replace(/[/().,]+$/, "").replace(/\/$/, "");
    if (!api.has(path)) api.set(path, new Set());
    api.get(path).add(name);
  }
}
if (listApi) {
  console.log(`\nПути /api (${api.size}):`);
  for (const path of [...api.keys()].sort()) console.log(`  ${path}  [${[...api.get(path)].sort().join(", ")}]`);
}

// ---- итог ---------------------------------------------------------------------------------------------------------
console.log(`\nwwwroot: ${files.length} файлов (${jsFiles.length} .js, ${sheets.length} .css, ${scripts.length} <script> в index.html)`);
console.log(`ссылок на ассеты в index.html: ${refs.length}; путей /api: ${api.size}`);
if (errors.length) {
  console.error(`\nОШИБКИ (${errors.length}):`);
  for (const message of errors) console.error("  - " + message);
  process.exit(1);
}
console.log("ПРОВЕРКА ПРОЙДЕНА");
