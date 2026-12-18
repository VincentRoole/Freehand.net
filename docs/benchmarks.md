# Benchmark runs (Harbor)

[English](benchmarks.md) | [中文](zh/benchmarks.md)

The original `src/freehand/integrations/harbor.py` is ported to the port's runtime:

- **`src/Freehand.Harbor`** (`freehand-harbor`) — the console runtime placed in the task container instead of
  `src/freehand/runtime/`. It reads `$FREEHAND_SESSION/{config.json,task.md}`, runs one `Freehand.Core.Agent` turn
  (OpenAI Responses / OpenAI Chat Completions / Anthropic by `provider`), and writes `log/result.md`,
  `log/harness.log`, `log/outputs/`, `context.json` and counters into `meta.json` plus a copy in
  `.state/meta.json` (which the Harbor adapter reads).
- **`integrations/harbor/`** — the Python shim `freehand.integrations.harbor:FreehandAgent` (Harbor requires a
  Python `BaseAgent` class), `publish.sh` and the README. The flow matches the original: `setup` picks an available
  session root and the image user, `run` uploads `config.json`, `task.md`, `run.sh` and the runtime, launches
  `bash src/run.sh`, polls `.state/meta.json` once a minute, then downloads the session directory into
  `logs_dir/harness`.
- Fixed benchmark settings match: `stream=false`, `auth=api_key`, flat prices
  `pricing_per_token = {input: 1e-5, cached_input: 1e-6, output: 5e-5}` ($10/$1/$50 per million), model from `-m`.
  `prompt_cache_key=false` is honored by the core for both Responses and Chat Completions: the session id is not
  sent as a prompt cache key or session header. (The earlier runtime note about this known difference was
  removed.)

```bash
integrations/harbor/publish.sh   # dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained
PYTHONPATH=integrations/harbor harbor run -p tasks/<task> \
  -a freehand.integrations.harbor:FreehandAgent -m gpt-6-astra \
  --ak reasoning_effort=high --ak api_base=http://<proxy>/v1
```

Details, limitations and verification results are in [integrations/harbor/README.md](../integrations/harbor/README.md).
In short: `freehand-harbor` was verified locally against a fake OpenAI Chat Completions endpoint on `127.0.0.1`
(shell call, `log/result.md`, `.state/meta.json`, cost); `harbor run` in Docker and the self-contained `linux-x64`
publish were not executed in the port preparation environment (no .NET Linux runtime packs and no Harbor/Docker).
