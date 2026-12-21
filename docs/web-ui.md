# Browser interface (`freehand-web`)

[English](web-ui.md) | [中文](zh/web-ui.md)

`src/Freehand.Web` is a port of the original `src/freehand/server.py` to ASP.NET Core (Kestrel) with the original
page in `src/Freehand.Web/wwwroot` (a copy of `src/freehand/web/` with no changes). The page is the same for the
browser and the Electron shell in `desktop/`. The UI is for a person: it adds no tools to the model and does not
change the conversation context.

## Launch

```powershell
dotnet run --project src/Freehand.Web
# or the built executable:
src/Freehand.Web/bin/Debug/net11.0/freehand-web [--port <port>] [--cwd <dir>] [--static-root <dir>] [--daemon]
```

- `--port` (`-p`): port on `127.0.0.1`; `0` or omitted — a free port.
- `--cwd` (`-C`): startup directory (default folder for new sessions and project lookup).
- `--static-root`: page directory; by default `wwwroot` next to the program or upward to `src/Freehand.Web/wwwroot/`.
- `--daemon`: background mode for the desktop shell — writes the address and token to `~/.freehand/web.json`
  (0600 on Unix), counts as idle when there are no sessions/terminals, exits after the idle timeout
  (`FREEHAND_WEB_IDLE_S`, default 600 s), and accepts a build id so a stale server of an older build is replaced.
- `-h`, `--help`: help.

The server prints the address with a one-time token:

```text
Freehand web is running: http://127.0.0.1:<port>/?token=<token>
Press Ctrl+C to stop.
```

Open the address in a browser. `Ctrl+C` or `POST /api/shutdown` (Bearer token; `409` while a task is running)
stops the server. Settings, sessions, keys and folder trust live in `FREEHAND_HOME` (default `~/.freehand`) in the
original layout: `config.json`, `auth.json` (`api_keys`, ChatGPT accounts), `sessions/<id>/...`, `workspaces/`,
`trash/`, `skills/`, `workbench-ui.json`, `web.json` (daemon mode only).

`freehand-agents web --background` reuses a running `freehand-web` of the same build or starts one through
`WebDaemon.EnsureAsync` and prints its address (JSON); `freehand-web --daemon` is the server process it launches.
The Electron desktop shell still starts `freehand-web --port 0 --cwd <folder>` in the foreground and manages that
process itself.

## Server access and security

- Listens on `127.0.0.1` only; no `Server` header.
- Every request checks `Host` (`127.0.0.1:<port>` or `localhost:<port>`) and, when present, `Origin`; a foreign
  `Origin`/`Host` gets 403.
- Mutating requests are `POST` with `Content-Type: application/json` and `Authorization: Bearer <token>`.
- `GET` of the page with a wrong `?token=` gets 403; without a token only the login page (`index.html` checks
  the token in `auth.js`) is served.
- Short-lived tickets (`GET /api/ticket?scope=…`, default 1800 s; scope `/api/workbench/bootstrap.js` or
  `/api/sessions/<id>/`, then only `images`, `queued-images`, `file`, `pdf`, `events`) are issued for images, PDFs,
  files, the event stream and `bootstrap.js`.
- Request body up to 64 MB; response headers `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`,
  `Referrer-Policy: no-referrer`; the page CSP is `default-src 'self'; img-src 'self' data: blob:
  https://www.google.com https://*.gstatic.com; frame-src 'self' blob: http://localhost:* http://127.0.0.1:*;
  frame-ancestors 'none'`.
- Files served as attachments/PDF/images get an additional `Content-Security-Policy: sandbox` (for PDFs:
  `sandbox; frame-ancestors 'self'`).
- The page theme (`web_theme`) is inserted into `<html … data-theme="…">` when `/` is served.

See [security.md](security.md) for the threat model.

## What the page and server can do

The page matches the original frontend: sidebar (New conversation, Quick switcher `Cmd/Ctrl-K`, Activity with
separate running/review badges and manual "Mark as unread", Pinned, Conversations, Projects, session/content
search, archived), session header with workspace overview and sidebar, conversation feed with streaming output
over SSE and an opening snapshot that carries `said`+`seq` so nothing between the page load and the event stream
is lost or doubled (official #856), collapsed model "work" with bash steps and descriptions,
composer (Enter — send/steer, `Cmd/Ctrl-Enter` — queue, Shift+Enter — newline), queue and message recall,
attachments (up to 8 images PNG/JPEG/GIF/WebP, 20 MB input, 4 MB send budget, client-side optimisation), local
file links, a model picker that browses one connection at a time with per-connection favourites, settings (General, Appearance, Shortcuts, Models, Context,
MCP, Skills, Usage, Workspaces, Trash, Advanced, About/Service health), workbench panel (Files, Changes, Git,
Terminal, Preview), text/code/Markdown/image/PDF viewer, a Preview tab with an iframe to a local site typed by a
person (CSP allows `frame-src http://localhost:* http://127.0.0.1:*`; this is separate from `Freehand.Preview`),
conversation export, trash, "No project" folders (`~/.freehand/workspaces/<id>`), project scripts, skills, Git
actions from the panel (stage/unstage/discard, commit, commit-push, push with `expect` check, pull, fetch, branches,
worktree, stash, remote, PR, merge-back), CSV preview (up to 2 MB, 1000×100), search, `@` files, `/init`,
`/review`, user commands and skills.

API (all routes require the token; summary):

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/ping` | `build`, `version`, `busy`, `pid` |
| GET | `/api/state` | overview: projects, sessions, pinned, new-session settings, theme |
| GET | `/api/models`, `/api/settings`, `/api/commands`, `/api/archived`, `/api/search`, `/api/files` | lists, settings, commands, archive, search, files |
| GET | `/api/sessions/{id}` | state, history (the whole conversation), asset ticket; `?history=recent` / `?history=sent&before=` page it (see below) |
| GET | `/api/sessions/{id}/events` | SSE stream (`hello`, missed events via `Last-Event-ID`/`after`, ping) |
| GET | `/api/sessions/{id}/context`, `/changes`, `/rewind-preview`, `/export`, `/models`, `/file-info`, `/file-preview`, `/download`, `/file`, `/pdf`, `/images/{name}`, `/queued-images/{name}` | context, diff/snapshots, export, files, PDF, images |
| POST | `/api/sessions`, `/api/sessions/{id}/{message,shell,config,title,flag,branch,delete,interrupt,unqueue,suggestion,file-action}` | create session, turn/queue, shell command, settings, branching, suggestion, etc. |
| GET/POST | `/api/settings`, `/api/trust`, `/api/projects`, `/api/login`, `/api/provider`, `/api/logout`, `/api/mcp`, `/api/shutdown` | settings, trust, projects, sign-in, provider, logout, MCP servers, stop |
| GET | `/api/workbench/{state,health,trash,workspaces,usage,tasks,limits,model-metadata,advanced,skills,connections,git-summary,scripts,files,git,git-commit,git-diff,terminals,csv}` | read workbench data |
| POST | `/api/workbench/{connection-models,connection,state,restore,cleanup,purge,endpoint-key,advanced,skill,repair-config,scripts,terminal,open-folder,editor,save-as,promote,git,limits-install}` | workbench actions |
| GET/POST | `/api/model-icons/<slug>.svg`, `/api/model-icons` | model icons from `Freehand.Catalog` |
| GET | `/api/mcp/{name}/tools` | tools of a configured MCP server (discovery) |

### Session history paging

A long conversation is no longer sent whole when it is opened (official #780). The server keeps a per-session
`HistoryIndex` (`src/Freehand.Web/HistoryIndex.cs`) of `log/journal.jsonl`: the turn boundaries, a small parsed tail
and the file state. Appends extend it without reading the old prefix again; a rewritten or replaced journal is indexed
from the start; a last line that is still being written is never cached as a boundary.

- `GET /api/sessions/{id}?history=recent` → `{state, history, previews, older, asset_ticket, asset_ticket_expires_in}`.
  `history` is the most recent page: at most 32 turns, 420 journal lines or 512 KB, ending at the file's end and
  starting at a visible question, so a queued message stays with its work (one oversized turn is sent whole).
  `previews` is `[{text, at}]` for every turn before the page; `older` is the cursor `"<turn>:<offset>"` of the page's
  first turn, or `null` when the conversation is already whole.
- `GET /api/sessions/{id}?history=recent&before=<older>` → only the page `{history, previews: [], older}`: the
  next block of earlier turns. The page inserts it above what is shown with a "Load earlier messages" button,
  keeps the reader's position, and the timeline rail and in-page search load whatever pages they need.
- `GET /api/sessions/{id}?history=sent&before=<older>` → `{sent, older}`: the person's messages of that block
  (including queued ones), for ↑ in the composer. `history=sent` without a cursor is `400`.
- A cursor that does not match the index — the conversation was rewound, or the journal rewritten — is `409`
  with code `history_changed` ("Conversation changed. Reopen it to see earlier messages."); a malformed cursor is
  `400` ("Invalid history cursor."). Without `history` the route still returns the whole history.

## Features and limitations

- **Integrated terminal**: `POST /api/workbench/terminal` with `action: "start"` opens a ConPTY (Windows) or
  `pty` (Unix) shell for the session's folder (optional starting command, up to 12 terminals per process; input,
  resize and close actions); `GET /api/workbench/terminals` lists them. `hooks` and `bash` still run their own
  commands; the terminal is an interactive session shell.
- **File snapshots**: per-turn snapshots in `Freehand.Workbench.Snapshots`; `changes` and `rewind-preview` show
  pending/rewind changes, and the `restore`/`undo`/`rewind` actions restore files. Branching (`branch`) copies
  snapshot files when they exist. Snapshots do not cover `.gitignore`, files over 1 MB, dependencies/caches or
  work outside the working directory (see [security.md](security.md)).
- **Next-question suggestion**: `/api/sessions/{id}/suggestion` runs only when the session setting
  `next_question` is `true`; otherwise it answers `status: "disabled"`. New sessions default to `next_question:
  false`.
- **Sign-in and providers**: `/api/login` supports `chatgpt`, `copilot` (first consent to plaintext storage, then
  the device code; `POST` with `allow_plaintext: true` confirms consent), `google`/`vertex`/`vertex-claude`
  (loopback OAuth, ADC file) and API keys; `logout` for `copilot` removes the runtime sign-in.
  `WebHub.ResolveChatClient` creates an Anthropic client for `anthropic`, a Copilot client for `copilot`, Google
  Vertex clients (Gemini Chat Completions / Claude Messages with an ADC token) for `auth: google`, Responses for
  `openai-responses` and Chat Completions for the rest. Connection presets include `copilot`, `vertex` and
  `vertex-claude` with `places`/`address`/`signin`; Vertex model discovery is not performed (the model ID is
  entered manually), Copilot takes the model list from the official runtime.
- **Plan limits**: `GET /api/workbench/limits` reads ChatGPT plan usage (Codex app-server RPC, cached);
  `limits-install` installs the Codex CLI via npm.
- **MCP**: server settings in Settings and `/api/mcp` work, and `GET /api/mcp/{name}/tools` returns the tool list.
- **Advanced settings**: `request_extra`, `service_tier`, `max_output_tokens`, `compaction`, retry keys,
  `stream_idle_timeout_ms`, `unbounded_connection_retries`, `image_max_bytes`, `model_options`,
  `shell_environment_policy` (validated with the core's rules) and `sandbox` are stored in `~/.freehand/config.json`;
  new sessions copy the per-session keys into their `config.json`, where the core applies them
  (`shell_environment_policy` and `sandbox` are read from the home config).
  Live changes during a chat are supported for `model`, `reasoning_effort`, `progress_updates`, `next_question`.
- **UI state**: `POST /api/workbench/state` writes `<FREEHAND_HOME>/workbench-ui.json` (not SQLite
  `workbench.sqlite3` as in the original); `client`/`seq` are validated, but revisions are not ordered (the last
  write wins).
- **Page previews**: the Preview tab is an iframe to a person-supplied local URL; `Freehand.Preview` loopback
  previews are served by the web API (`preview_url` in file-info results) for eligible files.

## Verification

```powershell
node scripts/check-web.mjs          # static check of wwwroot and node --check for every page .js
dotnet test Freehand.slnx           # all tests, including WebServerTests
```

`WebServerTests` start a real server on `127.0.0.1` with a free port, a fake `IChatClient` and a temporary
`FREEHAND_HOME`: static files and token, tickets, `ping`, trust and a session with SSE, queue/interrupt, workbench
(files, Git, scripts, skills, state), images/files/PDF, settings/models/trash. `SessionHistoryTests` check the
history paging against the whole journal (queued messages, images, a rewind, `400`/`409`, the incremental index,
an oversized turn and a half-written last line) — the scenarios of the original `tests/test_session_history.py`.
Browser end-to-end tests of the original (Chrome) are not part of this port; `desktop/` checks the same protocol
via `/api/ping`, `/api/shutdown`, `/api/workbench/state`.
