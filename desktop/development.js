// 从源码运行需要页面的当前文件，即使旧服务仍在处理请求或终端占用中。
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
    // 身份验证、重定向、API 流程和安全响应头仍由服务负责。
    const response = await session.fetch(request, { bypassCustomProtocolHandlers: true });
    const url = new URL(request.url);
    const file = url.origin === origin() && request.method === "GET" ? files.get(url.pathname) : null;
    // 404 是在服务检查登录之后出现的：服务比后来才添加到页面中的文件更早。
    const added = response.status === 404 && url.pathname !== "/";
    if (!file || (response.status !== 200 && !added)) return response;
    let body = await fs.promises.readFile(file);
    if (url.pathname === "/") {
      // 服务会把所选主题应用到页面（server.themed）；从磁盘加载的页面会将其保存下来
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
