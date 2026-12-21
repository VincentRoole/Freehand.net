# Freehand.NET vs. original FreeHand — parity report

[English](parity-report.md) | [中文](zh/parity-report.md)

State of the port as of 2026-12-21 (`master`). The original is only read as a reference (`microsoft/FreeHand`,
Python); paths below are relative to the roots of the two repositories. Ratings:

- **aligned** — the port behaves like the original (or only differs in things nobody observes);
- **deliberately different** — Windows/.NET/`IChatClient`/C# server choices;
- **still behind** — a gap visible to the model or to a person;
- **not applicable** — the subsystem is outside the port.

The first parity report (rollback, retries, compaction, cache, reasoning "not implemented") is obsolete: the core,
providers and interfaces now cover those areas.

## Summary

- **Core (`Freehand.Core`)** closes almost all gaps of the first report: `context.last_good.json` rollback,
  tool-call/result pair repair, HTTP/stream retries with `Retry-After`, context compaction (threshold, window edge,
  overflow with `context_full`), `max_turns`/`max_cost_usd`, the status line in `<session>/meta.json`, full command
  output in `log/outputs/`, two-level `MEMORY.md`, `<context>` block with environment, `AGENTS.md`/`CLAUDE.md` and
  the skill catalog, user hooks (`on_session_start`, `pre_bash`, `post_bash`, `post_turn`), empty-reply retries,
  refusal classification (`stopped_refusal`), pricing with cache-write and long-context rates.
- **Session configuration** is read by `Agent` directly from `config.json`: `shell_environment_policy`
  (`inherit`/`ignore_default_excludes`/`exclude`/`include_only`/`allow`/`set`; key-like variables are hidden by
  default — a deliberate deviation, see *Security model*; `FREEHAND_SESSION` is always passed to the shell), `retry_budget_s`,
  `request_max_retries`, `stream_max_retries`, `unbounded_connection_retries`, `stream_idle_timeout_ms`, `stream`
  (streaming is off by default), `keep_reasoning_items`, `parallel_tool_calls`, `prompt_cache_key: false`,
  `image_max_bytes`, `progress_updates`, `compaction`, `pricing_per_token`, `service_tier`, `send_reasoning`,
  `max_output_tokens`, `request_extra`, `accounts`, `reasoning_effort`, `reasoning_summary`, `workdir`,
  `bash_timeout_s`, `tool_output_max_chars`, `context_window`, `status_line`, `trace_dir`;
  `instruction_fallbacks` (official #770) chooses the fallback instruction file of a trusted folder with no
  `AGENTS.md` (default `["CLAUDE.md"]`; plain visible names only).
- **Providers (`Freehand.OpenAI`, `Freehand.Anthropic`, `Freehand.Auth`)** send prompt-cache keys and session
  headers (`prompt_cache_key` in Responses, `x-session-id` in Chat Completions; `prompt_cache_key: false` disables
  both now), cache breakpoints, reasoning effort with default `high` (including `off`/`xhigh`/`max`), return and
  keep reasoning (encrypted reasoning items, signed thinking blocks, `reasoning_content`/`reasoning_details`),
  `service_tier`, `max_output_tokens`, `request_extra`, deployment mapping through `accounts`.
- **Interfaces that use sign-in**: the web UI (`/api/login`) and the Host TUI/CLI (`freehand-agents login`) support
  ChatGPT plan, GitHub Copilot and Google Cloud/Vertex AI; the standalone `freehand` CLI still prints stubs for
  those sign-ins and for `limits`.
- **Web (`Freehand.Web`)** now has the integrated terminal (ConPTY on Windows, `pty` on Unix, up to 12 sessions),
  file snapshots and rewind, next-question suggestions (`next_question`), MCP tool discovery,
  `/api/workbench/limits` and `limits-install`, ChatGPT/Copilot/Google sign-in, loopback HTML previews
  (`preview_url` from `Freehand.Preview`), a background mode (`freehand-web --daemon`, `web.json`, idle exit,
  `stale` in the `web --background`/ensure result; `freehand-agents web --background` reuses or starts it) and the
  session history index with on-demand paging (official #780: `GET /api/sessions/{id}?history=recent|sent&before=`),
  the opening snapshot with `said`+`seq` and stale-replay replacement (official #856: no text is lost or doubled
  between the page load and the event stream), raw-case in-page search across inline tags with re-runs after
  redraws (#848, #853), eased timeline jumps that wheel/key/pointer can interrupt (#871), fold anchoring to a
  visible reply (#858), drafts that follow a new session (#851) with per-key attachment saving (#852), manual
  "Mark as unread" and separate running/review counts in Activity (#868), and `asked_count` (#824: the rewind
  preview and `export.asked_count` count the questions without rebuilding the timeline).
- **ACP (`Freehand.Acp`)** implements the protocol surface (sessions, prompts, cancel, load, images, session-scoped
  MCP over stdio/HTTP, `mcp` bridge). The ACP host creates the core with `stream=false`, so a reply is one
  `agent_message_chunk`; retry/transport events and the `stopped_refusal`/`context_full` statuses are not emitted as
  ACP notifications. `Freehand.Preview` is wired into the web API, not into ACP yet.
- **Test suite and CI**: 716 xUnit v3 tests (713 passed, 3 skipped on Windows — symlink privileges and missing
  `pwsh`). The previously flaky `LimitsTests.RealCodexProcess_SpeaksJsonRpcOverStdio` no longer depends on the
  `cmd.exe` `set /p` pipe quirk (the fake Codex server is a PowerShell script). `.github/workflows/ci.yml` builds,
  runs all tests and both Node checks on `ubuntu-latest` and `windows-latest`.

## Summary table

| Area | Status | Notes |
|---|---|---|
| Agent loop, context file, meter | aligned | rollback, repair, retries, compaction, limits, outputs, status line |
| Memory (`MEMORY.md`), context block, skills | aligned | two levels, `<context>` with env/instructions/skills |
| Shell and environment | aligned / deliberately different | `bash`/`pwsh` detection, process-tree kill, `shell_environment_policy` (key-like variables hidden by default, `allow` hands named ones back, same policy for user hooks), `FREEHAND_SESSION` |
| User hooks and AGENT-HOOKS | aligned / deliberately different | observe-by-default AGENT-HOOKS stubs, user `pre_bash` blocks commands |
| Providers (Chat Completions, Responses, Anthropic) | aligned | prompt cache, reasoning round-trip, `service_tier`, `max_output_tokens`, `request_extra`, `accounts` |
| ChatGPT plan sign-in and limits | aligned in Host and Web; still behind in `freehand` CLI | Codex app-server RPC, usage windows cache; CLI `login chatgpt`/`limits` are stubs |
| GitHub Copilot | aligned (official CLI runtime) | `COPILOT_HOME` storage, trust prompts, model list; not in `freehand` CLI |
| Google Cloud / Vertex AI | aligned / still behind | ADC `authorized_user`/`service_account`, OAuth loopback, Gemini/Claude clients; `external_account`/`impersonated` unsupported |
| `freehand` CLI | deliberately different subset | many subcommands; sign-ins and `limits` not wired to `Freehand.Auth`; model client is Chat Completions only |
| `freehand-agents` TUI | aligned / deliberately different | theme/brand, `/theme`, snapshots, export, stats, Git flow, voice, suggestions; skills complete mid-message and expand on send (#772); a personal status line above the footer (#739); theme detect uses `COLORFGBG` only (no OSC 11/2031 query) |
| Web server and page | aligned / deliberately different | original `wwwroot`, terminal, snapshots, suggestions, MCP discovery, limits, sign-in, daemon, session history index and paging (#780); `workbench-ui.json` has no revision ordering |
| HTML previews (`Freehand.Preview`) | aligned in Web; not applicable to ACP | loopback grants and CSP; web `preview_url` works; ACP does not expose previews |
| ACP | aligned / still behind | full v1 surface and session MCP; non-streaming configuration, no retry/transport events |
| Desktop shell | deliberately different | Electron shell launches `freehand-web --port 0` in the foreground and supervises it; does not use `--daemon`; packaging not exercised |
| Harbor and benchmark runtime | aligned / deliberately different | C# runtime, Python shim; the shim no longer pins flat pricing and reports `cost_usd: null` while the cost is unknown, with `pricing_per_token` as an override (#794, #796); `prompt_cache_key=false` is honored by the core; Docker and linux-x64 publish not verified |
| Security model | aligned / deliberately different | no sandbox by default; opt-in OS write sandbox from Neo (`sandbox: true` / `--sandbox`, `bwrap` on Linux, `sandbox-exec` on macOS, refused on Windows) and key-like variables hidden from commands by default — both deliberate deviations; trust prompts, local-only server; home 0700 and `auth.json`/`web.json` 0600 on Unix, other files follow umask |
| CI and tests | aligned (new) | GitHub Actions on Ubuntu + Windows; flaky Codex fixture fixed |

## Details by area

### 1. Core (`src/Freehand.Core`)

- Session state: `session.json`, `config.json`, `context.json`, `context.last_good.json`, `meta.json`, `prompt.md`,
  `messages.json`, `images/`, `log/outputs/`, `log/journal.jsonl` (Web), `.state/` (session lock,
  `session.lock` with `FileShare.None`).
- Request shaping reads `config.json` keys listed in the summary. The model can edit `context.json`; invalid or
  rejected edits roll back to `context.last_good.json`.
- Compaction uses the original strategy (`compaction.enabled`, `threshold_tokens`, `reserve_tokens`,
  `keep_recent_tokens`, provider/model limits, overflow).
- Streaming: the core supports streaming responses and idle timeouts; `stream` defaults to `false`.
- Hooks: AGENT-HOOKS-0.1 points (observe by default, `Enforce` applies verdicts); `pre_bash` from
  `~/.freehand/config.json` blocks a command before it runs and gives the model `bash: blocked by hook: …`.
- Personal status line (official #739): `UserHooks.StatusLine` parses `status_line` (or the `footer_command`
  alias) from the home `config.json` only; `UserHooks.RunStatusLine` runs it once and returns the first stdout
  line on exit 0 (else nothing); `StatusLineRunner` runs it in the background (never blocks typing), clears the
  line on a non-zero exit, a timeout or empty output, and refreshes every `refresh_s` seconds while idle
  (minimum 1 s, waits while a turn runs).
- `shell_environment_policy` filters the environment of model commands and user hooks; `FREEHAND_SESSION` is added
  for the command. **Deliberately different from the original:** the original inherits everything unless
  `ignore_default_excludes: false` is set; here variables whose names contain `KEY`, `SECRET`, `TOKEN`, `PASSWORD`
  or `CREDENTIAL` are removed by default (as in Neo), `allow` passes named variables back on purpose,
  `ignore_default_excludes: true` restores the original behaviour, and invalid policy values are rejected when the
  file is read instead of silently disabling the filter.

### 2. Providers (`Freehand.OpenAI`, `Freehand.Anthropic`, `Freehand.Auth`)

- Chat Completions: `max_completion_tokens`/vendor-specific field, reasoning effort fields, `service_tier`,
  `request_extra`, `accounts` deployment mapping, `prompt_cache_key` via `x-session-id`.
- Responses API: `session_id` header and body key, `prompt_cache_key: false` disables the key,
  `reasoning.encrypted_content`, reasoning summary, `service_tier`, `max_output_tokens`, `request_extra`.
- Anthropic: Messages API, adaptive thinking, signed/redacted thinking blocks, `cache_control` breakpoints
  (including Anthropic models on OpenRouter), `max_tokens`.
- Sign-in: ChatGPT device/app-server flow, Copilot official CLI runtime (no keyring, file storage under
  `copilot-sdk`), Google ADC + OAuth loopback with PKCE and Vertex AI clients for Gemini and Claude.
- Known gap: Google credential types `external_account` and `impersonated_service_account` are rejected with a
  clear message.

### 3. `freehand` CLI (`src/Freehand.Cli`)

- Subcommands: `login`, `logout`, `status`, `models [--provider] [--sync]`, `check`, `sessions`, `trace`, `skills`,
  `mcp` (`gc` included), `doctor`, `stats`, `update`, `acp`, `web`, `limits`, plus `kv`.
- `models --sync` writes the bundled `Freehand.Catalog` metadata to `~/.freehand/models.json` (no network).
- The CLI project does not reference `Freehand.Auth`: `login chatgpt`, `login copilot`, `login vertex`,
  `login vertex-claude` and `limits` report that they are unavailable; use `freehand-agents` or the web UI.
- The CLI model client is OpenAI Chat Completions (SDK `ChatClient`), including for checking endpoints.

### 4. Host TUI (`src/Freehand.Agents.Host`)

- OpenCode-style TUI with dark/light palettes, brand logo/slogan, `/theme [dark|light|auto]`; automatic theme
  detection reads `COLORFGBG` only (no OSC 11/2031 terminal query), otherwise it follows the default.
- Slash commands, snapshots (`/undo`, `/rewind`), export, stats, Git flow, suggestions (`/suggest`), voice
  (`Alt+D`, `/voice`), MCP manager and trust prompts, skills, connections, `web [--background]`, `kv`, and
  `login`/`logout` for ChatGPT, Copilot, Vertex and Vertex Claude.
- Skills mid-message (official #772): a `/word` at a word boundary inside a message completes skills only
  (`Inputs.Complete` + `Completion.Tab`, already-named skills are not offered again, code in backticks or fences
  is skipped via `UserCommands.Prose`), and sending expands them (`UserCommands.ExpandInline` / `Expand`): each
  named skill gets one "read its SKILL.md" note, the leading `/skill` keeps its arguments, and ordinary messages
  no longer read the skill directories.
- Personal status line (official #739): the console runs the configured command at startup, after each turn and
  on `/model` and `/thinking`; the line is drawn above the footer with ANSI colors kept, OSC sequences stripped
  and clipping to the terminal width; the scroll region yields the extra row while the line is shown.
- `freehand-agents login limits` is still a stub ("Plan usage limits are unavailable…"); use the web UI's limits
  panel/API for ChatGPT plan usage.
- The TUI and interactive plain mode pass `Interactive = true`, so progress updates and the interactive prompt
  apply.

### 5. Web server and UI (`src/Freehand.Web`)

- ASP.NET Core/Kestrel on `127.0.0.1` with the original `wwwroot` page (25 files), token/ticket checks, CSP,
  `Host`/`Origin` checks, SSE events with `Last-Event-ID`.
- Session history (official #780): `HistoryIndex` (`HistoryIndex.cs`) keeps the turn boundaries of `log/journal.jsonl`,
  a parsed tail and the file state per session (`SessionController.HistoryIndex`); appends are parsed incrementally,
  a rewritten or replaced journal is indexed again, a half-written last line is never cached. `GET /api/sessions/{id}
  ?history=recent` returns the newest page (`history`, `previews`, `older`), `&before=<cursor>` the page before it
  (page only), `?history=sent&before=` the inputs of that block for the composer; a stale cursor is `409
  history_changed`, a malformed one `400`; without `history` the whole history is still returned. The page renders
  a page in one `DocumentFragment` (`replay`/`olderFragment`), loads earlier pages on click, on scrolling to the
  top, for the timeline rail and for in-page search (`loadThrough`), and pages ↑ through `history=sent`.
  C# has no `os.path.samestat`: the index recognises "the same file, grown" by length, write time and the last
  1 KB of the previously indexed prefix instead of the inode.
- Workbench: files, Git panel, scripts, skills, CSV preview, per-turn snapshots/rewind, integrated terminal
  (ConPTY on Windows, `pty` on Unix; up to 12), MCP tool discovery (`/api/mcp/{name}/tools`), settings, trash,
  workspaces, usage, tasks, model metadata/icons, connections, advanced settings, state (`workbench-ui.json`).
- Sessions: `SessionStore` copies advanced settings into each new session's `config.json`, where the core applies
  them (`request_extra`, `service_tier`, `max_output_tokens`, `compaction`, retry keys, `stream_idle_timeout_ms`,
  `unbounded_connection_retries`, `shell_environment_policy` via the home config, etc.). Live changes during a
  chat are supported for `model`, `reasoning_effort`, `progress_updates`, `next_question`.
- Sign-in and providers: `/api/login` supports `chatgpt`, `copilot` (plaintext-storage consent required),
  `google`/`vertex`/`vertex-claude` (loopback OAuth) and API keys. `ResolveChatClient` builds Anthropic, Copilot,
  Vertex Gemini/Claude, Responses or Chat Completions clients from the session config.
- Limits: `/api/workbench/limits` reads plan usage (Codex app-server RPC, cached); `limits-install` can install
  the Codex CLI via npm.
- Suggestions: `/api/sessions/{id}/suggestion` works when the session setting `next_question` is enabled
  (`disabled` otherwise).
- Background mode: `freehand-web --daemon` writes `~/.freehand/web.json` (0600), accepts a build id, exits when
  idle; `WebDaemon.EnsureAsync` reuses a live server of the same build or replaces an idle stale one. The desktop
  shell still starts the server in the foreground.
- Opening snapshot (official #856): the first page carries `said` and `seq`; connecting to
  `/api/sessions/{id}/events?after=<seq>` subscribes first and then takes the snapshot, a stale replay (outside
  the ring buffer) is replaced wholesale by the hello snapshot, a buffered one is replayed in order, and events
  at or below the snapshot's `seq` are skipped — nothing between the page load and the stream is lost or doubled.
- Questions count (official #824): `SessionJournal.AskedCount` counts the questions by scanning journal kinds
  (user without `context_only`/`queued`, rewind clamps) with byte-level line splitting; the rewind preview and
  `asked_count` use it instead of rebuilding the timeline.
- Differences: `POST /api/workbench/state` writes `workbench-ui.json`; `client`/`seq` are validated but revisions
  are not ordered (last write wins). There are no browser end-to-end tests in this repository.

### 6. ACP (`src/Freehand.Acp`, `Freehand.Preview`)

- `initialize`, `session/new`, `session/load`, `session/prompt`, `session/cancel`; text, resource links, embedded
  UTF-8 resources and images (up to 8); stdio and Streamable HTTP session MCP servers with a broker and `mcp`
  bridge; `freehand acp` in the CLI starts the same server with saved provider settings.
- The ACP host constructs `AgentOptions` without enabling streaming and session config defaults to `stream=false`,
  so answers arrive as a single `agent_message_chunk`; the core can stream, ACP does not request it.
- Retry/`transport_fallback` events and `stopped_refusal`/`context_full` statuses are not sent as ACP
  notifications.
- `Freehand.Preview` is a separate library (loopback grants, allowed content types, 30 MB limit, sandbox CSP);
  `Freehand.Web` serves previews through `preview_url`; ACP does not expose it.
- MCP commands keep the `{session}` substitution for compatibility; the core also sets `FREEHAND_SESSION` for
  shell commands.

### 7. Catalog, voice, workbench

- `Freehand.Catalog`: `model-metadata.json` and `model-icons.json` bundled (sha256 matches the original);
  `freehand models --sync` and `freehand-agents models --sync` write the catalog to `~/.freehand/models.json`.
- `Freehand.Voice`: WASAPI capture, 16 kHz resampling, mel spectrogram, ONNX GigaAM model and term dictionary;
  exercised in the TUI; the ONNX model itself is not bundled and was not verified end-to-end here.
- `Freehand.Workbench`: shared per-turn snapshots used by Host and Web.

### 8. Desktop (`desktop/`)

- Electron window, native menus/shortcuts, notification cards with sound, draft recovery, update check that
  degrades when no feed is configured.
- Finds `freehand-web`, starts it with `--port 0 --cwd <folder>`, parses the printed URL, supervises with
  `/api/ping` and stops it with `/api/shutdown` on exit. It does not use `freehand-web --daemon`/`web.json`.
- Electron GUI, smoke run, packaging and installers were not executed in this environment.

### 9. Harbor and benchmark runtime (`src/Freehand.Harbor`, `integrations/harbor`)

- `freehand-harbor` reads `$FREEHAND_SESSION/{config.json,task.md}`, runs one core turn and writes
  `log/result.md`, `log/harness.log`, `log/outputs/`, `context.json`, `meta.json` and `.state/meta.json`.
- The Python shim mirrors the original Harbor flow (setup, run, poll `.state/meta.json`, download logs).
- `prompt_cache_key=false` is honored by `Agent` for both Responses and Chat Completions; the previous runtime
  note about this difference was removed.
- Docker, `harbor run` and the self-contained `linux-x64` publish were not exercised here.

### 10. Tests, CI and verification

- 1466 tests on xUnit v3 + `Microsoft.Testing.Platform`: all pass, 5 skip on this Windows machine (symlink
  privilege; `pwsh` checks). On GitHub runners `pwsh` is present too; the symlink test may still skip without
  privileges.
- Added for this batch: `AskedCountJournalTests` (#824: journal edges, separators, malformed files, controller
  equality), `OpeningSnapshotTests` (#856: `said`/`seq` keys, a turn clears `said` and advances `seq`, the hello
  snapshot replaces a stale replay and the buffered replay stays clean), `StatusLineTests` (#739: parsing incl.
  `footer_command` alias and the one-second floor, first line only, cleared on failure/timeout/empty output,
  idle refresh waits while a turn runs), inline-skill tests in `UserCommandsTests` and mid-message completion
  tests in `CompletionTests` (#772).
- Added `SessionHistoryTests` (official `tests/test_session_history.py`): paged windows joined equal the whole
  history (queued messages, images, a rewind), `previews` counts, `history=sent` without a cursor is `400`, a bad
  cursor `400`, a stale cursor after a rewind `409`, an append parses only the new lines (`ParsedLines`), a
  rewritten/replaced journal is rebuilt, an oversized turn stays whole and a half-written last line is retried.
- Fixed flaky test: `LimitsTests.RealCodexProcess_SpeaksJsonRpcOverStdio` used a `codex.cmd` fake server that read
  stdin with `cmd.exe` `set /p`; back-to-back piped lines are sometimes lost, timing out the RPC. The Windows
  fixture now runs a PowerShell fake server (`[Console]::In.ReadLine()`), verified with 20 consecutive runs and
  five complete suite runs (three before and two after adding the new cache-key test).
- Added `ProviderCacheTests.PromptCacheKeyFalse_OmitsCacheKeyAndSessionHeaders`: with `prompt_cache_key = false`
  both Responses and Chat Completions omit the cache key and the session header.
- `.github/workflows/ci.yml`: Release build of `Freehand.slnx`, `dotnet test --project … -c Release --no-build`,
  `node scripts/check-web.mjs`, `node desktop/scripts/check.js` on `ubuntu-latest` and `windows-latest`; .NET SDK
  from `global.json` (`11.0.100`, `rollForward: latestFeature`), Node 22.

## Known differences and gaps

1. `freehand` CLI: `login chatgpt|copilot|vertex|vertex-claude` and `limits` are stubs; the Host CLI/TUI and Web
   have the real implementations.
2. `freehand-agents login limits` is a stub; plan usage is available through the Web API/UI.
3. ACP runs the core with `stream=false` and emits no retry/transport notifications; previews are not in ACP.
4. TUI theme detection uses `COLORFGBG` only; no OSC 11/2031 query.
5. Web workbench UI state is not revision-ordered; there are no browser e2e tests.
6. Desktop does not use the server daemon mode; Electron packaging and signing are unverified.
7. Google `external_account` and `impersonated_service_account` credentials are unsupported.
8. On Unix the Freehand home is kept at 0700 and `auth.json`/`web.json` are written 0600; other files such as `config.json` follow the process umask (see [security.md](security.md)).
9. Harbor Docker flow and `linux-x64` publish are unverified; `Freehand.Voice` ONNX inference is unverified.
10. `SessionJournal.Timeline` does not restore replies and tool arguments that the original before 0.1 clipped in
    the journal from `transcript.json` (`_known_calls`, which #780 made lazy): sessions written by this port are
    never clipped that way; only journals of such old original sessions would show the clipped text.

## Not verified here

- Ubuntu CI run and the `pwsh` tests (local machine has no PowerShell 7);
- Electron window, notifications, smoke run and installers;
- Harbor + Docker, published `freehand-harbor` runtime;
- real API endpoints, real Valkey server, voice ONNX model;
- browser end-to-end tests of the web page.
