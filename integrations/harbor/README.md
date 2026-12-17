# Harbor benchmark: адаптер Freehand.NET

Перенос `src/freehand/integrations/harbor.py` оригинала на рантайм порта. Harbor — Python-фреймворк
(`pip install harbor`, Python 3.12+), поэтому хост-часть адаптера остаётся питоновским модулем
`integrations/harbor/freehand/integrations/harbor.py`, а сам агент в контейнере задачи — самодостаточная
сборка C#-рантайма `src/Freehand.Harbor` (`freehand-harbor`). В контейнере Python не нужен.

## Состав

| Путь | Что это |
|---|---|
| `src/Freehand.Harbor/` | консольный рантайм: читает `$FREEHAND_SESSION/{config.json,task.md}`, гоняет один ход `Freehand.Core.Agent`, пишет `log/result.md`, `log/harness.log`, `log/outputs/`, `context.json` и счётчики |
| `integrations/harbor/freehand/integrations/harbor.py` | адаптер Harbor (`FreehandAgent(BaseAgent)`): загрузка каталога сессии в контейнер, `bash src/run.sh`, опрос `.state/meta.json`, скачивание каталога в `logs_dir/harness` |
| `integrations/harbor/publish.sh` | `dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained true -o integrations/harbor/runtime/freehand-harbor` |
| `integrations/harbor/runtime/freehand-harbor/` | результат `publish.sh` (в git не входит; создаётся на машине, где запускается Harbor) |

## Запуск

```bash
# 1. Собрать рантайм для контейнеров (linux-x64, самодостаточный: .NET в образе задачи не нужен).
integrations/harbor/publish.sh

# 2. Запустить прогон; каталог integrations/harbor даёт пакету Python имя freehand.
PYTHONPATH=integrations/harbor harbor run -p tasks/<task> \
  -a freehand.integrations.harbor:FreehandAgent -m gpt-6-astra \
  --ak reasoning_effort=high --ak api_base=http://<proxy>/v1
```

`api_base` включает версию API (`.../v1`). `FREEHAND_HARBOR_RUNTIME` задаёт другой каталог с опубликованным
рантаймом; `session_root` (по умолчанию `/freehand`) и остальные `--ak` — как в оригинале (неизвестные ключи
пишутся предупреждением).

## Что совпадает с оригинальным потоком

1. `setup`: пользователь агента берётся из образа (`id -un`), корень сессии выбирается среди
   `/freehand`, `$HOME/.freehand/session`, `/tmp/.freehand/session`, `/var/tmp/.freehand/session` — первый
   доступный на запись; каталоги `src/`, `log/`, `.state/` создаются в контейнере.
2. `run`: хост пишет `config.json`, `task.md` (с `<environment>\ncwd: <workdir> ...`) и `run.sh`, загружает их и
   рантайм в `<root>.stage`, устанавливает в `<root>` от пользователя агента, запускает `bash src/run.sh` с
   `FREEHAND_SESSION=<root>`, раз в минуту опрашивает `.state/meta.json` и после завершения скачивает `<root>` в
   `logs_dir/harness`.
3. Настройки benchmark фиксированы, как в оригинале: `stream=false`, `prompt_cache_key=false`, `auth=api_key`,
   `pricing_per_token = {input: 1e-5, cached_input: 1e-6, output: 5e-5}` (в `ModelPricing` переводятся в цену за
   миллион: $10 / $1 / $50), модель — из `-m`.
4. `AgentContext` получает `n_input_tokens`, `n_cache_tokens`, `n_output_tokens`, `cost_usd` и `metadata` с
   версией, полями `meta.json` и путём к скачанному каталогу.

## Известные отличия и ограничения

- **`prompt_cache_key`**: `Freehand.Core.Agent` всегда подставляет идентификатор сессии в `session_id` и
  `prompt_cache_key` (`Agent.cs`, конструктор), поэтому `prompt_cache_key=false` из benchmark-конфига не
  отключает ключ кэша. `freehand-harbor` пишет об этом строку в `log/harness.log`. Настройка `stream=false`
  совпадает с ядром: порт не потоковый.
- **`max_turns: null`** (без лимита) ядро порта не выражает для headless-режима: `null` в конфиге даёт значение по
  умолчанию 1000.
- **Ключи конфига, которые ядро не применяет**: `retry_budget_s`, `unbounded_connection_retries`,
  `stream_idle_timeout_ms`, `parallel_tool_calls` (множественные вызовы ядро и так выполняет по порядку),
  `keep_reasoning_items` (рассуждения хранятся в контексте всегда), `image_max_bytes`, `accounts`. Они
  принимаются в `config.json` без ошибки, но на поведение не влияют; `request_extra`, `service_tier`,
  `reasoning_effort`, `send_reasoning`, `max_output_tokens`, `context_window`, `max_cost_usd`, `bash_timeout_s`,
  `tool_output_max_chars`, `compaction`, `pricing_per_token`, `provider`, `api_base`, `api_key_env`, `auth` —
  применяются.
- **`meta.json`**: ядро пишет счётчики в `<сессия>/meta.json`; `freehand-harbor` копирует его в
  `.state/meta.json` после каждого хода (по событию счётчика) и в конце — чтобы адаптер читал привычный путь.
- **Нет `prompt.md` в загрузке**: системный промпт берётся из `Freehand.Core` (встроенный ресурс); файл
  оригинала в контейнер не кладётся.
- **Проверка**: `freehand-harbor` собран и проверен локально против подставного OpenAI Chat Completions на
  `127.0.0.1` (вызов оболочки, `log/result.md`, `.state/meta.json`, стоимости по `pricing_per_token`).
  Самодостаточная сборка `linux-x64`, `harbor run` и Docker-контейнер задачи **не проверялись**: в окружении
  подготовки порта нет linux-runtime-пакетов .NET и нет Harbor/Docker.
