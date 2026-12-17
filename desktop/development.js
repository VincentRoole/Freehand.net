// Запуску из исходников нужны текущие файлы страницы, даже пока старый сервис держит ход или терминал.
const fs = require("node:fs");
const path = require("node:path");
const installed = new WeakSet();
const types = { ".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8", ".svg": "image/svg+xml" };

function install(session, root, origin) {
  if (installed.has(session) || !fs.existsSync(path.join(root, "index.html"))) return;
  const files = new Map(fs.readdirSync(root, { withFileTypes: true })
    .filter((entry) => entry.isFile() && types[path.extname(entry.name)])
    .map(({ name }) => [name === "index.html" ? "/" : `/${name}`, path.join(root, name)]));
  session.protocol.handle("http", async (request) => {
    // Аутентификация, перенаправления, поток API и заголовки безопасности остаются за сервисом.
    const response = await session.fetch(request, { bypassCustomProtocolHandlers: true });
    const url = new URL(request.url);
    const file = url.origin === origin() && request.method === "GET" ? files.get(url.pathname) : null;
    // 404 приходит после проверки входа сервисом: сервис старше файла, добавленного в страницу позже.
    const added = response.status === 404 && url.pathname !== "/";
    if (!file || (response.status !== 200 && !added)) return response;
    let body = await fs.promises.readFile(file);
    if (url.pathname === "/") {
      // сервис ставит выбранную тему на страницу (server.themed); страница с диска её сохраняет
      const theme = (await response.text()).match(/^<html[^>]*\sdata-theme="(light|dark)"/m)?.[1];
      if (theme) body = Buffer.from(String(body).replace("<html", `<html data-theme="${theme}"`));
    } else await response.body?.cancel();
    const headers = new Headers(response.headers);
    for (const key of ["content-length", "content-encoding", "etag", "last-modified"]) headers.delete(key);
    headers.set("content-type", types[path.extname(file)]);
    headers.set("cache-control", "no-store");
    if (added) headers.delete("content-security-policy");  // the 404's policy is for an error page, not this file
    return new Response(body, { status: 200, headers });
  });
  installed.add(session);
}

module.exports = { install };
