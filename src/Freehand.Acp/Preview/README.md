# Freehand.Preview

Перенос `html_preview.py`: `HtmlPreviews` поднимает loopback-сервер на `127.0.0.1:0` по первому `Url(path)`,
выдаёт случайный грант на каталог файла и отдаёт только статические файлы разрешённых типов из этого каталога
(максимум 30 МБ, без скрытых сегментов, с проверкой `Host`, CSP `sandbox allow-scripts` без `allow-same-origin`,
`Access-Control-Allow-Origin: *`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`,
`Referrer-Policy: no-referrer`). Выдача грантов и файловые API приложения остаются за Web-бэкендом.
