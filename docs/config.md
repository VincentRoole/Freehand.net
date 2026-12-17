# Настройки Freehand.NET

В порте три слоя настроек, как и в оригинале, но они разложены по программам:

| Где | Что | Программы |
|---|---|---|
| `src/Freehand.Agents.Host/appsettings.json` + `appsettings.Local.json` | подключения провайдеров, модели и лимиты, MCP, память, хуки, Valkey, голос, журнал | `freehand-agents` |
| `~/.freehand/config.json` (`FREEHAND_HOME`) | настройки новых сессий и интерфейса, соединения Web, доверие к папкам, пользовательские хуки | `freehand-web`, desktop, `freehand`, `freehand-agents` (часть ключей), `Freehand.Acp` |
| переменные окружения | ключи API, выбор модели/адреса, Valkey, `FREEHAND_HOME` | все программы |

`FREEHAND_HOME` по умолчанию — `~/.freehand`. Файлы сессий и настройки — в раскладке оригинала:
`config.json`, `auth.json`, `sessions/<id>/`, `workspaces/`, `trash/`, `skills/`, `commands/`, `MEMORY.md`,
`logs/`, `workbench-ui.json`. Сессия содержит `session.json`, `config.json`, `context.json`,
`context.last_good.json`, `meta.json`, `prompt.md`, `messages.json`, `images/`, `log/` (`outputs/`,
`journal.jsonl` у Web), `.state/`.

## `freehand-agents`: `appsettings.json`

Пример (сокращённо; полный — `src/Freehand.Agents.Host/appsettings.json`):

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

- `Type` — имя провайдера из `FreehandSettings.Types`: `OpenAI` (Chat Completions), `OpenAI Responses`
  (Responses API), `Anthropic` (Messages API).
- `Provider` и `Model` — выбранное подключение и модель; `Models[]` — список моделей подключения (массив, а не
  словарь, чтобы `:` и `/` в идентификаторах не ломали ключи конфигурации). У модели опционально
  `ContextLimit`, `OutputLimit`, `InputPricePerMillion`, `OutputPricePerMillion`, `CachedInputPricePerMillion`,
  `ReasoningEffort` (`off`, `low`, `medium`, `high`, `extrahigh`, `xhigh`, `max`).
- `BaseUrl` — свой OpenAI/Anthropic-совместимый endpoint; подключению со своим `BaseUrl` ключ не обязателен.
- `ApiKey` хранится только в `appsettings.Local.json` (в `.gitignore`, копируется к программе, но не в
  публикацию) или в переменной `FREEHAND_APIKEY`.
- Прочие разделы: `McpServers` (`{ "имя": { "Command", "Args", "Url", "Headers", "Env" } }` —
  см. `McpManager`), `McpProviders` (`serper`, `mcp-search`: `Enabled`, `ApiKey`, `BaseUrl`), `SkillDirectories`,
  `Harness` (`Enabled`, `EnableFileAccess`, `EnableFileMemory`, `EnableTodoProvider`, `EnableAgentModeProvider`,
  `EnableWebSearch`, `MaxIterationsPerRequest`, `AutoApproveAllTools`, `EnableMcpSkills`, …), `Hyperlight`
  (`Enabled`, `Backend`, `ModulePath`), `Voice`, `Memory` (`Enabled`, `GlobalPath`, `ProjectPath`,
  `MaxChars = 20000`), `Hooks` (`Enabled = true`, `Enforce = false`), `Valkey` (см. ниже).
- `Serilog` — журнал: по умолчанию stderr и `%FREEHAND_HOME%/logs/freehand-.log` (в TUI — только файл).

Приоритет: `appsettings.json` → `appsettings.Local.json` → переменные `FREEHAND_*` → аргументы командной
строки. Переменная `FREEHAND_ИМЯ` соответствует `Freehand:Имя`, а `FREEHAND_Providers__openai__ApiKey` —
`Freehand:Providers:openai:ApiKey` (двойное подчёркивание — вложенность). `FREEHAND_APIKEY` и прежнее
`FREEHAND_API_KEY` — один ключ; `FREEHAND_MODEL`, `FREEHAND_BASE_URL`; для облачного OpenAI без своего ключа и
адреса дополнительно читаются `OPENAI_API_KEY`, `OPENAI_BASE_URL`, `OPENAI_MODEL`; для встроенных MCP-провайдеров
— `SERPER_API_KEY`, `MCP_SEARCH_API_KEY`, `MCP_SEARCH_BASE_URL`. Пароль Valkey — только
`FREEHAND_VALKEY_PASSWORD` или `appsettings.Local.json` (значение из `appsettings.json` игнорируется).

### Параметры `freehand-agents`

```text
freehand-agents -p "задача" [параметры]   одна задача: активность — в stderr, итог — в stdout
freehand-agents [параметры]               диалог (TUI OpenCode или --plain)
freehand-agents kv <команда> ...          хранилище ключей Valkey без модели

  -p, --prompt <текст>      задача без диалога
      --provider <имя>      подключение из Freehand:Providers
  -m, --model <id>          модель подключения
      --base-url <url>      свой endpoint
  -C, --workdir <каталог>   папка проекта (по умолчанию текущая)
      --session <файл.json> сериализованная сессия агента: существующий файл — продолжить
      --timeout <сек>       таймаут команды по умолчанию (120)
      --context-window <n>  окно контекста для счётчика
      --thinking <уровень>  off, low, medium, high, extrahigh (также xhigh/max)
      --plain, --no-tui     линейный ввод без TUI
      --no-mcp              без MCP-серверов
      --trust-project-mcp   запустить MCP-серверы проекта без вопроса (этот запуск)
      --no-memory           без MEMORY.md
      --harness             режим Microsoft.Agents.AI.Harness
      --hyperlight          микро-ВМ песочница (execute_code); --hyperlight-backend python|js|wasm,
                            --hyperlight-module <файл>
      --mcp-skills          удалённые скиллы (SEP-2640) в режиме --harness
      --auto-approve        автоматически одобрять вызовы инструментов в --harness
      --no-hooks            без AGENT-HOOKS (Freehand:Hooks:Enabled)
  -h, --help
```

## `freehand` (CLI)

Без файла настроек; всё через переменные и флаги: `-p "задача"`, `-m/--model` (`FREEHAND_MODEL`/`OPENAI_MODEL`),
`--base-url` (`FREEHAND_BASE_URL`/`OPENAI_BASE_URL`), `-C/--workdir`, `--session <каталог>`, `--timeout`,
`--context-window`, `--price-in`, `--price-out`, `--price-cached` (цены за миллион токенов), `--no-memory`,
`kv …`. Ключ API — только `FREEHAND_API_KEY` или `OPENAI_API_KEY`. Valkey включается `FREEHAND_VALKEY=<host:port>`
(пароль — `FREEHAND_VALKEY_PASSWORD`); скиллы в `freehand` не синхронизируются (`Skills = false`). Модель клиента —
OpenAI Chat Completions; вопрос о доверии к папке задаётся в интерактивном режиме и пишется в
`<FREEHAND_HOME>/config.json` (`projects`).

## `~/.freehand/config.json` (Web, desktop, сессии)

Один JSON-объект; ключи пишут настройки Web, `/api/settings`, `/api/workbench/advanced`, `/api/workbench/connection`,
`/api/trust` и `freehand` (доверие). Битый файл не заменяется умолчаниями: Web отвечает ошибкой в Service health
(`workbench/repair-config` умеет переименовать его в `config.<тики>.json` и начать с пустого).

Основные ключи верхнего уровня:

| Ключ | Значения | Что делает в порте |
|---|---|---|
| `provider` | `openai-responses`, `openai-chat`, `anthropic`, `copilot`, `github-copilot` (старое имя `copilot`) | выбор провайдера; Web создаёт Anthropic-клиент для `anthropic`, Copilot-клиент для `copilot` (официальный runtime), Google Vertex-клиент при `auth: google`, для остальных — `OpenAIChatClientProvider` (Chat Completions) или Responses |
| `model` | имя модели | уходит в запрос; по умолчанию `gpt-6.1-sol` / `claude-opus-5-5` |
| `reasoning_effort` | `off`, `low`, `medium`, `high`, `xhigh`, `max` | `ChatOptions.Reasoning` и поле усилия провайдера (по умолчанию `high`) |
| `api_base`, `api_key_env`, `auth` | URL, имя переменной, `auto`/`api_key`/`chatgpt`/`google`/`none` | адрес и откуда берётся ключ (`SessionStore.ApiKey`: сначала окружение, затем `auth.json`); для своего адреса без ключа отправляется `no-key`; `auth=none` разрешает пустой ключ; `auth=google` использует ADC Google Cloud (Vertex AI, см. [google-vertex.md](google-vertex.md)); `provider=copilot` — вход GitHub Copilot (см. [copilot.md](copilot.md)) |
| `bash_timeout_s` | 1..86400 | таймаут команды по умолчанию в Web-сессии |
| `context_window` | целое | окно контекста; для новой сессии берётся из `ModelData.ContextWindow` (кэш `models.json` → встроенный каталог → таблица) |
| `max_output_tokens` | целое | сохраняется; в Web-сессию как лимит ответа не передаётся |
| `request_extra`, `service_tier`, `model_options`, `gateway`, `compaction`, `shell_environment_policy`, `retry_budget_s`, `request_max_retries`, `stream_max_retries`, `unbounded_connection_retries`, `stream_idle_timeout_ms`, `image_max_bytes` | — | принимаются и сохраняются `Advanced`; Web-сессия применяет из них `image_max_bytes` (показ, проверка и бюджет картинок, уходящих в модель) и `reasoning_effort`/`context_window`/`bash_timeout_s`; `compaction` в `AgentOptions` Web-контроллера не передаётся; `gateway.api_base` используется при построении адреса |
| `progress_updates`, `next_question` | bool | сохраняются настройками; в Web подсказка `/suggestion` отвечает `disabled` |
| `project_instructions` | bool | разрешает проектные `AGENTS.md`/`CLAUDE.md` и проектную память в сессии (ставится по доверию к папке) |
| `connections`, `active_connection` | объект, строка | именованные подключения (`name`, `config`, `models`) и активное; `connection`/`connection-models` в workbench |
| `web_theme` | `system`, `light`, `dark` | тема страницы (`data-theme` в `/`) |
| `show_thinking`, `notify` | `titles`/`full`/`off`, `bell`/`system`/`off` | настройки страницы |
| `web_projects` | `{ "added": [...], "hidden": [...] }` | список проектов боковой панели |
| `project_scripts` | `{ "<папка>": [{ "name", "command", "setup" }] }` | проектные скрипты (до 30, команда одной строкой до 4000) |
| `mcp_servers` | `{ "<имя>": { "command", "args", "env" } \| { "url", "headers" } }` | MCP-серверы пользователя Web |
| `projects` | `{ "<ключ>": "trusted" \| "untrusted" }` | доверие к папкам (`ProjectContext.Trust`/`SessionStore.Trust`); ключ — корень git или папка |
| `hooks` | `{ "on_session_start"|"pre_bash"|"post_bash"|"post_turn": "команда" \| { "command", "timeout_s" } \| [...] }` | пользовательские хуки Host и Web (`Freehand.Core/UserHooks.cs`, только личный `~/.freehand/config.json`), таймаут 1..120 с (по умолчанию 15), ненулевой код `pre_bash` запрещает команду до её выполнения |

Ключи `compaction` (`enabled`, `threshold_tokens`, `reserve_tokens`, `keep_recent_tokens`), `request_max_retries`,
`stream_max_retries`, `retry_budget_s`, `unbounded_connection_retries`, `stream_idle_timeout_ms`,
`shell_environment_policy`, `send_reasoning`, `request_extra`, `service_tier`, `max_output_tokens`, `max_turns`,
`max_cost_usd`, `pricing_per_token`, `status_line` — родные ключи `config.json` оригинала; в порте
`freehand-harbor`/`Freehand.Core.AgentOptions` поддерживают часть из них (см. `integrations/harbor/README.md` и
`docs/parity-report.md`), а Web-сессия — только перечисленные в таблице выше.

## `auth.json` и ключи

```json
{ "api_keys": { "OPENAI_API_KEY": "sk-...", "ANTHROPIC_API_KEY": "sk-ant-..." } }
```

Имя переменной окружения → ключ. Переменная окружения процесса важнее сохранённого ключа. Веб-интерфейс сохраняет
ключ через `/api/login` или `POST /api/workbench/endpoint-key` (`auth.json`, атомарная запись). Вход ChatGPT
хранится в `auth.json` (`accounts`/`active`), GitHub Copilot — в официальном runtime под
`<FREEHAND_HOME>/copilot-sdk` (в `auth.json` только `copilot-status.json` рядом, без секретов), Google Cloud —
в ADC-файле gcloud/`GOOGLE_APPLICATION_CREDENTIALS`; `/api/login` поддерживает `chatgpt`, `copilot` (с
согласием `allow_plaintext`) и `google`/`vertex` (loopback OAuth). Файл `auth.json` создаётся с правами по
умолчанию (umask), без явного `0600`, как в оригинале — см. [security.md](security.md).

## Провайдеры Copilot и Google Vertex

- **GitHub Copilot**: `provider: copilot`, `auth: auto`, `api_base: https://api.githubcopilot.com`, модель по
  умолчанию `auto`. Вход — `freehand-agents login copilot [--allow-plaintext] [--default]`, список моделей —
  `freehand-agents models --provider copilot`; подробности и ограничения — [copilot.md](copilot.md).
- **Google Vertex AI**: `provider: openai-chat` (Gemini, модель `google/gemini-4-neon`) или `anthropic`
  (Claude, `claude-opus-5-5`) с `auth: google` и `api_base` вида
  `https://aiplatform.googleapis.com/v1/projects/<project>/locations/global[/endpoints/openapi]`. Вход —
  `freehand-agents login vertex --project <id>` / `login vertex-claude`, ADC, метаданные GCE или встроенный
  OAuth loopback; подробности — [google-vertex.md](google-vertex.md).

## Каталог моделей

- Встроенные `model-metadata.json` и `model-icons.json` лежат в `src/Freehand.Catalog/Data` (встроенные ресурсы;
  данные совпадают с оригиналом по sha256). Пути можно переопределить переменными `FREEHAND_MODEL_METADATA`
  и `FREEHAND_MODEL_ICONS` или `WebServerOptions`.
- `~/.freehand/models.json` — локальный кэш моделей: из него `ModelData` берёт окна контекста/возможности, если
  они есть; иначе — встроенный каталог и таблица известных окон. Команды синхронизации (`freehand models --sync`)
  в порте нет.

## Память

Глобальная `<FREEHAND_HOME>/MEMORY.md` и проектная `<рабочий каталог>/.freehand/MEMORY.md` — обычные Markdown-файлы;
модель правит их оболочкой. В начале новой сессии оба файла попадают в первое сообщение отдельным блоком со
случайной границей (данные, не системный промпт), лимит `MemoryMaxChars` (20 000 символов), ссылки не читаются.
Отключение: `--no-memory` у `freehand`/`freehand-agents`, `Freehand:Memory:Enabled=false` в appsettings; в Web
выключения нет, проектная память зависит от `project_instructions`.

## Valkey (необязательно)

Раздел `Freehand:Valkey` в `appsettings.json` (у `freehand` — только `FREEHAND_VALKEY=<host:port>`):

```json
"Valkey": {
  "Enabled": false, "Connection": "localhost:6379", "User": "", "UseSsl": false,
  "ConnectTimeoutMs": 500, "ResponseTimeoutMs": 1000, "KeyPrefix": "freehand", "ProjectId": "",
  "Memory": true, "Skills": true, "Kv": true, "KvMaxValueBytes": 262144,
  "HarnessChatHistory": false, "RetrySeconds": 60
}
```

Ключи: `freehand:global:memory`, `freehand:project:<id>:memory`, `freehand:{global|project:<id>}:skill:<имя>`,
`freehand:{global|project:<id>}:kv:<ключ>`, `freehand:history:<разговор>`. `<id>` — `ProjectId` или хеш пути
проекта. Синхронизация — до старта сессии и после каждой задачи; сравнение по трём версиям (файл, Valkey, хеш
в `valkey-sync.json`), конфликты сохраняют локальную копию (`MEMORY.local-<время>.md`,
`skills-conflicts/<имя>-<время>`). Сервер недоступен — работа на файлах с одним предупреждением.
Пароль — только `FREEHAND_VALKEY_PASSWORD` или `appsettings.Local.json`; удалённый адрес без пароля/TLS даёт
предупреждение. Ключи модели — подкоманда `kv` (у `freehand-agents` и у `freehand`):

```powershell
freehand-agents kv set notes/plan "шаг 1" --ttl 12h
freehand-agents kv get notes/plan
freehand-agents kv list notes/ --limit 50
freehand-agents kv del notes/plan --scope global
```

Ключ — до 200 символов `A-Z a-z 0-9 . _ : / -`; значение — до `KvMaxValueBytes`; пространство проекта по умолчанию.
Коды выхода: 0 — успех, 1 — ключа нет или значение велико, 2 — ошибка аргументов или хранилище выключено,
3 — сервер недоступен.

## Хуки

- **AGENT-HOOKS-0.1** (`Freehand:Hooks:Enabled`, `Freehand:Hooks:Enforce`, `--no-hooks`): восемь точек
  (`agent_startup`, `input`, `pre_model_call`/`post_model_call`, `pre_tool_call`/`post_tool_call`, `output`,
  `agent_shutdown`); по умолчанию наблюдение (`Enforce=false`) и заглушки, пишущие `⚑ hook <точка>` в журнал
  (`HookStubs.cs`).
- **Пользовательские хуки** `~/.freehand/config.json` → `hooks` (`on_session_start`, `pre_bash`, `post_bash`,
  `post_turn`): команды оболочки, выполняются от пользователя (`Freehand.Core/UserHooks.cs`). `pre_bash`
  подключается к `AgentOptions.PreBashHook` ядра в `-p`, TUI и Web (`CoreIntegration.PreBashHook` в Host,
  `UserHooks.PreBashHook` в Web) и срабатывает до выполнения команды: ненулевой код (или таймаут/сбой запуска)
  запрещает команду, причина (`stderr`, иначе `stdout`, до 1000 символов; иначе `hook exited with status N` или
  `hook timed out after Ns`) уходит модели как `bash: blocked by hook: …`, строка запрета — в журнал и ленту TUI.
  `post_bash` для невыполненной команды не вызывается. Пользовательские хуки — отдельный механизм, как в
  оригинале: работают в обоих режимах AGENT-HOOKS (`Enforce=false` их не отключает); `--no-hooks` /
  `Freehand:Hooks:Enabled=false` отключает и их.

## Harbor

`freehand-harbor` читает `$FREEHAND_SESSION/config.json` (ключи рантайма оригинала: `provider`, `model`,
`api_base`, `api_key_env`, `auth`, `reasoning_effort`, `pricing_per_token`, `workdir`, `bash_timeout_s`,
`tool_output_max_chars`, `max_turns`, `max_cost_usd`, `context_window`, `compaction`, `send_reasoning`,
`request_extra`, `service_tier`, `max_output_tokens`) и `task.md`. Подробности и известные отличия —
`integrations/harbor/README.md`.

## Чего в настройках порта нет

- `cache_keepalive_s`, `cache_keepalive_max`, `unbounded_connection_retries`, `stream_idle_timeout_ms`,
  `retry_budget_s` не влияют на ядро порта (часть сохраняется в Web Advanced);
- `model_catalog_url` и `freehand models --sync` отсутствуют;
- отдельного `freehand config`/`/theme` нет.
