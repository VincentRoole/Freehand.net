// 一次性地址令牌，仅为当前源保留。Cookie 的作用域是主机级别，而非端口级别，因此
// 本机上的其他服务会收到该令牌；令牌绝不能成为环境默认凭据。页面会将其从地址中移除，
// 并通过 Authorization 头部发送。浏览器自行加载的 URL（图片、PDF、EventSource、UI
// 引导程序）获得的是短时效的路径级票据，绝不会是会话令牌。
(() => {
  "use strict";
  const KEY = "freehandAuthToken";
  const params = new URLSearchParams(location.search);
  const given = params.get("token");
  const stored = () => {
    try { return localStorage.getItem(KEY) || sessionStorage.getItem(KEY) || ""; } catch { return ""; }
  };
  if (given) {
    try { localStorage.setItem(KEY, given); } catch { /* 存储被拒绝：保留在内存中 */ }
    try { sessionStorage.setItem(KEY, given); } catch { /* 存储被拒绝：保留在内存中 */ }
    params.delete("token");
    const query = params.toString();
    history.replaceState(null, "", location.pathname + (query ? `?${query}` : "") + location.hash);
  }
  const token = given || stored();
  window.freehandAuthHeaders = () => ({ Authorization: `Bearer ${token}` });
  // state.js 需要在 app.js 读取之前获取已保存的 UI 状态。一次阻塞的本地 ticket 请求保持了这一顺序
  // 并且避免把会话令牌放到脚本 URL 中。
  if (token) {
    try {
      const request = new XMLHttpRequest();
      request.open("GET", "/api/ticket?scope=" + encodeURIComponent("/api/workbench/bootstrap.js"), false);
      request.setRequestHeader("Authorization", `Bearer ${token}`);
      request.send();
      const ticket = request.status === 200 ? (JSON.parse(request.responseText || "{}").ticket || "") : "";
      if (ticket) {
        document.write(`<script src="/api/workbench/bootstrap.js?ticket=${encodeURIComponent(ticket)}"><\/script>`);
      }
    } catch { /* 即使没有恢复的 UI 状态，页面也能正常工作 */ }
  }
})();
