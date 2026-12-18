# Freehand.Preview

[English](README.md) | **中文**

`html_preview.py` 的移植：`HtmlPreviews` 在第一次调用 `Url(path)` 时于 `127.0.0.1:0` 启动回环 HTTP 服务器，为该文件所在目录发放随机授权，并且只提供该目录下允许类型的静态文件（最多 30 MB、无隐藏路径段、校验 `Host`、CSP 为不含 `allow-same-origin` 的 `sandbox allow-scripts`、`Access-Control-Allow-Origin: *`、`Cache-Control: no-store`、`X-Content-Type-Options: nosniff`、`Referrer-Policy: no-referrer`）。授权的发放与文件 API 仍由 Web 后端负责。`Freehand.Web` 已用该库提供 `preview_url`；ACP 尚未接入。
