# Freehand.NET settings

[English](config.md) | [中文](zh/config.md)

The port keeps the original's three setting layers, laid out per program:

| Where | What | Programs |
|---|---|---|
| `src/Freehand.Agents.Host/appsettings.json` + `appsettings.Local.json` | provider connections, models and limits, MCP, memory, hooks, Valkey, voice, logging | `freehand-agents` |
| `~/.freehand/config.json` (`FREEHAND_HOME`) | new-session and UI settings, web connections, folder trust, user hooks, shell environment policy | `freehand-web`, desktop, `freehand`, `freehand-agents` (some keys), `Freehand.Acp`, `freehand-harbor` |
| environment variables | API keys, model/endpoint selection, Valkey, `FREEHAND_HOME` | all programs |

`FREEHAND_HOME` defaults to `~/.freehand`. Session and setting files follow the original layout:
`config.json`, `auth.json`, `sessions/<id>/`, `workspaces/`, `trash/`, `skills/`, `commands/`, `MEMORY.md`,
`logs/`, `workbench-ui.json`, `models.json`, `web.json` (daemon mode). A session directory contains `session.json`,
`config.json`, `context.json`, `context.last_good.json`, `meta.json`, `prompt.md`, `messages.json`, `images/`,
`log/` (`outputs/`, `journal.jsonl` in Web), `.state/`.

## `freehand-agents`: `appsettings.json`

Example (abridged; the full file is `src/Freehand.Agents.Host/appsettings.json`):

```json
{
  "Freehand": {
    "Provider": "local-ai",
    "Model": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M",
    "Providers": {
      "openai": { "Type": "OpenAI", "Name": "OpenAI", "ApiKey": "", "Models": [ { "Id": "gpt-5", "Name": "GPT-5" } ] },
      "anthropic": {
        "Type": "Anthropic", "Name": "Anthropic", "ApiKey": "",
        "Models": [ { "Id": "claude-sonnet-5-5", "ContextLimit": 200000, "OutputLimit": 16000 } ]
      },
      "local-ai": {
        "Type": "OpenAI", "Name": "local AI", "BaseUrl": "http://localhost:38000/v1", "ApiKey": "",
        "Models": [ { "Id": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M", "Name": "Qwen4 35B A3B (local)",
                      "ContextLimit": 65536, "OutputLimit": 16384 } ]
      }
    }
  }
}
```

- `Type` is a provider type from `FreehandSettings.Types`: `OpenAI` (Chat Completions), `OpenAI Responses`
  (Responses API), `Anthropic` (Messages API). Google Vertex can also be configured with `Auth: "google"` and a
  Vertex `BaseUrl`, or with the direct types `GoogleVertex`/`VertexAnthropic`.
- `Provider` and `Model` select the active connection and model; `Models[]` is an array so `:` and `/` in model ids
  do not break configuration keys. Optional model fields: `ContextLimit`, `OutputLimit`,
  `InputPricePerMillion`, `OutputPricePerMillion`, `CachedInputPricePerMillion`, `ReasoningEffort`
  (`off`, `low`, `medium`, `high`, `extrahigh`, `xhigh`, `max`).
- `BaseUrl` selects a custom OpenAI/Anthropic-compatible endpoint; a connection with its own `BaseUrl` does not
  require a key.
- `ApiKey` belongs in `appsettings.Local.json` (git-ignored) or `FREEHAND_APIKEY`.
- Other sections: `McpServers` (`{ "name": { "Command", "Args", "Url", "Headers", "Env" } }`),
  `McpProviders` (`serper`, `mcp-search`), `SkillDirectories`, `Harness`, `Hyperlight`, `Voice`, `Memory`
  (`Enabled`, `GlobalPath`, `ProjectPath`, `MaxChars = 20000`), `Hooks` (`Enabled = true`, `Enforce = false`),
  `Valkey`.
- `Serilog` configures logging: by default stderr and `%FREEHAND_HOME%/logs/freehand-.log` (in the TUI the file
  only).

Precedence: `appsettings.json` → `appsettings.Local.json` → `FREEHAND_*` environment variables → CLI flags.
`FREEHAND_NAME` maps to `Freehand:Name`, `FREEHAND_Providers__openai__ApiKey` to
`Freehand:Providers:openai:ApiKey` (double underscore for nesting). `FREEHAND_APIKEY` and `FREEHAND_API_KEY` are
the same key; also `FREEHAND_MODEL`, `FREEHAND_BASE_URL`; for cloud OpenAI without a custom key/endpoint
`OPENAI_API_KEY`, `OPENAI_BASE_URL`, `OPENAI_MODEL` are read too; built-in MCP providers use `SERPER_API_KEY`,
`MCP_SEARCH_API_KEY`, `MCP_SEARCH_BASE_URL`. The Valkey password comes only from `FREEHAND_VALKEY_PASSWORD` or
`appsettings.Local.json` (a value in `appsettings.json` is ignored).

### `freehand-agents` options

```text
freehand-agents -p "task" [options]       one task: activity -> stderr, answer -> stdout
freehand-agents [options]                 dialog (OpenCode TUI or --plain)
freehand-agents kv <command> ...          Valkey key/value store without a model
freehand-agents web [--background]        start or reuse the web server
freehand-agents login|logout|status|models|limits|...   account and model commands

  -p, --prompt <text>       one-shot task
      --provider <name>     connection from Freehand:Providers
  -m, --model <id>          model id
      --base-url <url>      custom endpoint
  -C, --workdir <dir>       project folder (default: current)
      --session <file.json> serialized agent session (continue if the file exists)
      --timeout <sec>       default command timeout (120)
      --context-window <n>  context window for the meter
      --thinking <level>    off, low, medium, high, extrahigh (also xhigh/max)
      --plain, --no-tui     line-based mode without TUI
      --no-mcp              no MCP servers
      --trust-project-mcp   start project MCP servers without asking (this run)
      --no-memory           no MEMORY.md
      --harness             Microsoft.Agents.AI.Harness mode
      --hyperlight          micro-VM sandbox (execute_code); --hyperlight-backend python|js|wasm,
                            --hyperlight-module <file>
      --mcp-skills          remote skills (SEP-2640) in --harness
      --auto-approve        auto-approve tool calls in --harness
      --no-hooks            no AGENT-HOOKS / user hooks (Freehand:Hooks:Enabled)
      --sandbox            OS write sandbox for model commands (Freehand:Sandbox): writable are the working
                            directory, the session directory and its tmp; Linux uses bwrap, macOS sandbox-exec;
                            Windows or a missing bwrap is an error before any command
  -h, --help
```

`login` supports `chatgpt`, `copilot`, `vertex`, `vertex-claude`; `limits` is still a stub in the Host CLI
(Web has `/api/workbench/limits`). `freehand-agents web --background` calls `WebDaemon.EnsureAsync` and prints the
running server URL; `--daemon` is the hidden mode started by that helper.

## `freehand` (CLI)

Subcommands: `login`, `logout`, `status`, `models [--provider] [--sync]`, `check`, `sessions`, `trace`, `skills`,
`mcp [tools|call|list|gc]`, `doctor`, `stats`, `update`, `acp`, `web`, `limits`, `kv`. Flags: `-p "task"`, `-m/--model`,
`--base-url`, `-C/--workdir`, `--session <dir>`, `--timeout`, `--context-window`, `--sandbox`, `--price-in`, `--price-out`,
`--price-cached`, `--no-memory`. The API key comes from `FREEHAND_API_KEY` or `OPENAI_API_KEY` (or saved keys in
`auth.json`). Valkey is enabled with `FREEHAND_VALKEY=<host:port>` (`FREEHAND_VALKEY_PASSWORD`); the CLI does not
sync skills (`Skills = false`). `models --sync` writes the bundled catalog to `~/.freehand/models.json` (no
network). The CLI does not reference `Freehand.Auth`: `login chatgpt|copilot|vertex|vertex-claude` and `limits`
print that they are unavailable — use `freehand-agents` or the web UI. `freehand acp` starts the ACP stdio server
with the saved provider settings, and `freehand web` forwards to the web server (`--port`, `--no-open`, `--json`,
`-C`).

## `~/.freehand/config.json` (Web, desktop, sessions, ACP)

A single JSON object; keys are written by Web settings, `/api/settings`, `/api/workbench/advanced`,
`/api/workbench/connection`, `/api/trust`, `freehand` (trust), ACP setup and the Host. A broken file is not
replaced by defaults: the web service health reports it (`workbench/repair-config` renames it to
`config.<ticks>.json` and starts empty).

Top-level keys:

| Key | Values | Effect in the port |
|---|---|---|
| `provider` | `openai-responses`, `openai-chat`, `anthropic`, `copilot`, `github-copilot` | provider selection; Web builds an Anthropic client for `anthropic`, a Copilot client for `copilot`, Vertex clients when `auth: google`, otherwise Responses or Chat Completions |
| `model` | model id | sent in requests; default `gpt-6.1-sol` / `claude-opus-5-5` |
| `reasoning_effort` | `off`, `low`, `medium`, `high`, `xhigh`, `max` | `ChatOptions.Reasoning` and the provider field (default `high`) |
| `api_base`, `api_key_env`, `auth` | URL, env var name, `auto`/`api_key`/`chatgpt`/`google`/`none` | final endpoint with no redirects and key source (`SessionStore.ApiKey`: environment first, then `auth.json`); custom endpoints without a key send `no-key`; `auth=none` allows an empty key; `auth=google` uses Google Cloud ADC (Vertex AI, [google-vertex.md](google-vertex.md)); `provider=copilot` uses GitHub Copilot sign-in ([copilot.md](copilot.md)) |
| `bash_timeout_s` | 1..86400 | default shell command timeout |
| `context_window` | integer | context window; new sessions take it from `ModelData.ContextWindow` (`models.json` → bundled catalog → table) |
| `max_output_tokens` | integer | copied into the session config; the core sets `ChatOptions.MaxOutputTokens` and the provider override |
| `request_extra`, `service_tier`, `compaction`, `retry_budget_s`, `request_max_retries`, `stream_max_retries`, `unbounded_connection_retries`, `stream_idle_timeout_ms`, `keep_reasoning_items`, `parallel_tool_calls`, `prompt_cache_key`, `image_max_bytes` | — | stored by Web settings; new sessions copy them into `config.json`, where `Agent` applies them (`request_extra`, `service_tier`, `max_output_tokens`, compaction, retries, idle timeout, reasoning retention, `prompt_cache_key: false`, image budget) |
| `model_options` | `{ "<model>": { "context_window", "max_output_tokens", "image_max_bytes", "reasoning_effort", "request_extra", "service_tier" } }` | per-model overrides copied into the session config when that model is selected |
| `sandbox` | bool | opt-in OS write sandbox for model commands (`ShellSandbox`, from Neo): writes only to the working directory, the session directory and its `tmp` (`TMPDIR`/`TEMP`/`TMP` point there) plus linked Git directories; Linux `bwrap`, macOS `sandbox-exec`; `--sandbox` / `Freehand:Sandbox` in the Host, `--sandbox` in `freehand`; Windows or a missing `bwrap` is an error before any command; default `false` |
| `shell_environment_policy` | `{ "inherit", "ignore_default_excludes", "exclude", "include_only", "allow", "set" }` | the core reads it from the session `config.json`, else from the home `config.json`, and filters the environment of model commands and user hooks. Without it, or with `ignore_default_excludes: false` (the default), variables whose names contain `KEY`, `SECRET`, `TOKEN`, `PASSWORD` or `CREDENTIAL` (case-insensitive) are not handed over; `allow` lists exact names to pass on purpose, `ignore_default_excludes: true` restores full inheritance; `inherit` is `all` (default), `core` or `none`. Invalid values are rejected when the file is read |
| `gateway` | object with `api_base` | `gateway.api_base` is used when building the endpoint |
| `progress_updates` | bool | progress updates; `Agent` uses `Interactive` when absent |
| `next_question` | bool | enables `/api/sessions/{id}/suggestion`; `disabled` otherwise; new sessions default to `false` |
| `project_instructions` | bool | allows project `AGENTS.md`/`CLAUDE.md` and project memory in a session (set by folder trust) |
| `connections`, `active_connection` | object, string | named connections (`name`, `config`, `models`) and active one |
| `web_theme` | `system`, `light`, `dark` | page theme |
| `show_thinking`, `notify` | `titles`/`full`/`off`, `bell`/`system`/`off` | page settings |
| `web_projects` | `{ "added": [...], "hidden": [...] }` | sidebar project list |
| `project_scripts` | `{ "<folder>": [{ "name", "command", "setup" }] }` | project scripts (up to 30, one-line command up to 4000 chars) |
| `mcp_servers` | `{ "<name>": { "command", "args", "env" } \| { "url", "headers" } }` | user MCP servers for Web |
| `projects` | `{ "<key>": "trusted" \| "untrusted" }` | folder trust (`ProjectContext.Trust`/`SessionStore.Trust`) |
| `hooks` | `{ "on_session_start"\|"pre_bash"\|"post_bash"\|"post_turn": "command" \| { "command", "timeout_s" } \| [...] }` | user hooks for Host and Web (`Freehand.Core/UserHooks.cs`), timeout 1..120 s (default 15); a non-zero `pre_bash` blocks the command before it runs |
| `status_line` | `"command"` or `{ "command", "timeout_s", "refresh_s" }` | user-only shell command whose first stdout line is shown above the terminal footer in Host (ANSI colors kept, clipped to terminal width); runs in the background at session start, after each turn, on `/model` and `/thinking`, and every `refresh_s` seconds while idle (`footer_command` is accepted as an alias). The command receives a JSON object on stdin: `session`, `cwd`, `model`, `provider`, `effort`, `last_context_tokens`, `context_window`, `input_tokens`, `output_tokens`, `cost_usd`, `elapsed_s`, `status`. A non-zero exit, a timeout or empty output shows nothing and never fails a turn; `timeout_s` is 0.1..120 s (default 5), `refresh_s` is at least 1 s (omit or 0 to refresh only on events). Like `hooks`, it is read from your own `config.json` only, never from a repository, and the model never sees its output. The boolean `status_line` of a session's own `config.json` is a different setting and is left unchanged (`UserHooks.StatusLine`) |
| `instruction_fallbacks` | list of file names | project instruction fallbacks: in a trusted folder, a directory with no `AGENTS.md` reads the first of these that exists instead, never both (default `["CLAUDE.md"]`; `[]` turns it off). Only plain, visible file names count: no separators, no leading dot, no duplicates; a non-list value falls back to the default. Read from the home `config.json` only (`ProjectContext.InstructionFileNames`) |

On the new-session page, the model picker browses saved connections one at a time. Search can span connections,
and favourites stay with their connection. Browsing does not change the default connection. Picking a model from
another connection makes it the default for new conversations, and supplies that model as the new-session choice.

Native `config.json` keys from the original: the core recognizes `provider`, `model`, `api_base`, `api_key_env`,
`auth`, `reasoning_effort`, `reasoning_summary`, `workdir`, `bash_timeout_s`, `tool_output_max_chars`,
`context_window`, `max_output_tokens`, `request_extra`, `service_tier`, `accounts`, `send_reasoning`,
`prompt_cache_key`, `stream`, `stream_idle_timeout_ms`, `retry_budget_s`, `request_max_retries`,
`stream_max_retries`, `unbounded_connection_retries`, `compaction`, `max_turns`, `max_cost_usd`,
`pricing_per_token`, `status_line`, `progress_updates`, `shell_environment_policy`, `keep_reasoning_items`,
`parallel_tool_calls`, `image_max_bytes`, `trace_dir`. `freehand-harbor` and `Freehand.Core.AgentOptions` use the
same keys (see [benchmarks.md](benchmarks.md)). Web copies the UI-managed subset into each new session's
`config.json`; editing a session's `config.json` directly works for the rest (for example `stream: true`).

## `auth.json` and keys

```json
{ "api_keys": { "OPENAI_API_KEY": "sk-...", "ANTHROPIC_API_KEY": "sk-ant-..." } }
```

Environment variable name → key. A process environment variable wins over a saved key. The web UI stores keys via
`/api/login` or `POST /api/workbench/endpoint-key` (`auth.json`, atomic write). ChatGPT sign-in lives in
`auth.json` (`accounts`/`active`), GitHub Copilot in the official runtime under `<FREEHAND_HOME>/copilot-sdk`
(`copilot-status.json` nearby holds only the login name and flag, no secrets), Google Cloud in the gcloud ADC file
or `GOOGLE_APPLICATION_CREDENTIALS`. `/api/login` supports `chatgpt`, `copilot` (requires `allow_plaintext`
consent) and `google`/`vertex`/`vertex-claude` (loopback OAuth). `auth.json` is written with mode 0600 on Unix (the
home directory stays 0700) — see [security.md](security.md).

## Copilot and Google Vertex providers

- **GitHub Copilot**: `provider: copilot`, `auth: auto`, `api_base: https://api.githubcopilot.com`, default model
  `auto`. Sign-in — `freehand-agents login copilot [--allow-plaintext] [--default]` or the web UI; model list —
  `freehand-agents models --provider copilot`; details — [copilot.md](copilot.md).
- **Google Vertex AI**: `provider: openai-chat` (Gemini, default `google/gemini-4-neon`) or `anthropic` (Claude,
  `claude-opus-5-5`) with `auth: google` and `api_base` like
  `https://aiplatform.googleapis.com/v1/projects/<project>/locations/global[/endpoints/openapi]`. Sign-in —
  `freehand-agents login vertex --project <id>` / `login vertex-claude`, ADC, GCE metadata or the built-in OAuth
  loopback; details — [google-vertex.md](google-vertex.md).

## Model catalog

- Bundled `model-metadata.json` and `model-icons.json` live in `src/Freehand.Catalog/Data` (embedded resources,
  sha256 matches the original). Paths can be overridden with `FREEHAND_MODEL_METADATA`, `FREEHAND_MODEL_ICONS` or
  `WebServerOptions`.
- `~/.freehand/models.json` is the local model cache: `ModelData` takes context windows/capabilities from it when
  present, otherwise from the bundled catalog and the known-window table. `freehand models --sync` and
  `freehand-agents models --sync` write the bundled catalog into `~/.freehand/models.json`; there is no network
  catalog sync (`model_catalog_url` is ignored).

## Memory

Global `<FREEHAND_HOME>/MEMORY.md` and project `<working directory>/.freehand/MEMORY.md` are plain Markdown files
edited by the model with its shell. At the start of a new session both files go into the first message as a
separately delimited data block (not the system prompt), limit `MemoryMaxChars` (20 000 characters), links are not
followed. Disable with `--no-memory` for `freehand`/`freehand-agents` or `Freehand:Memory:Enabled=false` in
appsettings; in Web there is no global switch, project memory depends on `project_instructions`.

## Valkey (optional)

`Freehand:Valkey` section in `appsettings.json` (for `freehand` — `FREEHAND_VALKEY=<host:port>` only):

```json
"Valkey": {
  "Enabled": false, "Connection": "localhost:6379", "User": "", "UseSsl": false,
  "ConnectTimeoutMs": 500, "ResponseTimeoutMs": 1000, "KeyPrefix": "freehand", "ProjectId": "",
  "Memory": true, "Skills": true, "Kv": true, "KvMaxValueBytes": 262144,
  "HarnessChatHistory": false, "RetrySeconds": 60
}
```

Keys: `freehand:global:memory`, `freehand:project:<id>:memory`, `freehand:{global|project:<id>}:skill:<name>`,
`freehand:{global|project:<id>}:kv:<key>`, `freehand:history:<conversation>`. `<id>` is `ProjectId` or a hash of
the project path. Sync runs before the session and after every task; conflicts keep the local copy
(`MEMORY.local-<time>.md`, `skills-conflicts/<name>-<time>`). An unavailable server means working on files with one
warning; the password comes only from `FREEHAND_VALKEY_PASSWORD` or `appsettings.Local.json`; a remote address
without password/TLS produces a warning. The model's own keys use the `kv` subcommand:

```powershell
freehand-agents kv set notes/plan "step 1" --ttl 12h
freehand-agents kv get notes/plan
freehand-agents kv list notes/ --limit 50
freehand-agents kv del notes/plan --scope global
```

Keys are up to 200 characters of `A-Z a-z 0-9 . _ : / -`; values up to `KvMaxValueBytes`; project scope is the
default. Exit codes: 0 success, 1 missing key or value too large, 2 bad arguments or store disabled, 3 server
unavailable.

## Hooks

- **AGENT-HOOKS-0.1** (`Freehand:Hooks:Enabled`, `Freehand:Hooks:Enforce`, `--no-hooks`): eight points
  (`agent_startup`, `input`, `pre_model_call`/`post_model_call`, `pre_tool_call`/`post_tool_call`, `output`,
  `agent_shutdown`); observe mode by default (`Enforce=false`) with stubs that log `⚑ hook <point>`.
- **User hooks** in `~/.freehand/config.json` → `hooks` (`on_session_start`, `pre_bash`, `post_bash`, `post_turn`):
  shell commands run as the user (`Freehand.Core/UserHooks.cs`). `pre_bash` is connected to the core
  `AgentOptions.PreBashHook` in `-p`, the TUI and Web; a non-zero exit (or timeout/launch failure) blocks the
  command and reports `bash: blocked by hook: …` to the model. `post_bash` is not called for a blocked command.
  User hooks are independent of the AGENT-HOOKS mode; `--no-hooks` / `Freehand:Hooks:Enabled=false` turns off both.

## Harbor

`freehand-harbor` reads `$FREEHAND_SESSION/config.json` (original runtime keys: `provider`, `model`, `api_base`,
`api_key_env`, `auth`, `reasoning_effort`, `pricing_per_token`, `workdir`, `bash_timeout_s`,
`tool_output_max_chars`, `max_turns`, `max_cost_usd`, `context_window`, `compaction`, `send_reasoning`,
`request_extra`, `service_tier`, `max_output_tokens`, `prompt_cache_key`, `stream`, retry keys) and `task.md`.
Details — `integrations/harbor/README.md`.

## What is not in the port settings

- `cache_keepalive_s` and `cache_keepalive_max` are accepted in `config.json` but do not trigger keepalive
  requests;
- `model_catalog_url` is not used, and catalog sync never goes to the network;
- there is no separate `freehand config` command; `/theme` exists in the Host TUI and `models --sync` in both CLIs.
