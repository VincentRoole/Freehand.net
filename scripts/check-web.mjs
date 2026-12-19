#!/usr/bin/env node
// 对前端 src/Freehand.Web/wwwroot 的静态检查：
//   - 页面文件全部齐全；
//   - index.html 只引用站点根目录 (/) 下存在的文件，并保留 <html lang="en">；
//   - JS/CSS 中的字面量资源链接以及指向 wwwroot 文件的相对链接均存在；
//   - 每个 .js 都通过 `node --check` 检查；
//   - 不存在 Python 服务器特有的路径（/static/、/web/、file:///）。
// 参数 --list-api 会列出 JS 中的 /api/... 路径清单（用于协议报告）。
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
  console.error(`没有目录 ${web}`);
  process.exit(2);
}
const files = readdirSync(web).sort();
for (const name of REQUIRED) if (!files.includes(name)) fail(`缺少必需文件：${name}`);
for (const name of files) if (!REQUIRED.includes(name)) console.log(`多余的文件（不来自原版 web/）：${name}`);

// ---- index.html ---------------------------------------------------------------------------------------------------
const html = readFileSync(join(web, "index.html"), "utf8");
if (!html.includes('<html lang="en">')) fail('index.html：没有一行精确的 <html lang="en">（服务器的 themed() 会替换它）');
if (!html.includes('<html lang="en"')) fail("index.html：找不到根元素 <html>");
const refs = [];
for (const m of html.matchAll(/<(script|link|img)\b[^>]*?\b(src|href)="([^"]+)"/g)) {
  refs.push({ tag: m[1], attr: m[2], url: m[3] });
}
for (const { tag, attr, url } of refs) {
  if (/^(data:|https?:|#)/.test(url)) continue;
  if (!url.startsWith("/")) fail(`index.html：<${tag} ${attr}="${url}"> —— 路径不是从站点根目录（/）开始`);
  else if (!insideWeb(url)) fail(`index.html：<${tag} ${attr}="${url}"> —— wwwroot 中没有这个文件`);
}
const scripts = refs.filter((r) => r.tag === "script" && r.attr === "src").map((r) => r.url);
const sheets = refs.filter((r) => r.tag === "link" && r.attr === "href").map((r) => r.url);
if (scripts.length < 14) fail(`index.html：只找到 ${scripts.length} 个 <script src>`);

// ---- JS 语法 -------------------------------------------------------------------------------------------------
const jsFiles = files.filter((name) => name.endsWith(".js"));
for (const name of jsFiles) {
  const run = spawnSync(process.execPath, ["--check", join(web, name)], { encoding: "utf8" });
  if (run.status !== 0) fail(`node --check ${name}: ${(run.stderr || run.stdout).trim()}`);
}

// ---- JS 中的资源链接 ----------------------------------------------------------------------------------------
const knownAssets = files.filter((name) => /\.(svg|css|js|png|jpe?g|gif|ico|webp|woff2?|html|LICENSE)$/.test(name));
for (const name of jsFiles) {
  const source = readFileSync(join(web, name), "utf8");
  // 形如 "/splash.svg" 的字面量（非 /api/...）
  for (const m of source.matchAll(/(["'`])(\/(?!api\/)[A-Za-z0-9_./-]+\.(?:svg|css|js|html|png|jpe?g|gif|ico|webp|woff2?))\1/g)) {
    if (!insideWeb(m[2])) fail(`${name}：引用了资源 ${m[2]} —— wwwroot 中没有这个文件`);
  }
  // шаблон `/logo-on-${theme}.svg` проверяем по конкретным темам
  if (source.includes("/logo-on-${theme}.svg")) {
    for (const theme of ["light", "dark"]) {
      if (!insideWeb(`/logo-on-${theme}.svg`)) fail(`${name}：没有 /logo-on-${theme}.svg`);
    }
  }
  // относительные ссылки на файлы wwwroot (например "splash.svg" без ведущего слэша)
  for (const asset of knownAssets) {
    const escaped = asset.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    const re = new RegExp(`(["'\`])${escaped}\\1`);
    if (re.test(source)) fail(`${name}：相对链接 "${asset}"（应为 "/${asset}"）`);
  }
  // пути, характерные для Python-сервера
  for (const m of source.matchAll(/(["'`])(\/(?:static|web|src)\/[^"'`]*)\1/g)) {
    fail(`${name}：Python 服务器的路径 ${m[2]}`);
  }
  if (/["'`]file:\/\//.test(source)) fail(`${name}：file:// 字面量`);
}

// ---- CSS url(...) -------------------------------------------------------------------------------------------------
for (const name of files.filter((f) => f.endsWith(".css"))) {
  const source = readFileSync(join(web, name), "utf8");
  for (const m of source.matchAll(/url\(\s*(?:"([^"]*)"|'([^']*)'|([^)"']+))\s*\)/g)) {
    const url = (m[1] ?? m[2] ?? m[3] ?? "").trim();
    if (!url || /^(data:|#|https?:)/.test(url)) continue;
    if (!insideWeb(url.startsWith("/") ? url : "/" + url)) fail(`${name}：url(${url}) —— wwwroot 中没有这个文件`);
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
  console.log(`\n/api 路径（${api.size}）：`);
  for (const path of [...api.keys()].sort()) console.log(`  ${path}  [${[...api.get(path)].sort().join(", ")}]`);
}

// ---- итог ---------------------------------------------------------------------------------------------------------
console.log(`\nwwwroot：${files.length} 个文件（${jsFiles.length} 个 .js、${sheets.length} 个 .css、`
  + `index.html 中 ${scripts.length} 个 <script>）`);
console.log(`index.html 中的资源引用：${refs.length}；/api 路径：${api.size}`);
if (errors.length) {
  console.error(`\n错误（${errors.length}）：`);
  for (const message of errors) console.error("  - " + message);
  process.exit(1);
}
console.log("检查通过");
