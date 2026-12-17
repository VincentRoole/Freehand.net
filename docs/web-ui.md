# Браузерный интерфейс (`freehand-web`)

`src/Freehand.Web` — перенос сервера `src/freehand/server.py` на ASP.NET Core (Kestrel) с оригинальной страницей
из `src/Freehand.Web/wwwroot` (перенос `src/freehand/web/` без изменений). Страница одна и та же для браузера и
настольной оболочки `desktop/`. Интерфейс для человека: он не добавляет модели инструментов и не меняет контекст
разговора.

## Запуск

```powershell
dotnet run --project src/Freehand.Web
# или собранный файл:
src/Freehand.Web/bin/Debug/net11.0/freehand-web [--port <порт>] [--cwd <каталог>] [--static-root <каталог>]
```

- `--port` (`-p`): порт на `127.0.0.1`; `0` или не задан — свободный порт.
- `--cwd` (`-C`): рабочий каталог запуска (папка по умолчанию для новых сессий и поиска проекта).
- `--static-root`: каталог страницы; по умолчанию ищется `wwwroot` рядом с программой и вверх по дереву до
  `src/Freehand.Web/wwwroot/`.
- `-h`, `--help`: справка.

Сервер печатает адрес с одноразовым токеном:

```text
Freehand web is running: http://127.0.0.1:<порт>/?token=<токен>
Press Ctrl+C to stop.
```

Откройте адрес в браузере. `Ctrl+C` или `POST /api/shutdown` (с Bearer-токеном; при идущей задаче — 409) останавливает
сервер. Настройки, сессии, ключи и доверие к папкам — в `FREEHAND_HOME` (по умолчанию `~/.freehand`), в раскладке
оригинала: `config.json`, `auth.json` (`api_keys`), `sessions/<id>/{session.json,config.json,context.json,...}`,
`workspaces/`, `trash/`, `skills/`, `workbench-ui.json`.

> Фонового режима (`freehand web --background`, `~/.freehand/web.json`, автозавершение по простою, `stale` в
> `/api/ping`) у `freehand-web` нет. Процессом владеет тот, кто его запустил: браузерный запуск — терминал,
> настольное приложение — `desktop/main.js` (оно само останавливает сервер при выходе и перезапускает его при
> сбое).

## Доступ и безопасность сервера

- Слушает только `127.0.0.1`; заголовок `Server` не отправляется.
- Каждый запрос проверяет `Host` (`127.0.0.1:<порт>` или `localhost:<порт>`) и, если он есть, `Origin`; чужой
  `Origin`/`Host` — 403.
- Изменяющие запросы — только `POST` с `Content-Type: application/json` и `Authorization: Bearer <токен>`.
- `GET` страницы с неверным `?token=` — 403; без токена отдаётся только сама страница входа (`index.html`
  проверяет токен в `auth.js`).
- Для `GET` картинок, PDF, файлов, потока событий и `bootstrap.js` выдаются короткоживущие билеты
  (`GET /api/ticket?scope=…`, по умолчанию 1800 с; область — `/api/workbench/bootstrap.js` или
  `/api/sessions/<id>/`, а внутри неё только `images`, `queued-images`, `file`, `pdf`, `events`).
- Тело запроса — до 64 МБ; заголовки ответов: `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`,
  `Referrer-Policy: no-referrer`; у страницы CSP `default-src 'self'; img-src 'self' data: blob:
  https://www.google.com https://*.gstatic.com; frame-src 'self' blob: http://localhost:* http://127.0.0.1:*;
  frame-ancestors 'none'`.
- Файлы, отдаваемые как вложения/PDF/картинки, дополнительно получают `Content-Security-Policy: sandbox` (у PDF —
  `sandbox; frame-ancestors 'self'`).
- Тема страницы (`web_theme`) подставляется в `<html … data-theme="…">` при отдаче `/`.

Подробнее о модели угроз — [security.md](security.md).

## Что умеет страница и сервер

Совпадает с оригинальным фронтендом: боковая панель (New conversation, Quick switcher `Cmd/Ctrl-K`, Activity,
Pinned, Conversations, Projects, поиск по сессиям и содержимому, архивированные), заголовок с меню сессии,
обзором рабочей области и боковой панелью, лента разговора с потоковым выводом (SSE), свёрнутая «работа»
модели со шагами bash и их описаниями, композер (Enter — отправить/подсказать ход, `Cmd/Ctrl-Enter` — очередь,
Shift+Enter — новая строка), очередь и отзыв сообщений, вложения (до 8 картинок PNG/JPEG/GIF/WebP, вход до
20 МБ, бюджет отправки 4 МБ, оптимизация на клиенте), ссылки на локальные файлы, выбор модели с любимыми и
недавними, настройки (General, Appearance, Shortcuts, Models, Context, MCP, Skills, Usage, Workspaces, Trash,
Advanced, About/Service health), рабочая панель (Files, Changes, Git, Terminal, Preview), просмотр текста/кода/
Markdown/картинок/PDF, вкладка Preview с iframe на локальный сайт, адрес которого вводит человек (CSP
разрешает `frame-src http://localhost:* http://127.0.0.1:*`; это не `Freehand.Preview`), экспорт диалога,
корзина, рабочие каталоги «No project» (`~/.freehand/workspaces/<id>`), проектные скрипты, навыки, Git-операции
из панели (stage/unstage/discard, commit, commit-push, push с проверкой `expect`, pull, fetch, ветки, worktree,
stash, remote, PR, merge-back), CSV-превью (до 2 МБ, 1000×100), поиск, `@`-файлы, команды `/init`, `/review`,
пользовательские команды и навыки.

API (все маршруты под токеном; кратко):

| Метод | Маршрут | Назначение |
|---|---|---|
| GET | `/api/ping` | `build`, `version`, `busy`, `pid` |
| GET | `/api/state` | обзор: проекты, сессии, закреплённые, настройки новой сессии, тема |
| GET | `/api/models`, `/api/settings`, `/api/commands`, `/api/archived`, `/api/search`, `/api/files` | списки, настройки, команды, архив, поиск, файлы |
| GET | `/api/sessions/{id}` | состояние, история, билет ассетов |
| GET | `/api/sessions/{id}/events` | SSE-поток (`hello`, пропущенные события по `Last-Event-ID`/`after`, пинг) |
| GET | `/api/sessions/{id}/context`, `/changes`, `/rewind-preview`, `/export`, `/models`, `/file-info`, `/file-preview`, `/download`, `/file`, `/pdf`, `/images/{name}`, `/queued-images/{name}` | контекст, diff/снимки, экспорт, файлы, PDF, картинки |
| POST | `/api/sessions`, `/api/sessions/{id}/{message,shell,config,title,flag,branch,delete,interrupt,unqueue,suggestion,file-action}` | создание сессии, ход/очередь, команда оболочки, настройки, ветвление и т.д. |
| GET/POST | `/api/settings`, `/api/trust`, `/api/projects`, `/api/login`, `/api/provider`, `/api/logout`, `/api/mcp`, `/api/shutdown` | настройки, доверие, проекты, ключи, MCP, остановка |
| GET | `/api/workbench/{state,health,trash,workspaces,usage,tasks,limits,model-metadata,advanced,skills,connections,git-summary,scripts,files,git,git-commit,git-diff,terminals,csv}` | чтение рабочей панели |
| POST | `/api/workbench/{connection-models,connection,state,restore,cleanup,purge,endpoint-key,advanced,skill,repair-config,scripts,terminal,open-folder,editor,save-as,promote,git}` | действия панели |
| GET/POST | `/api/model-icons/<slug>.svg`, `/api/model-icons` | иконки моделей из `Freehand.Catalog` |
| GET | `/api/mcp/{name}/tools` | 502: обнаружение инструментов MCP в веб-сервисе не реализовано |

## Отличия и ограничения порта

- **Встроенного терминала нет**: `POST /api/workbench/terminal` с `action=start` отвечает ошибкой («Integrated
  terminals are not available…»), `GET /api/workbench/terminals` всегда возвращает пустой список.
- **Снимков файлов нет**: `changes` и `rewind-preview` возвращают пустой список и пометку
  `File checkpoints are not available in Freehand.NET.`; `revert-files`, `put-back`, `undo`, `rewind`
  отклоняются. Ветвление разговора (`branch`) работает и копирует файлы снимков, если они есть.
- **Подсказка следующего сообщения выключена**: `/api/sessions/{id}/suggestion` отвечает `status: "disabled"`.
- **Вход и провайдеры**: `/api/login` поддерживает `chatgpt`, `copilot` (сначала согласие на файл вместо
  связки ключей, затем код устройства; `POST` с `allow_plaintext: true` подтверждает согласие),
  `google`/`vertex` (loopback OAuth, ADC-файл) и ключи API; `logout` для `copilot` удаляет вход runtime.
  `WebHub.ResolveChatClient` создаёт Anthropic-клиент для `anthropic`, Copilot-клиент для `copilot`,
  Google Vertex-клиенты (Gemini Chat Completions / Claude Messages с токеном ADC) при `auth: google`,
  Responses — для `openai-responses` и Chat Completions для остальных. Пресеты подключений включают
  `copilot`, `vertex` и `vertex-claude` с `places`/`address`/`signin`; обнаружение моделей Vertex не
  выполняет (ID модели вводится вручную), а для Copilot берёт список у официального runtime.
  `limits-install` по-прежнему отвечает «not available».
- **MCP**: настройка серверов в Settings и `/api/mcp` работает, но список инструментов сервера через
  `/api/mcp/{name}/tools` не отдаётся (502).
- **Часть настроек Advanced сохраняется, но Web-сессией не применяется**: `model_options`, `request_extra`,
  `service_tier`, `shell_environment_policy`, `retry_budget_s`, `unbounded_connection_retries`,
  `stream_idle_timeout_ms`, `compaction` (в `AgentOptions` Web-контроллера передаются таймаут, окно контекста,
  рассуждения, память; `Compaction` — нет).
- **Состояние интерфейса**: `POST /api/workbench/state` пишет `<FREEHAND_HOME>/workbench-ui.json` (а не SQLite
  `workbench.sqlite3`, как оригинал); `client`/`seq` проверяются на корректность, но ревизии не упорядочиваются
  (побеждает последняя запись).

## Проверка

```powershell
node scripts/check-web.mjs          # статика wwwroot и node --check всех .js страницы
dotnet test Freehand.slnx      # все тесты, включая WebServerTests
```

`WebServerTests` поднимают настоящий сервер на `127.0.0.1` со свободным портом, подставным `IChatClient` и
временным `FREEHAND_HOME`: статика и токен, билеты, `ping`, доверие и сессия с SSE, очередь/прерывание,
workbench (файлы, Git, скрипты, навыки, состояние), картинки/файлы/PDF, настройки/модели/корзина. Сквозные
браузерные тесты оригинала (Chrome) в репозиторий порта не переносились; `desktop/` проверяет тот же протокол
через `/api/ping`, `/api/shutdown`, `/api/workbench/state`.
