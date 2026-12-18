# Freehand.Preview

**English** | [中文](README.zh.md)

A port of `html_preview.py`: `HtmlPreviews` starts a loopback HTTP server on `127.0.0.1:0` at the first
`Url(path)`, issues a random grant for the file's directory and serves only static files of allowed types from
that directory (at most 30 MB, no hidden segments, `Host` check, CSP `sandbox allow-scripts` without
`allow-same-origin`, `Access-Control-Allow-Origin: *`, `Cache-Control: no-store`,
`X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`). Grant issuance and the application's file APIs
remain with the web backend. `Freehand.Web` uses this library for `preview_url`; ACP does not expose it yet.
