# Freehand.NET

A C# / .NET 11 port of the ideas of [microsoft/FreeHand](https://github.com/microsoft/FreeHand) (Python).

Agent rules: `AGENTS.md` is the rules agents work under in this repository, `docs/agent/` holds them
in detail (code standards, verification, guards, lessons). Read them at the start of a session.
Change mode: `.agents/skills/ub-mode/SKILL.md` (project copy of the global ub-mode skill) applies to
every code change; where it and the rules above disagree, the rules above win.

The original's rule: the model gets a shell, its own memory and a counter — and decides the rest. One `bash` tool,
a descriptive system prompt of about 200 words, context in a file the model edits itself, and a counter line (turn,
context size, tokens, cost, time) after every turn.

## Layout

- `src/Freehand.Core/` — the core: agent loop (`Agent`, split into partial files by responsibility: construction and
  public API, turn loop, model calls and retries, tools, compaction trigger, metering, context file; plus `AgentOptions`,
  `AgentPrompt`, events), shell tool (`Shell`), context file, counter, two-level
  `MEMORY.md` (global `<FREEHAND_HOME>/MEMORY.md` and project `<workdir>/.freehand/MEMORY.md`); the project is the
  agent's working folder, its boundaries are described to the model in `prompt.md`; the code enforces them only with
  the opt-in write sandbox (`ShellSandbox`: `sandbox: true` / `--sandbox`, `bwrap` on Linux, `sandbox-exec` on macOS).
  Talks to models through `Microsoft.Extensions.AI` (`IChatClient`). Session `config.json` drives
  `shell_environment_policy` (key-like variables are hidden from model commands and user hooks by default), `sandbox`,
  retries, compaction, streaming, `prompt_cache_key` and other request options.
- `src/Freehand.Cli/` — standalone `freehand` CLI over the core: `login/logout/status`, `models [--sync]`, `check`,
  `sessions`, `trace`, `skills`, `mcp`, `gc`, `doctor`, `stats`, `update`, `acp`, `web`, `limits`, `kv`. It does not
  reference `Freehand.Auth`, so ChatGPT/Copilot/Vertex sign-in and plan limits there are stubs.
- `src/Freehand.Agents/` — the `Microsoft.Agents.AI` harness over the core: `FreehandAgent : AIAgent`,
  `FreehandSession`, `FreehandHarnessAgent`, AGENT-HOOKS wiring.
- `src/Freehand.Agents.Host/` — `freehand-agents` executable: the same agent through the `AIAgent` API (streaming,
  session serialization), OpenCode-style TUI (theme/brand, `/theme`, snapshots, export, stats, Git flow, suggestions,
  voice), MCP manager/trust, user commands/hooks, `web [--background]`, `kv`, ChatGPT/Copilot/Vertex sign-in
  commands; settings from `appsettings.json` (`Freehand`: named `Providers` connections and their models/limits; keys
  only in `appsettings.Local.json` or `FREEHAND_APIKEY`) and Serilog `Journal`.
- `src/Freehand.OpenAI/`, `src/Freehand.Anthropic/` — model providers (`IChatClientProvider` implementations):
  Chat Completions, Responses API, Anthropic Messages, prompt caching, reasoning round-trip.
- `src/Freehand.Auth/` — credentials and sign-in: ChatGPT plan (Codex app-server RPC and plan limits), GitHub
  Copilot (official Copilot CLI runtime bridge), Google Cloud ADC / OAuth loopback and Vertex AI clients.
- `src/Freehand.Web/` — `freehand-web` (ASP.NET Core/Kestrel, `127.0.0.1`, token + tickets + SSE) and the browser
  page in `wwwroot/`: sessions, workbench API, terminal (ConPTY/pty), snapshots, suggestions, MCP tool
  discovery, plan limits, sign-in, optional `--daemon` background mode (`web.json`, idle exit). The page has
  exactly two languages, English and Chinese: English source strings, the `zh` table in `wwwroot/i18n.js` (whole
  sentences, plus patterns for sentences with values), `tr(English, Chinese)` pairs in `workbench.js` and
  `panels.js`; message content, code, paths, terminal output and provider diagnostics are not translated.
- `src/Freehand.Workbench/` — per-turn file snapshots (`Snapshots`) shared by Host `/undo`/`/rewind` and Web.
- `src/Freehand.Acp/` — `Freehand.Acp` ACP v1 stdio server, session MCP broker/bridge, `mcp` CLI; `Preview/` is the
  separate `Freehand.Preview` loopback HTML preview library (used by `Freehand.Web`, not by ACP yet).
- `src/Freehand.Catalog/` — bundled model metadata and brand icons (`ModelMetadata`, `ModelIcons`); `models --sync`
  writes the bundled catalog to `~/.freehand/models.json` without network.
- `src/Freehand.Valkey/` — optional Valkey store (`Valkey.Glide`): `MEMORY.md` and skills sync (files are the
  working copy, Valkey is the source of truth), `kv` subcommand, `ValkeyChatHistoryProvider` for `--harness`.
  Tests use a fake store, no server.
- `src/Freehand.Voice/` — local voice input: WASAPI capture, resampling, mel spectrogram, ONNX GigaAM model.
- `src/Freehand.Mcp/` — built-in MCP providers (`serper`, `mcp-search`).
- `src/Freehand.Harbor/` + `integrations/harbor/` — Harbor benchmark runtime (`freehand-harbor`) and the Python
  shim/adapter.
- `desktop/` — Electron shell around `freehand-web`; its own user-visible texts (menus, dialogs, update notices,
  the notification card) are Chinese and English in `desktop/words.js`, chosen by the page language or, before the
  page has loaded, the system language.
- `scripts/` — `check-web.mjs`, the static check of `wwwroot` that CI runs (files, references, `node --check`).
- `README.md` — the default Chinese README; `README.en.md` is the English one. `docs/` — English documentation
  (parity report, config, web UI, ACP, security, Copilot, Google Vertex, benchmarks); `docs/zh/` holds Chinese
  translations. Component READMEs are English with `README.zh.md` next to them.
- `tests/Freehand.Tests/` — xUnit v3 tests on `Microsoft.Testing.Platform` (1443 tests; on a Windows
  machine with `pwsh`: 3 skip — the symlink test and the Linux/macOS sandbox tests; without `pwsh`:
  5 skip. One machine-dependent failure: `Limits_Report_Codex_Windows_When_Signed_In_And_Codex_Installed`
  fails where npm's global `codex` sits next to `node` — `docs/agent/LESSONS.md`, 2026-12-21). Tests use fake
  `IChatClient`/HTTP handlers, no network or keys.
- `Freehand.slnx` — the solution. Package versions are in `Directory.Packages.props` (central package management).
  `global.json` requires .NET SDK 11.0.100 or newer 11.0.x (`rollForward: latestFeature`).
- `.github/workflows/ci.yml` — CI: Release build, full test run and both Node checks on `ubuntu-latest` and
  `windows-latest`.
- `.reference/FreeHand/` — read-only clone of the original, not in git. It lives in the main folder:
  `C:\Works_AI\Freehand\.reference\FreeHand` (absent in worktrees — read by that full path).

## Code rules

- .NET 11, C#, nullable enabled, warnings are errors.
- Comments and commit messages in Simplified Chinese; identifiers in English.
- User-visible interface and error texts are in Simplified Chinese (terminal and background included; the web
  page shows Chinese through its `zh` table, its English source strings are the second language, not a third one).
- The web interface keeps exactly two languages, Chinese and English: no third language, language option,
  language detection branch or leftover text.
- Private fields without a `_` prefix, accessed through `this.field`.
- Do not create private helper methods without a real need: logic of a public method belongs in its body.
- An interface with one implementation, a factory for one product, a setting for a constant value — not needed.
- Tests: the user allowed unit tests for the core and harness (2026-12-14) — project `tests/Freehand.Tests/`.
  The model in tests is a fake `IChatClient`, no network or keys. Removing or weakening existing tests only with
  the user's consent.
- Check facts about external packages against documentation or NuGet XML documentation
  (`~/.nuget/packages/<pkg>/<ver>/lib/*/*.xml`), not from memory.
- The root `README.md` is Chinese by default and English is secondary (`README.en.md`); `docs/*.md` and component
  READMEs are English with Chinese translations (`docs/zh/*.md`, component `README.zh.md`); Russian documentation
  files are not kept. Update both languages together.

## Child session

- On `master`: do not merge and do not push; `git add` only exact file paths; no new commits after the final report.
- Work only in your own worktree; the user may be editing in the main folder.
- Remember your own processes by PID and stop them before the report; never touch other processes; `taskkill /IM`
  is forbidden.
- Test servers run on their own ports, no services visible on the network.
- Run full verification in the background, wait for it, and only then commit and report.
- Report: changes by file, results with paths to logs/screenshots, and what was not verified.
