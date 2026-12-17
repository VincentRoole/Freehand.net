# Сверка Freehand.NET с оригиналом FreeHand (второй раунд порта)

Состояние порта: `master` коммит `c735b11` (ядро `2f97b3c`, провайдеры `8a63c32`, интерфейс `6df499d`,
веб-сервер `061ee1c`, веб-фронтенд `11a4dbf`, ACP/каталог/превью `553da49`) плюс изменения этого раунда:
`desktop/**`, `src/Freehand.Harbor`, `integrations/harbor`, `docs/**`, README. Оригинал — только для чтения
`F:\AIWork\Freehand.net\.reference\FreeHand` (коммит `f0e2395`); пути ниже даны от его корня, пути порта — от
корня репозитория.

Оценки: **совпадает**, **отличается намеренно** (Windows/.NET/`IChatClient`/C#-сервер), **ещё уступает**
(расхождение, которое видно модели или человеку), **не применимо** (в порте нет такой подсистемы или она вне
переноса). Первый отчёт (для коммита `82957a4`) заменён этим: его выводы «порт не умеет откат, повторы, сжатие,
кэш, рассуждения» больше не верны.

## Краткий вывод

- Ядро (`Freehand.Core`) теперь закрывает почти все пробелы первого отчёта: `last_good` и откат правки,
  восстановление пар «вызов — результат», повторы HTTP/потока с `Retry-After`, сжатие контекста (порог, край окна,
  переполнение, `context_full`), `max_turns`/`max_cost_usd`, `status_line`-счётчик в `<сессия>/meta.json`,
  `max_output_tokens`-подобные статусы, блок `<context>` с окружением и `AGENTS.md`/`CLAUDE.md`, сохранение полного
  вывода в `log/outputs/`, двухуровневая память `MEMORY.md`, `pre_bash`/`post_bash`/`post_turn` хуки пользователя,
  заметки об обрезанном ответе и прерывании, пустые ответы (3 попытки), отказ классификатора (`stopped_refusal`),
  трёхсоставная формула стоимости с записью в кэш и длинным тарифом.
- Провайдеры (`Freehand.OpenAI`, `Freehand.Anthropic`) дают ключ кэша/заголовок сессии, точки `cache_control`,
  усилие рассуждений по умолчанию `high` (включая `off/xhigh/max`), возврат и сохранение рассуждений
  (`reasoning.encrypted_content`, подписанные thinking-блоки Anthropic, `reasoning_content`/`reasoning_details`
  Chat Completions), понятные ошибки и разбор `Retry-After`; Responses API добавлен отдельным провайдером.
- Интерфейсы: TUI `freehand-agents` (команды пользователя, `@файл`, `!команда`, снимки и `/undo`/`/rewind`,
  экспорт, статистика, Git, хуки, MCP, голос, подсказки), веб-сервер `freehand-web` с оригинальным фронтендом
  `wwwroot`, ACP-сервер `freehand.acp`/`Freehand.Acp`, каталог моделей/иконок и HTML-превью.
- Настольная оболочка `desktop/` перенесена на Electron и запускает C#-`freehand-web`; Python-рантайма в ней нет.
- Harbor-адаптер перенесён как `src/Freehand.Harbor` (рантайм в контейнере) + питоновский шим
  `integrations/harbor` (требование самого Harbor); см. `integrations/harbor/README.md`.
- Остались расхождения: см. раздел «Ещё уступает». Главные: нет политики окружения оболочки
  (`shell_environment_policy`) и `FREEHAND_SESSION` в ядре, нет безграничного ожидания сети/бюджета повторов и
  `stream_idle_timeout_ms`, нет `cache_keepalive` Anthropic; веб-сервер не умеет встроенный терминал, файловые
  снимки/откат, подсказку следующего сообщения и MCP-обнаружение инструментов; бренд/тема
  терминала (`brand.py`, `style.py`, `terminal_theme.py`) в Host TUI не перенесены.
- GitHub Copilot и Google Vertex AI добавлены: Copilot идёт через собственный JSON-RPC-мост к официальному
  Copilot CLI (`src/Freehand.Auth/Copilot*.cs`, [copilot.md](copilot.md)), Vertex — через чистый .NET
  (`GoogleAuth`, OAuth loopback, Gemini Chat Completions и Claude Messages в Vertex-форме,
  [google-vertex.md](google-vertex.md)). Остающиеся ограничения: у Copilot измеренное окно контекста не
  сохраняется между перезапусками (переизмеряется), у Google не поддержаны ADC-типы `external_account` и
  `impersonated_service_account`.

## Сводная таблица

| Область | Совпадает | Отличается намеренно | Ещё уступает | Не применимо |
|---|---|---|---|---|
| Ядро: промпт, средство `bash`, цикл | промпт, схема и описание `bash` (длинное описание сохранено), статус команды, обрезка с путём к полному выводу, заметки harness, пустые ответы, обрезанный ответ, отмена, лимиты, `<context>`, картинки пользователя (`AgentImage`, `RunAsync/RunTurnAsync(text, images)`, `QueueMessage(text, images)`, заморозка в `image-blobs`) | `pwsh` на Windows без Git Bash, `context.json` вместо `transcript.json`, `IChatClient` без потокового ядра, `$type: data` для картинок, заметки одним user-сообщением | окружение оболочки без фильтра; `FREEHAND_SESSION` не задаётся; `Interactive`-режим Host не включает `INTERACTIVE_NOTE`/прогресс; Host не перекодирует большие картинки (только бюджет) | `accounts`/`gateway` как в оригинале (частично в Web) |
| Откат, пары, сжатие | `last_good`, откат при 400/422, ремонт пар, сжатие по порогу/краю/переполнению, архив `compaction-*.json`, `context_full` | формат `context.last_good.json` — сериализация `ChatMessage` | — | — |
| Повторы и ошибки | 5xx/408/409/429 с экспонентой, `Retry-After`, отказ локального адреса после 3 попыток, коды без повтора, понятные тексты ошибок | счётчики `request_max_retries`/`stream_max_retries` в `AgentOptions` | нет `retry_budget_s`, `unbounded_connection_retries`, `stream_idle_timeout_ms`, `cache_keepalive_s/max` | — |
| Счётчик и стоимость | строка счётчика, `meta.json` (ход, токены, стоимость, `t0`), встроенная таблица цен, длинный тариф, запись в кэш | формат meta-файла, `cost_known` шлюза не берётся | — | — |
| Провайдеры | Responses API, Anthropic Messages, Chat Completions; кэш промпта; рассуждения и их возврат; ошибки; `send_reasoning`; `request_extra`; `service_tier`; `max_output_tokens`; GitHub Copilot (официальный Copilot CLI, JSON-RPC, одноразовые сессии с импортом истории); Vertex AI Gemini и Claude (ADC, OAuth loopback, Bearer-токен) | SDK-пакеты MEAI/OpenAI/Anthropic вместо ручного HTTP; Copilot — собственный JSON-RPC-мост к официальному CLI, а не Python/Node SDK; Vertex — чистый .NET без `google.auth` и `AnthropicVertex` | у Copilot окно контекста из runtime не сохраняется в `config.json`/`meta` между перезапусками (переизмеряется); у Google не поддержаны ADC-типы `external_account`/`impersonated_service_account`; Web не применяет `model_options`/`request_extra`/`service_tier` к запросу | WebSocket-режим |
| Память, скиллы, проект | `MEMORY.md` двух уровней, случайная граница блока, доверие к папке, `<context>` с `AGENTS.md`/`CLAUDE.md` и скиллами, `SKILL.md` | формат блока памяти/контекста, `MEMORY.md` читает и Web, и Host | — | — |
| Хуки | `Microsoft.Agents.AI.AgentHooks` (8 точек), режим наблюдения и принуждения, хуки пользователя `~/.freehand/config.json` (`on_session_start`, `pre_bash`, `post_bash`, `post_turn`) | заглушки по умолчанию, `Enforce=false` | `Transform` не применяется обратно (описано в README) | — |
| Valkey | хранилище, синхронизация памяти/скиллов, `kv`, история `--harness`, пароль только из env/Local | реализация на `Valkey.Glide`/`Microsoft.Agents.AI.Valkey` | — | — |
| TUI (`freehand-agents`) | OpenCode-подобный ввод, история, `/model`, `/thinking`, `/mcp`, `/skills`, `/skill`, `/context`, `/details`, `/clear`; команды пользователя, `@файл`, `!команда`, `/undo`, `/rewind`, `/export`, `/stats`, `/git`, `/commit`, `/push`, `/pull`, `/branch`, `/worktree`, `/merge-back`, `/connections`, `/suggest`, голос | ANSI-палитра из 16 цветов, свой баннер | нет `brand.py` (braille-логотип), `style.py` (палитры dark/light, `/theme`), `terminal_theme.py` (OSC 11/2031); Host не ставит `Interactive=true` (нет прогресс-заметок и снятия лимита ходов) | — |
| CLI `freehand` | один ход, `-p`, `-C`, `--session`, `--timeout`, `--context-window`, цены, память, Valkey, `kv`, справка | только Chat Completions через OpenAI SDK | нет `login`, `models --sync`, `web`, `acp`, `gc` как подкоманд | — |
| Веб-сервер `freehand-web` | протокол `/api/*`, токен, билеты, SSE, сессии, настройки, подключения, поиск, файлы/PDF/картинки, CSV, Git-панель, экспорт, корзина, рабочие каталоги, статика оригинала; вход ChatGPT/Copilot/Google, пресеты и credential/ready для Vertex | ASP.NET Core/Kestrel вместо `http.server`; `workbench-ui.json` вместо SQLite; JSON-конфиг настроек | нет `--background`/`web.json`/простоя; терминал, снимки/откат/файловые изменения, подсказка `/api/sessions/.../suggestion`, MCP-инструменты | — |
| ACP `Freehand.Acp` | JSON-RPC 2.0 stdio, `initialize`, `session/new`, `session/prompt`, `session/cancel`, `session/load`, MCP-мост, лимиты кадров/сессий | ядро не потоковое: текст одним `agent_message_chunk`, вывод команды итоговым `tool_call_update` | нет событий повтора, статусов `stopped_refusal`/`context_full`, `retry`/`transport_fallback` | отдельного `freehand acp` в CLI нет — есть программа `Freehand.Acp` |
| Каталог и превью | `model-metadata.json`, `model-icons.json` (sha256 совпадает), `ModelMetadata`, `ModelIcons`, `HtmlPreviews` | встроенные ресурсы; `Freehand.Preview` как часть `Freehand.Acp/Preview` | — | — |
| Desktop `desktop/` | окно, меню и горячие клавиши, своя карточка уведомления со звуком, восстановление черновиков, слежение за сервером/перезапуск, проверка обновлений, `development.js` | запускает `freehand-web --port 0 --cwd` и сам останавливает его при выходе (у `freehand-web` нет фонового режима); обновления настраиваются и без ленты честно деградируют | сборка/запуск Electron, упаковка и обновления не проверены в этом окружении; нет фонового переживания сервером закрытия окна | Python-бандл PyInstaller, `bundle_entry.py` |
| Harbor | поток «загрузить каталог сессии → `src/run.sh` → `.state/meta.json` → скачать» | рантайм в контейнере — C#-`freehand-harbor`, а не Python | `prompt_cache_key=false` не отключается ядром; `harbor`/Docker не проверялись | — |
| Не переносилось | — | — | — | `runtime/pylaunch.py`, TUI-модули Python, `install.sh`, workflow релизов |

## Подробно по областям

### 1. Ядро (`src/Freehand.Core`)

| Оригинал | Порт | Оценка |
|---|---|---|
| `prompt.md`, 4 абзаца; `INTERACTIVE_NOTE`, `ProgressReminder.Prompt` | `src/Freehand.Core/prompt.md` с подстановками `{memory}`, `{tool_name}`, `{transcript_path}`, `{image_part}`, `{project_path}`; `InteractiveNote` при `AgentOptions.Interactive`; `Progress.cs` (порог 5 молчаливых ответов / 60 с, максимум 3 напоминания) | совпадает |
| Средство `bash`: схема `command`/`timeout_s`/`description`, длинное описание `description`, таймаут 1..86400, `bash -lc`, вывод в файл и обрезка 40 000 с путём `log/outputs/tNNN_cK.txt` | `Agent.cs`: то же, обрезка с `…[N chars truncated; full output: PATH]…`, полный вывод в `<сессия>/log/outputs/tNNN_cK.txt`; на Windows без Git Bash — `pwsh` | совпадает / отличается намеренно |
| `tool_specs(user)` — имя пользователя в описании | нет имени пользователя (команды идут от текущего) | отличается намеренно |
| `shell_environment_policy` (`inherit`, excludes/include_only/set), `FREEHAND_SESSION` в окружении команды | `Shell.cs` наследует окружение целиком, добавляет `LANG=C.UTF-8`; политика не применяется, `FREEHAND_SESSION` не ставится | **ещё уступает** |
| Файл контекста: правка подхватывается по SHA-256, `last_good` после принятого запроса, откат при 400/422, ремонт пар при загрузке и 400 «unpaired», атомарная запись | `Agent.cs`: `context.json`, `context.last_good.json`, `TryRestoreLastGood`, `RepairToolPairs`, `WriteFileAtomic`; формат — сериализация `ChatMessage` MEAI | совпадает (формат отличается намеренно) |
| Сжатие `compaction.py`: сводка по разделам, последние 20 000 токенов, границы пар, архиваривание, порог/край окна/переполнение, `context_full` | `Compaction.cs` + `Agent.CompactContextAsync`: `CompactionOptions` (Enabled, ThresholdTokens, ReserveTokens=16384, KeepRecentTokens=20000), архив `log/outputs/compaction-*.json`, статус `context_full`, `CompactionEvent` | совпадает |
| Лимиты `max_turns` (1000, в интерактиве снят), `max_cost_usd`, статусы `stopped_max_turns`/`stopped_max_cost` | `AgentOptions.MaxTurns=1000`, `MaxCostUsd`, проверки до и после сжатия, статусы `stopped_max_turns`/`stopped_max_cost`; в интерактиве (`Interactive=true`) лимит ходов снят | совпадает |
| Пустой ответ: до 3 повторов без записи в контекст | `Agent.cs`: `emptyReplies >= 3` → статус `error` | совпадает |
| Обрезанный ответ (`incomplete`): ещё ход и заметка | заметка `[harness] the model response was cut off: {"reason":"length"}` | совпадает |
| Отказ классификатора: ничего не сохранять, `stopped_refusal` | `ChatFinishReason.ContentFilter` → `stopped_refusal` без записи ответа | совпадает |
| Отмена: результаты открытым вызовам и заметка `[harness] the user interrupted your previous turn.` | `[cancelled by the user]` + та же заметка | совпадает |
| Повторы: `request_max_retries` 4 (5xx), `stream_max_retries` 5 (408/409/429/обрыв), `Retry-After`, локальный отказ после 3 попыток, `retry_budget_s`, `unbounded_connection_retries`, `stream_idle_timeout_ms` | `Agent.CallModelAsync`: экспонента от 0,2 с с джиттером, `Retry-After`, 5xx → request-счётчик, 408/409/429 и сетевые → stream-счётчик, локальный отказ → 3 попытки; `retry_budget_s`, безграничное ожидание сети и таймаут простоя не реализованы | **ещё уступает** (частично) |
| Ошибки по статусу, `FailureText` | `ModelErrors.cs`: разбор тела, коды без повтора, понятные тексты, «ничего не слушает по адресу …» | совпадает |
| Стоимость: встроенная таблица `PRICING`, `pricing_per_token`, длинный тариф, запись в кэш, `cost_usd` шлюза | `ModelPricingTable.cs` + `AccountUsage`: обычный/кэш/запись/выход, длинный тариф (`LongContextAbove`), `cost_usd` из ответа шлюза не берётся | совпадает / малая уступка |
| Счётчик и `.state/meta.json` (ход, токены, стоимость, `t0`) | строка `MeterLine()` и `<сессия>/meta.json` (путь отличается: не `.state/`); переживает перезапуск (`LoadMeta`/`SaveMeta`), `status_line` всегда включён | совпадает (путь отличается) |
| `<context>`: окружение, личный `~/.freehand/AGENTS.md`, проектные `AGENTS.md`/`CLAUDE.md` до корня git в доверенной папке, список скиллов | `ProjectContext.cs` (`BuildContextBlock`, `Trust`, `SetTrust`, `ProjectFiles`), `Agent` вставляет блок при `IncludeContextBlock` и `ProjectInstructions`; CLI спрашивает доверие в интерактиве | совпадает |
| Картинки пользователя (`submit(text, images)`), восстановление при отказе API | `AgentImage` + `RunAsync/RunTurnAsync(text, images)` и `QueueMessage(text, images)`; `FreehandAgent` передаёт `DataContent` из сообщений в ядро, Web — картинки в `RunTurnAsync`; заморозка в `<сессия>/image-blobs/<sha256>` | **совпадает** (кроме автоматического удаления картинок, отвергнутых API) |
| Заметки harness отдельными сообщениями, роли developer/system | все заметки и счётчик — user-сообщение | отличается намеренно (`IChatClient`) |
| Межпроцессная блокировка `flock`, подхват чужого `sync` | только флаг `Running` в сессии `FreehandAgent` | **ещё уступает** (низкая) |
| Память `MEMORY.md` | `Agent` читает глобальный и проектный файлы случайно размеченным блоком, лимит `MemoryMaxChars` (20 000), ссылки не читаются; `FreehandPaths` | совпадает |
| Хуки `on_session_start`/`pre_bash`/`post_bash`/`post_turn` из `~/.freehand/config.json`, запрет команды ненулевым кодом | `Freehand.Core/UserHooks.cs` + `FreehandHooks` (AGENT-HOOKS-0.1); `pre_bash` подключён к `AgentOptions.PreBashHook` в `-p`, TUI и Web (работает в обоих режимах AGENT-HOOKS, причина уходит модели, строка — в журнал и ленту), `post_bash` не вызывается для заблокированной команды | совпадает |
| Прогресс-инструкции в интерактиве по умолчанию | `AgentOptions.ProgressUpdates ?? Interactive`; CLI ставит `Interactive = prompt is null`; Host/Web `Interactive` не выставляют — в TUI прогресс-заметок нет | **ещё уступает** (Host) |

### 2. Провайдеры (`Freehand.OpenAI`, `Freehand.Anthropic`)

| Оригинал | Порт | Оценка |
|---|---|---|
| Три API: Responses, Anthropic Messages, Chat Completions | `OpenAIResponsesChatClientProvider`, `AnthropicChatClientProvider`, `OpenAIChatClientProvider`, зарегистрированные в `FreehandSettings.Types` | совпадает |
| Кэш промпта: `prompt_cache_key` + заголовок `session_id`; Chat `x-session-id`; Anthropic `cache_control` + до 3 последних точек; OpenRouter `anthropic/*` | `OpenAIResponsesProviderClient`, `OpenAIChatCompletionsClient`, `AnthropicCache.cs`; тесты `ProviderCacheTests` | совпадает |
| Рассуждения: `reasoning_effort=high` по умолчанию, `off/xhigh/max`, адаптивное мышление Anthropic, поля по вендорам Chat, `reasoning_content`/`reasoning_details` | `ProviderSupport.ResolveReasoningEffort`, `ChatVendor.cs`, `AnthropicProviderChatClient`, тесты `ProviderReasoningTests` | совпадает |
| Сохранение рассуждений между ходами: зашифрованные reasoning Responses (`store:false`, `include: reasoning.encrypted_content`), подписанные thinking-блоки, redacted, `reasoning_content` | `OpenAIResponsesInput.cs`, `AnthropicProviderChatClient`, конвертация `TextReasoningContent`; переживает запись/чтение `context.json` | совпадает |
| `send_reasoning`, `request_extra`, `service_tier`, `max_output_tokens`, `accounts` | `ChatVendor.SendsReasoning`, `ProviderOptions.GetObjectFields`, `service_tier`, `max_output_tokens`, `ProviderTransport.Deployment` | совпадает |
| `cache_keepalive_s`/`cache_keepalive_max` Anthropic во время команд | нет | **ещё уступает** |
| Ошибки провайдеров, `Retry-After`, без утечки ключа | `OpenAIRequestException`, `AnthropicRequestException`, `ProviderTests` | совпадает |
| WebSocket-транспорт Responses | нет | не применимо (вне переноса) |
| GitHub Copilot: официальный runtime, device flow с согласием на файл, `copilot-status.json`, одноразовые сессии SDK (`session.create` + `history.importConversation` + `sendMessages` с `maxToolTurns: 1`), `models.list`, `logout`, отказ при managed settings | `src/Freehand.Auth/Copilot*.cs` (`Copilot`, `CopilotBridge`, `CopilotTurn`, `CopilotRpcClient`, `CopilotRuntime`, `CopilotChatClientProvider`); Host `login/logout/status/models/check`, Web `/api/login`/`logout`, `ModelDiscovery`, `Connections`; тесты `CopilotTests`, `CopilotBridgeTests`, `AuthGapHostTests`, `AuthGapWebTests`; живая проверка с официальным CLI 1.0.128 (протокол v4) | закреплён CLI 1.0.119 (как Python SDK), C#-мост сам скачивает runtime при первом использовании; окно контекста не сохраняется между перезапусками | сам runtime и подписка Copilot требуют сети и входа GitHub | — |
| Google Cloud / Vertex AI: ADC (`GOOGLE_APPLICATION_CREDENTIALS`, gcloud файл, метаданные GCE), refresh `authorized_user`/`service_account` (JWT RS256), scope `cloud-platform`, OAuth loopback PKCE с записью ADC, Gemini через OpenAI-совместимый Chat Completions, Claude через Messages API в форме Vertex (`anthropic_version: vertex-2023-10-16`, `:rawPredict`/`:streamRawPredict`, модель в пути), повтор при 401, `login vertex`/`vertex-claude`, Web-пресеты `places`/`address`/`signin`, credential/ready и guidance по моделям | `src/Freehand.Auth/GoogleAuth.cs`, `GoogleOAuth.cs`, `GoogleVertexChatClient.cs`; `src/Freehand.Anthropic/VertexAnthropicChatClientProvider.cs`; Host `LoginCommands`/`ConnectionsStore`/`ModelsCommands`, Web `Connections`/`WebHubAuth`/`WebHubSettings`/`ModelDiscovery`; тесты `GoogleAuthTests`, `VertexProviderTests`, `AuthGapHostTests`, `AuthGapWebTests` | OAuth-клиент — публичный клиент установленного приложения Google Cloud SDK (как gcloud), переопределяемый переменными; вместо `AnthropicVertex` SDK — переписывающий HTTP-обработчик поверх Anthropic SDK | ADC-типы `external_account`/`impersonated_service_account` не поддержаны; Vertex не отдаёт список моделей (ID вводится вручную) | — |

### 3. CLI `freehand` (`src/Freehand.Cli`)

Совпадает: один ход `-p` (активность в stderr, итог в stdout), интерактивный цикл строк, `-m`, `--base-url`,
`-C`, `--session`, `--timeout`, `--context-window`, `--price-in/--price-out/--price-cached`, `--no-memory`, `kv`,
подсказка `FREEHAND_API_KEY`/`OPENAI_API_KEY`, вопрос о доверии к папке, счётчик и полный вывод команд.
Отличия: только OpenAI Chat Completions (`ChatClient`), нет `login`, `models --sync`, `web`, `acp`, `gc` как
подкоманд CLI (веб — отдельная программа `freehand-web`, ACP — `Freehand.Acp`).

### 4. TUI `freehand-agents` (`src/Freehand.Agents.Host`)

Совпадает по смыслу: TUI OpenCode (лента, редактор, история, `Tab`, `Alt+Enter`, статус-бар с полосой контекста),
`Ctrl+P/Ctrl+M` выбор модели, `/help`, `/model`, `/thinking`, `/voice`, `/mcp`, `/skills`, `/skill`, `/context`,
`/details` (SQLite-детализация), `/clear`, `/exit`, `/undo`, `/rewind`, `/export` (HTML/Markdown), `/stats`
(Freehand, Codex, Claude Code, `--by-model`), `/git`, `/commit`, `/push` (план и подтверждение), `/pull`
(`--ff-only`), `/branch`, `/worktree`, `/merge-back`, `/connections`, `/suggest`; пользовательские команды
`/init`, `/review`, `~/.freehand/commands/*.md`, `@файл`, `!команда`, `!!команда`; вложения и картинки
(`Attachments.cs`, `ClipboardImage.cs`, `Inputs.cs`): `Ctrl+V` ставит `[Image #n]`, пути картинок и вставленные
картинки уходят в модель многочастным сообщением ядра; во время хода `Enter` ставит сообщение в очередь ядра
(следующий шаг того же хода, `Agent.QueueMessage`/`FreehandAgent.QueueMessage`), `↑` на пустом вводе возвращает
последнее из очереди, сообщения с картинками возвращаются в ввод до конца хода, `Esc`/`Ctrl+C` останавливают ход;
`!команда` во время хода — в очередь, между ходами — `AddUserContext`; снимки `Snapshots.cs`; хуки пользователя
`UserHooks.cs` и AGENT-HOOKS (`HookStubs.cs`); MCP (`McpManager`, `McpTrust`); голос (`Freehand.Voice`); журнал Serilog с маской
секретов (`Journal.cs`); `--harness`, `--hyperlight`, `--mcp-skills`, `--auto-approve`, `--no-hooks`, `--plain`,
`--no-mcp`, `--trust-project-mcp`.

**Ещё уступает**:
- нет `brand.py` (braille-логотип и слоган), `style.py` (палитры dark/light, `/theme`, тематизация rich) и
  `terminal_theme.py` (опция 2031, OSC 11, автоопределение фона) — в Host только фиксированные ANSI-цвета
  (16 цветов) и свой баннер с «Freehand (OpenCode • …)»;
- Host не выставляет `AgentOptions.Interactive = true`, поэтому `INTERACTIVE_NOTE`, прогресс-инструкции и снятие
  лимита ходов в TUI не действуют (Core это умеет);
- голосовой ввод: локальный ASR (`Freehand.Voice`) есть, но проверялся только тестами; живого микрофона/модели в
  окружении подготовки порта не было.

### 5. Веб-сервер и интерфейс (`src/Freehand.Web`)

Совпадает: оригинальная страница `wwwroot` (app.js, workbench.js, panels.js, terminal.js, md.js, i18n, файловые
иконки и логотипы) без изменений; сервер на `127.0.0.1` с токеном, проверкой `Host`/`Origin`, билетами для
`images`/`queued-images`/`file`/`pdf`/`events`/`bootstrap.js`, CSP; SSE-поток событий сессии с `Last-Event-ID`,
`hello`, пропущенными событиями и пингом; сессии, проекты, закреплённые/архивные, корзина, рабочие каталоги
`workspaces`, поиск, настройки и соединения, ключи в `auth.json` (`api_keys`), список моделей, метаданные и
иконки моделей, файлы/PDF/картинки/CSV, Git-панель (status, diff, stage/unstage/discard, commit, push с `expect`,
pull, fetch, ветки, worktree, stash, remote, PR), экспорт HTML/Markdown, `scripts`/`skills`/`advanced`/`health`,
`branch`, `flag`, `title`, очередь/steer/unqueue, `interrupt`, `file-action` (открыть в редакторе/папке),
`save-as`/`promote`, `workbench-ui` (JSON-файл). Картинки сообщения (`images`/`pictures`) уходят в ядро
(`RunTurnAsync(text, images)`), `mode=steer` во время хода кладётся в inbox ядра (`Agent.QueueMessage`) и
доставляется на следующем шаге того же хода (событие `user` с `queued=true` и журнал), `mode=queue` — отдельным
ходом после; `unqueue` забирает steer из inbox, пока модель его не прочитала; `!command` с `share` — контекст без
хода (`AddUserContext`) между ходами или очередь ядра во время хода; `pre_bash` из `~/.freehand/config.json`
подключён к `AgentOptions.PreBashHook`.

**Ещё уступает** (видно в интерфейсе):
- встроенный терминал: `/api/workbench/terminal` отвечает «Integrated terminals are not available…» (на Windows —
  «require macOS or Linux»), `/api/workbench/terminals` всегда пуст;
- снимки файлов: `changes`, `rewind-preview` возвращают `off: "File checkpoints are not available in Freehand.NET."`,
  `revert-files`, `put-back`, `undo`, `rewind` отклоняются 409; ветвление разговора (`branch`) работает;
- `/api/sessions/{id}/suggestion` отвечает `disabled` — подсказка следующего сообщения выключена;
- `/api/mcp/{name}/tools` отвечает 502 «MCP tool discovery is not available…» (настройка серверов в Settings есть);
- `/api/login` поддерживает `chatgpt`, `copilot` (согласие `consent` → device flow) и `google`/`vertex`
  (loopback OAuth); `/api/logout` удаляет вход `copilot`; `/api/workbench/limits-install` — «not available»;
  `ResolveChatClient` создаёт Copilot- и Google Vertex-клиенты для соответствующих подключений;
- поле `openai-responses` в настройках Web фактически обслуживается `OpenAIChatClientProvider` (Chat Completions),
  а не `OpenAIResponsesChatClientProvider`; `model_options`, `request_extra`, `service_tier` в Web-сессии к
  запросу не применяются (в отличие от Host/CLI и `Advanced`-настроек, которые лишь сохраняются);
- нет фонового режима `--background`, `web.json`, автозавершения по простою и `stale` в `/api/ping` (это
  компенсирует desktop-оболочка, владеющая процессом);
- `StatePatch` (состояние интерфейса) хранит `workbench-ui.json` вместо SQLite и не учитывает `client`/`seq`
  ревизии (см. «workbench_state.py» ниже).

### 6. ACP (`src/Freehand.Acp`, `Freehand.Preview`)

Совпадает: JSON-RPC 2.0 на stdio, `initialize` (v1), `session/new`, `session/prompt`, `session/cancel`,
`session/load` (повтор истории без исполнения), текстовые/ресурсные/встроенные/image-блоки, MCP-серверы клиента
(stdio и Streamable HTTP, имена, коллизии с глобальными), `AcpMcpBroker`/`AcpMcpBridge`/`AcpMcpCli`, лимиты
16 МиБ на кадр, 64 сессии, 64 MCP-сервера, ограниченная очередь вывода, `AcpFiles`, `AcpImageChatClient`.
Отличия: ядро порта не потоковое (текст одним `agent_message_chunk`, вывод команды — итоговым
`tool_call_update`), нет событий `retry`/`transport_fallback` и статусов `stopped_refusal`/`context_full`;
`session/load` и MCP-заметки работают через `AcpSession` (см. `src/Freehand.Acp/README.md`). Точка входа —
программа `Freehand.Acp` (`dotnet run --project src/Freehand.Acp` или собранный `Freehand.Acp`), а не подкоманда
`freehand acp`. Подробности: [docs/acp.md](acp.md).

### 7. Каталог, превью, голос

- `src/Freehand.Catalog`: `ModelMetadata` и `ModelIcons` поверх встроенных `Data/model-metadata.json` и
  `Data/model-icons.json` — данные и лицензия совпадают с оригиналом по sha256, сети не требуется.
- `src/Freehand.Acp/Preview` (`Freehand.Preview`): `HtmlPreviews` — loopback-сервер на `127.0.0.1:0`, грант на
  каталог, только разрешённые типы, до 30 МБ, CSP `sandbox allow-scripts` без `allow-same-origin`, проверка `Host`;
  покрыт `HtmlPreviewTests`, но в `Freehand.Web`/`Freehand.Acp` пока не подключён.
- `Freehand.Voice`: локальный голосовой ввод (WASAPI-захват, ресемплинг, мел-спектрограмма, ONNX-модель GigaAM,
  словарь терминов); живьём не проверялся.

### 8. Desktop (`desktop/`)

Перенесены `main.js`, `preload.js`, `recovery.js`, `updates.js`, `development.js`, `notice*.js/html`,
`build/icon*.png`, `entitlements.mac.plist`, `scripts/dev-app.js`, `scripts/release-updates.js`, `package.json`.
Адаптация: `main.js` ищет и запускает `freehand-web` (`--port 0 --cwd <папка>`), разбирает строку
`Freehand web is running: http://127.0.0.1:<порт>/?token=…` (и на будущее JSON `{"url","stale"}`), владеет
процессом и останавливает его через `/api/shutdown` при выходе; `development.js` берёт страницу из
`src/Freehand.Web/wwwroot`; `updates.js` читает ленту из `package.json` (`freehandUpdateApi`,
`freehandUpdateReleases`) или `FREEHAND_UPDATE_API`/`FREEHAND_UPDATE_RELEASES` и без ленты отвечает «Updates are
not configured for this build», а при недоступном `electron-updater`/сети предлагает ручную загрузку или
страницу релиза; `semver` имеет запасную реализацию, если `node_modules` не установлены. `bundle-cli.sh`,
`bundle_entry.py`, `render-icons.py` не переносились (Python). Подробности: `desktop/README.md`.

Не проверено: запуск Electron (`npm start`, `npm run smoke`), уведомления, восстановление окна, упаковка
`electron-builder`, `dotnet publish` самодостаточного `freehand-web` (в окружении нет linux-runtime-пакетов);
проверены `node --check` всех JS, `desktop/scripts/check.js`, логика `updates.js` и `recovery.js` в Node,
протокол `/api/ping`, `/api/shutdown`, `/api/workbench/state` — на собранном `freehand-web`.

### 9. Harbor, pylaunch, workbench_state, brand/style/terminal_theme

| Модуль оригинала | Что сделано | Статус |
|---|---|---|
| `integrations/harbor.py` | `src/Freehand.Harbor` (рантайм в контейнере: `config.json`/`task.md` → `Freehand.Core.Agent`, `log/result.md`, `log/harness.log`, `.state/meta.json`) + питоновский шим `integrations/harbor/freehand/integrations/harbor.py` с тем же потоком загрузки/запуска/опроса/скачивания и `publish.sh` | перенесено, проверено локально против подставного Chat Completions; Harbor/Docker и linux-публикация не проверялись; `prompt_cache_key=false` ядром не отключается |
| `runtime/pylaunch.py` | не нужен: C#-программы запускаются как обычные исполняемые файлы, рабочему каталогу нечего подменять в `sys.path`; `Freehand.Web`/`Freehand.Acp`/`Freehand.Harbor` — отдельные процессы | **не применимо** |
| `workbench_state.py` | `Workbench.StateRead`/`StatePatch` (JSON `workbench-ui.json`), `WorkbenchGet` `state`, `bootstrap.js`; проверяются `changes.Count <= 100`, длина ключа, ключи `UiKeys` + `freehand.*`, слияние словарей черновиков, удаление `null`, лимит 48 МБ на значение и 96 МБ в сумме | **семантика покрыта с отличиями**: нет SQLite и `revisions` (`client`/`seq` принимаются, но порядок ревизий не проверяется — последняя запись побеждает); `health.ui_bytes` — размер JSON-файла |
| `brand.py` | в Host только свой ANSI-баннер; braille-логотипа и слогана нет | **не перенесено** (зона Host TUI), известное отличие |
| `style.py` | в Host фиксированные ANSI-цвета; палитр dark/light, `/theme`, rich/prompt_toolkit-тем нет | **не перенесено** (зона Host TUI), известное отличие |
| `terminal_theme.py` | OSC 11/2031 и автопределение фона терминала не перенесены | **не перенесено** (зона Host TUI), известное отличие |

### 10. Безопасность (кратко; подробно — [security.md](security.md))

Совпадает: песочницы нет; каталог конкретной сессии и `~/.freehand/logs` (Host) на Unix создаются с режимом 0700
(`UserRead|UserWrite|UserExecute`), временный сценарий оболочки — 0600 и удаляется; доверие к папке для
`AGENTS.md`/`CLAUDE.md`/проектных скиллов; память/скиллы за ссылками не читаются; MCP проекта — только после
подтверждения и с очисткой опасных переменных; Git-чтение идёт с `-c core.fsmonitor=false`,
`--no-optional-locks`, `core.hooksPath` на пустое устройство и без `GIT_*` из окружения (`GitTools.cs`), хуки и
подпись запускают только подтверждённые человеком действия; push проверяет `expect`; `freehand-web` только на
`127.0.0.1` с токеном/билетами/проверкой `Host` и `Origin`, CSP и `nosniff`/`no-referrer`.
**Ещё уступает**: `shell_environment_policy` не применяется (ключи API видны любой команде модели); корень
`~/.freehand` создаётся без явного режима 0700, `auth.json` с ключами и `config.json` пишутся атомарно с правами
по умолчанию (umask), без явного 0600; Web-интерфейс не имеет снимков/отката файлов.

## Расхождения документации с кодом (найдено при сверке)

1. Старые `README.md`/`README.ru.md` говорили о .NET 10 и 71 тесте, не упоминали `Freehand.Web`, `Freehand.Acp`,
   `Freehand.Catalog`, `Freehand.Preview`, `Freehand.Harbor`, desktop и новые возможности ядра — обновлены.
2. `README.md`/`README.ru.md` обещали `/theme`, палитры и т.п. только у оригинала — в порте их нет (отражено как
   известное отличие).
3. `Freehand.Acp/README.md` и `AcpServerOptions` уже отмечали, что ядро не потоковое и не передаёт
   `FREEHAND_SESSION`; это подтверждено.
4. В `Workbench.AdvancedKeys` и `WorkbenchPost.Advanced` принимаются `shell_environment_policy`, `retry_budget_s`,
   `stream_idle_timeout_ms`, `unbounded_connection_retries`, `compaction`, `model_options`, но ядро/Web-сессия
   применяют из них не все (сохраняются в `config.json`; `Compaction` в Web-сессии не передаётся в `AgentOptions`).
5. `Freehand.Web` объявляет провайдера `openai-responses` (пресеты, `ConnectionsOverview`), но
   `WebHub.ResolveChatClient` для всего, кроме `anthropic`, создаёт `OpenAIChatClientProvider` (Chat Completions).
6. `desktop/package.json` версии `0.1.0` и пустые `freehandUpdateApi`/`freehandUpdateReleases` — проверка
   обновлений в сборке по умолчанию сообщает, что обновления не настроены.

## Найдено при проверке (не в зоне этого раунда)

- **`freehand-web` падает при остановке:** после `POST /api/shutdown` (и, вероятно, любого штатного выхода)
  `Program.cs` выходит из `Main`, `using var stop` освобождает `CancellationTokenSource`, а обработчик
  `AppDomain.CurrentDomain.ProcessExit` вызывает `stop.Cancel()` — необработанный `ObjectDisposedException`,
  код выхода `3762504530`, трассировка в stderr. Протокол при этом работает: `/api/ping`, `/api/workbench/state`,
  `/api/shutdown` отвечают 200, страница открывается. `desktop/main.js` не считает код выхода после shutdown
  ошибкой; исправление — в `src/Freehand.Web/Program.cs` (зона владельца Web).
- **`wwwroot` не копируется в `bin/Debug/net11.0/`** при обычной сборке (`freehand-web` находит страницу, поднимаясь
  от каталога сборки до `src/Freehand.Web/wwwroot`); `dotnet publish` должен класть `wwwroot` рядом с бинарником —
  не проверялось (в окружении нет linux-runtime-пакетов и не запускалась публикация).

## Что не удалось проверить

- Живой запуск Electron-оболочки, уведомлений, воспроизведения звука и упаковки установщиков.
- Самодостаточную публикацию `freehand-web`/`freehand-harbor` под linux-x64 и `harbor run` в Docker.
- Реальные API моделей (все проверки — подставные HTTP-ответы/`IChatClient`), голосовой ввод с микрофоном и
  ONNX-моделью, Hyperlight-песочницу, живой сервер Valkey.
- Полный набор браузерных UI-тестов оригинала (в репозитории порта их нет; есть `scripts/check-web.mjs`).
