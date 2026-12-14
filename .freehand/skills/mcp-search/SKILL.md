---
name: mcp-search
description: "Автономный веб-поиск, новости, медиа и чтение веб-страниц в Markdown через собственный сервер mcp-search (Rust + SearXNG)."
category: "web"
tags: ["search", "mcp-search", "searxng", "markdown", "fetch", "research"]
chain: ["mcp_web_search", "mcp_fetch_page", "mcp_search_and_read"]
entrypoint: "mcp_search_and_read(query)"
---

# Навык: Автономный поиск и чтение страниц через `mcp-search`

Используй этот навык, когда нужно быстро найти информацию в интернете и сразу прочитать содержимое найденных страниц в чистом Markdown.

## Выбор инструмента

- **`mcp_search_and_read(query, readTop=3, maxCharsPerPage=6000, language, timeRange)`** — основной комбо-инструмент: за один вызов ищет в сети и параллельно скачивает top-N страниц в Markdown. Используй его по умолчанию для исследовательских задач.
- **`mcp_web_search(query, limit=10, page=1, language, timeRange, safesearch, category)`** — когда нужен только список ссылок, ответов и сниппетов (`category`: `web`, `news`, `images`, `videos`, `it`, `science`).
- **`mcp_fetch_page(url, maxChars=12000)`** — когда уже есть конкретный URL и нужно прочитать его содержимое в Markdown.
- **`mcp_news_search` / `mcp_image_search` / `mcp_video_search`** — специализированный поиск новостей, изображений и видео (`timeRange`: `day`, `month`, `year`).

## Настройка ключа и адреса

Если инструменты `mcp_*` недоступны или возвращают HTTP 401/403, укажи в `appsettings.Local.json` (`Freehand:McpProviders:mcp-search`): `Enabled: true`, `BaseUrl` (адрес сервера, например `https://search.example.com`) и `ApiKey` (или переменные окружения `MCP_SEARCH_API_KEY`, `MCP_SEARCH_BASE_URL`).
