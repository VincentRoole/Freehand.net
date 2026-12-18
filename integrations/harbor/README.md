# Harbor benchmark: Freehand.NET adapter

**English** | [中文](README.zh.md)

A port of the original `src/freehand/integrations/harbor.py` onto the port's runtime. Harbor is a Python framework
(`pip install harbor`, Python 3.12+), so the host part of the adapter remains the Python module
`integrations/harbor/freehand/integrations/harbor.py`, while the agent inside the task container is the
self-contained C# runtime `src/Freehand.Harbor` (`freehand-harbor`). Python is not needed inside the container.

## Contents

| Path | What it is |
|---|---|
| `src/Freehand.Harbor/` | console runtime: reads `$FREEHAND_SESSION/{config.json,task.md}`, runs one `Freehand.Core.Agent` turn, writes `log/result.md`, `log/harness.log`, `log/outputs/`, `context.json` and counters |
| `integrations/harbor/freehand/integrations/harbor.py` | Harbor adapter (`FreehandAgent(BaseAgent)`): uploads the session directory into the container, runs `bash src/run.sh`, polls `.state/meta.json`, downloads the directory into `logs_dir/harness` |
| `integrations/harbor/publish.sh` | `dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained true -o integrations/harbor/runtime/freehand-harbor` |
| `integrations/harbor/runtime/freehand-harbor/` | the result of `publish.sh` (not in git; created on the machine running Harbor) |

## Running

```bash
# 1. Build the runtime for containers (linux-x64, self-contained: no .NET in the task image).
integrations/harbor/publish.sh

# 2. Run the benchmark; the integrations/harbor directory gives the Python package the name freehand.
PYTHONPATH=integrations/harbor harbor run -p tasks/<task> \
  -a freehand.integrations.harbor:FreehandAgent -m gpt-6-astra \
  --ak reasoning_effort=high --ak api_base=http://<proxy>/v1
```

`api_base` includes the API version (`.../v1`). `FREEHAND_HARBOR_RUNTIME` points at a different directory with the
published runtime; `session_root` (default `/freehand`) and the other `--ak` keys are as in the original (unknown
keys produce a warning).

## What matches the original flow

1. `setup`: the agent user comes from the image (`id -un`), the session root is chosen among `/freehand`,
   `$HOME/.freehand/session`, `/tmp/.freehand/session`, `/var/tmp/.freehand/session` — the first writable one;
   `src/`, `log/`, `.state/` directories are created in the container.
2. `run`: the host writes `config.json`, `task.md` (with `<environment>\ncwd: <workdir> ...`) and `run.sh`,
   uploads them and the runtime into `<root>.stage`, installs them in `<root>` as the agent user, runs
   `bash src/run.sh` with `FREEHAND_SESSION=<root>`, polls `.state/meta.json` once a minute and downloads `<root>`
   into `logs_dir/harness` after completion.
3. Benchmark settings are fixed as in the original: `stream=false`, `prompt_cache_key=false`, `auth=api_key`,
   `pricing_per_token = {input: 1e-5, cached_input: 1e-6, output: 5e-5}` (converted in `ModelPricing` to per-million
   prices: $10 / $1 / $50), model from `-m`.
4. `AgentContext` receives `n_input_tokens`, `n_cache_tokens`, `n_output_tokens`, `cost_usd` and `metadata` with
   the version, `meta.json` fields and the downloaded directory path.

## Known differences and limitations

- **`prompt_cache_key`**: the core reads the session `config.json`; `prompt_cache_key: false` disables the prompt
  cache key and the session header for both OpenAI Responses and OpenAI Chat Completions (`Agent` passes
  `prompt_cache_key = false`, the providers omit the session/cache key). No runtime note is logged any more.
- **`stream=false`** matches the core default: streaming is off unless `config.json` sets `stream: true`. The core
  does support streaming when enabled.
- **`max_turns`**: a numeric value limits the run; `null` in the config means unlimited (`int.MaxValue`).
- **Configuration keys**: the core reads `provider`, `model`, `api_base`, `api_key_env`, `auth`,
  `reasoning_effort`, `reasoning_summary`, `send_reasoning`, `request_extra`, `service_tier`, `accounts`,
  `max_output_tokens`, `context_window`, `max_cost_usd`, `bash_timeout_s`, `tool_output_max_chars`, `compaction`,
  `pricing_per_token`, `workdir`, `prompt_cache_key`, `stream`, `retry_budget_s`, `request_max_retries`,
  `stream_max_retries`, `unbounded_connection_retries`, `stream_idle_timeout_ms`, `parallel_tool_calls`,
  `keep_reasoning_items`, `image_max_bytes`, `status_line`, `shell_environment_policy`, `trace_dir` directly from
  `$FREEHAND_SESSION/config.json` (the runtime does not need to forward them one by one). `cache_keepalive_s` and
  `cache_keepalive_max` are accepted but have no keepalive behavior in the port.
- **`meta.json`**: the core writes counters into `<session>/meta.json`; `freehand-harbor` copies it to
  `.state/meta.json` after every turn (on the meter event) and at the end, so the adapter reads the familiar path.
- **No `prompt.md` upload**: the system prompt comes from `Freehand.Core` (embedded resource); the original's file is
  not placed into the container.
- **Verification**: `freehand-harbor` was built and checked locally against a fake OpenAI Chat Completions endpoint
  on `127.0.0.1` (shell call, `log/result.md`, `.state/meta.json`, cost from `pricing_per_token`). The
  self-contained `linux-x64` publish, `harbor run` and the task Docker container were **not verified**: the port
  preparation environment has no .NET Linux runtime packs and no Harbor/Docker.
