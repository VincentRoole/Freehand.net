<div align="center">

# Freehand.NET

**Консольный и веб-агент для программирования на .NET 11: `Microsoft.Extensions.AI`, `Microsoft.Agents.AI` и MCP — с терминальным TUI, браузерным интерфейсом, настольной оболочкой Electron, ACP для редакторов и идеей FreeHand: оболочка, редактируемый файл контекста и счётчик после каждого хода.**

[![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![CI](https://github.com/tdav/Freehand.net/actions/workflows/ci.yml/badge.svg)](https://github.com/tdav/Freehand.net/actions/workflows/ci.yml)
[![MCP](https://img.shields.io/badge/MCP-Model%20Context%20Protocol-00A67E)](https://modelcontextprotocol.io/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[English](README.md) | **Русский**

</div>

---

Freehand.NET — порт и развитие идей [microsoft/FreeHand](https://github.com/microsoft/FreeHand) на C# / .NET 11.
Правило оригинала прежнее: модели дают оболочку, собственную память и счётчик — остальное она решает сама.
Одно средство `bash`, описательный системный промпт примерно на 200 слов, контекст в файле, который модель
правит сама, файл памяти, который она ведёт той же оболочкой, и строка счётчика (ход, размер контекста, токены,
стоимость, время) после каждого хода.

Поверх ядра порт даёт те же интерфейсы, что и оригинал: терминальный TUI в стиле OpenCode (`freehand-agents`),
оригинальную браузерную страницу на `freehand-web`, настольную оболочку Electron (`desktop/`), ACP поверх stdio
(`Freehand.Acp`), каталог моделей и иконок (`Freehand.Catalog`), библиотеку HTML-превью (`Freehand.Preview`), необязательное
хранилище Valkey, локальный голосовой ввод и рантайм для benchmark-прогонов Harbor (`Freehand.Harbor`).

> [!WARNING]
> **Песочницы нет.** Команды, которые пишет модель, выполняются в вашей оболочке с правами текущего пользователя:
> они могут читать, менять и удалять любые доступные файлы и обращаться в сеть. Запускайте агента в изолированном
> каталоге, виртуальной машине или контейнере. Подробнее — [docs/security.md](docs/security.md).

---

## Возможности

- **Надёжный цикл агента** — откат правки контекста, отвергнутой API (`context.last_good.json`), починка пар
  «вызов — результат», повторы HTTP/потока с `Retry-After`, повторы пустого ответа, сжатие контекста (порог, край
  окна, переполнение со статусом `context_full`), лимиты ходов и стоимости, полный вывод команд в `log/outputs/` и
  счётчики, переживающие перезапуск (`meta.json`).
- **Провайдеры** — OpenAI Chat Completions, OpenAI Responses и Anthropic Messages; кэш промпта (`prompt_cache_key`
  и заголовок `session_id`, `x-session-id`, `cache_control` Anthropic/OpenRouter); усилие рассуждений
  (`off/low/medium/high/xhigh/max`, по умолчанию `high`); рассуждения между ходами (зашифрованные reasoning-элементы,
  подписанные thinking-блоки, `reasoning_content`/`reasoning_details`); понятные ошибки провайдеров.
- **Консольный интерфейс в стиле OpenCode (`freehand-agents`)** — прокручиваемая лента, редактор ввода с историей,
  выбор модели (`Ctrl+P`/`Ctrl+M`), потоковый вывод, статус-бар с полосой контекста, голосовой ввод (`Alt+D`) и
  slash-команды для модели, рассуждений, MCP, навыков, контекста, деталей сессии, снимков (`/undo`, `/rewind`),
  экспорта, статистики, Git и подключений.
- **Браузерный интерфейс (`freehand-web`)** — оригинальная страница (`src/Freehand.Web/wwwroot`) на `127.0.0.1` с
  одноразовым токеном: сессии и проекты, потоковый вывод через SSE, вложения и картинки, выбор модели, настройки,
  просмотр файлов/PDF/Markdown, панель Git, экспорт, поиск, корзина и API рабочей панели. Известные пробелы: нет
  встроенного терминала, снимков/отката файлов в веб-интерфейсе, выключена подсказка следующего сообщения, нет
  входа ChatGPT/Copilot — см. [docs/web-ui.md](docs/web-ui.md).
- **Настольное приложение (`desktop/`)** — окно Electron, меню и горячие клавиши, собственная карточка уведомления
  со звуком, восстановление черновиков и слежение за сервером. Запускает C#-`freehand-web` (без Python-рантайма) и
  само управляет его процессом; см. [desktop/README.md](desktop/README.md).
- **ACP для редакторов (`Freehand.Acp`)** — Agent Client Protocol v1 поверх JSON-RPC на stdio: `session/new`,
  `session/prompt`, `session/cancel`, `session/load`, картинки и MCP-серверы сессии; см. [docs/acp.md](docs/acp.md).
- **MCP (Model Context Protocol)** — официальный SDK `ModelContextProtocol`, транспорты `stdio` и `http`, настройки
  из `appsettings.json`/`.mcp.json`/`~/.freehand/mcp.json`, вопрос о доверии к серверам проекта, очистка окружения
  и изоляция упавших серверов.
- **Навыки (`SKILL.md`)** — локальные и глобальные навыки с прогрессивной подгрузкой, `load_skill`, `/skills`,
  `/skill <имя>` и `/<имя>`, а также команды-файлы (`/init`, `/review`, `~/.freehand/commands/*.md`).
- **Память (`MEMORY.md`)** — два обычных Markdown-файла (глобальный и проектный), попадающие в первое сообщение
  новой сессии блоком данных со случайной границей; необязательная синхронизация с Valkey.
- **Контекст проекта** — первое сообщение сессии получает блок `<context>` с окружением, доверенными инструкциями
  `AGENTS.md`/`CLAUDE.md` и списком навыков.
- **Хуки** — точки перехвата AGENT-HOOKS-0.1 через `Microsoft.Agents.AI.AgentHooks` (по умолчанию наблюдение,
  принуждение по настройке) и пользовательские хуки оболочки в `~/.freehand/config.json` (`on_session_start`,
  `pre_bash`, `post_bash`, `post_turn`).
- **Снимки, экспорт, статистика, Git** — посменные снимки файлов для `/undo`/`/rewind`, экспорт в HTML/Markdown,
  статистика токенов по Freehand/Codex/Claude Code и действия Git с подтверждением и проверкой цели push.
- **Valkey (необязательно)** — память, навыки, собственные ключи модели (`kv`) и история `--harness` в Valkey/Redis
  OSS, при этом файлы остаются рабочей копией.
- **Голос, каталог, превью** — локальное распознавание речи ONNX (`Freehand.Voice`), встроенные метаданные моделей и
  иконки брендов (`Freehand.Catalog`) и библиотека HTML-превью (`Freehand.Preview`).

---

## Архитектура

```mermaid
flowchart TB
    subgraph Clients["Клиенты"]
        TUI["freehand-agents (TUI / plain / headless)"]
        WEB["freehand-web (Kestrel + страница wwwroot)"]
        DESK["desktop/ (оболочка Electron)"]
        ACP["Freehand.Acp (ACP v1 stdio)"]
        HARBOR["Freehand.Harbor (рантайм benchmark)"]
    end

    subgraph Agents["Freehand.Agents"]
        FA["FreehandAgent (AIAgent)"]
        HOOKS["FreehandHooks (AGENT-HOOKS-0.1)"]
    end

    subgraph Core["Freehand.Core"]
        Agent["Цикл агента: средства, сжатие, повторы, контекст, счётчик"]
        Shell["Shell (bash / pwsh + job objects)"]
        Memory["MEMORY.md + ProjectContext + Skills"]
    end

    subgraph Providers["Провайдеры"]
        OAI["Freehand.OpenAI (Chat Completions, Responses)"]
        ANT["Freehand.Anthropic (Messages)"]
    end

    subgraph Support["Поддержка"]
        VALKEY["Freehand.Valkey"]
        VOICE["Freehand.Voice"]
        CATALOG["Freehand.Catalog"]
        PREVIEW["Freehand.Preview"]
        MCP["MCP-серверы (ModelContextProtocol)"]
    end

    TUI --> FA
    FA --> HOOKS
    FA --> Agent
    ACP --> Agent
    HARBOR --> Agent
    WEB --> Agent
    DESK --> WEB
    Agent --> Shell
    Agent --> Memory
    Agent --> OAI
    Agent --> ANT
    Agent -. "AIFunction" .-> MCP
    TUI --> VALKEY
    TUI --> VOICE
    TUI --> CATALOG
    WEB --> CATALOG
    ACP --> PREVIEW
```

### Раскладка репозитория

| Путь | Назначение |
|---|---|
| `src/Freehand.Core/` | Цикл агента (`Agent`), оболочка (`Shell`), сжатие (`Compaction`), разбор ошибок (`ModelErrors`), таблица цен, окружение и доверие (`ProjectContext`), напоминания о прогрессе, навыки (`SkillRegistry`), двухуровневая память. Не зависит от провайдера (`Microsoft.Extensions.AI`). |
| `src/Freehand.Cli/` | Отдельная программа `freehand` поверх ядра (`-p`, интерактивные строки, цены, Valkey, `kv`). |
| `src/Freehand.Agents/` | Harness на `Microsoft.Agents.AI`: `FreehandAgent : AIAgent`, `FreehandSession`, `FreehandHarnessAgent`, подключение AGENT-HOOKS. |
| `src/Freehand.Agents.Host/` | Программа `freehand-agents`: TUI OpenCode, slash-команды, снимки, экспорт, статистика, Git, MCP и доверие, команды и хуки пользователя, вложения, подсказки, голос, журнал Serilog. |
| `src/Freehand.OpenAI/` | Провайдеры OpenAI: Chat Completions и Responses API (`IChatClientProvider`), кэш промпта, поля рассуждений вендоров, ошибки. |
| `src/Freehand.Anthropic/` | Провайдер Anthropic Messages: адаптивное мышление, точки `cache_control`, подписанные и redacted thinking-блоки. |
| `src/Freehand.Web/` | Сервер `freehand-web` (ASP.NET Core/Kestrel, `127.0.0.1`, токен, билеты, SSE) и оригинальная страница в `wwwroot/`. |
| `src/Freehand.Acp/` | Программа `Freehand.Acp`: ACP v1 на stdio, брокер и мост MCP сессии, CLI `mcp`; `Preview/` — `Freehand.Preview` (loopback HTML-превью). |
| `src/Freehand.Catalog/` | Встроенные метаданные моделей и иконки (`ModelMetadata`, `ModelIcons`), данные из оригинала. |
| `src/Freehand.Valkey/` | Хранилище Valkey: синхронизация памяти/навыков, `ValkeySession`, команда `kv`, `ValkeyChatHistoryProvider`. |
| `src/Freehand.Voice/` | Голосовой ввод: захват WASAPI, ресемплинг, мел-спектрограмма, ONNX-модель GigaAM, словарь терминов. |
| `src/Freehand.Mcp/` | Встроенные MCP-провайдеры поиска (`SerperSearch`, `McpSearch`). |
| `src/Freehand.Harbor/` | Рантайм Harbor (`freehand-harbor`): один ход ядра в контейнере задачи, `log/result.md` и `.state/meta.json`. |
| `integrations/harbor/` | Питоновский шим для Harbor (`freehand.integrations.harbor:FreehandAgent`), `publish.sh`, описание. |
| `desktop/` | Оболочка Electron вокруг `freehand-web`: окно, меню, уведомления, восстановление черновиков, обновления, упаковка. |
| `docs/` | Документация порта: отчёт сверки, веб-интерфейс, ACP, настройки, безопасность, benchmark. |
| `tests/Freehand.Tests/` | Тесты xUnit v3 (524 теста: 523 успешно, 1 пропущен на Windows) на `Microsoft.Testing.Platform` с подставными `IChatClient`/HTTP. |

---

## Быстрый старт

Нужны [.NET 11 SDK](https://dotnet.microsoft.com/download) (`global.json` закрепляет `11.0.101`), `bash` (Git Bash
на Windows) или `pwsh`. Node 22.12+ нужен только для настольной оболочки.

```powershell
dotnet build Freehand.slnx

# TUI OpenCode с провайдером по умолчанию
dotnet run --project src/Freehand.Agents.Host

# Anthropic и рассуждения
dotnet run --project src/Freehand.Agents.Host -- --provider anthropic --thinking medium

# Одна задача в headless-режиме
dotnet run --project src/Freehand.Agents.Host -- --provider anthropic -p "Найди самый большой файл в каталоге"

# Браузерный интерфейс (печатает адрес с одноразовым токеном)
dotnet run --project src/Freehand.Web

# ACP-сервер для редактора (JSON-RPC на stdio)
dotnet run --project src/Freehand.Acp
```

---

## Браузерный интерфейс и настольное приложение

`freehand-web` отдаёт оригинальную страницу на `127.0.0.1` с токеном в адресе запуска: сессии, проекты и поиск;
потоковые ходы через SSE; очередь/steer и прерывание; вложения и картинки; выбор модели и подключения; настройки;
просмотр файлов, PDF и Markdown; панель Git; экспорт; корзина; рабочие каталоги «No project»; навыки и скрипты
проекта. Подробности API, проверки безопасности и точные ограничения порта — в [docs/web-ui.md](docs/web-ui.md)
(нет встроенного терминала, снимков/отката файлов, подсказки следующего сообщения, входа ChatGPT/Copilot и
обнаружения MCP-инструментов).

Оболочка Electron в `desktop/` оборачивает ту же страницу: находит и запускает `freehand-web --port 0 --cwd <папка>`,
разбирает напечатанный адрес, следит за сервером, перезапускает его и останавливает при выходе (фонового режима у
сервера порта нет). Сохранены меню и горячие клавиши оригинала, своя карточка уведомления со звуком, восстановление
черновиков и настраиваемая проверка обновлений, честно деградирующая без ленты обновлений. См.
[desktop/README.md](desktop/README.md).

```powershell
cd desktop
npm install
npm start          # FREEHAND_WEB_BIN=... npm start — указать конкретный freehand-web
npm run check      # статическая проверка без Electron
```

---

## ACP

`Freehand.Acp` отдаёт агента по Agent Client Protocol v1 на stdin/stdout: `initialize`, `session/new`,
`session/prompt`, `session/cancel`, `session/load`, текстовые/ресурсные/image-блоки и MCP-серверы клиента (stdio и
Streamable HTTP). Модель и адрес берутся из `FREEHAND_MODEL`/`FREEHAND_API_KEY`/`FREEHAND_BASE_URL` (или
`OPENAI_*`). Подробности, ограничения и отличия (не потоковое ядро, нет уведомлений о повторах, отдельная программа
вместо `freehand acp`) — в [docs/acp.md](docs/acp.md).

---

## Управление в TUI

- **Горячие клавиши:** `Ctrl+P` / `Ctrl+M` — выбор модели, `Alt+Enter`/`Shift+Enter` — новая строка, `Tab` —
  автодополнение команды/`@файла`, `↑`/`↓` — история (`↑` на пустом вводе во время хода возвращает последнее
  сообщение из очереди), `Ctrl+L` — очистка экрана, `Ctrl+V` — картинка из буфера (`[Image #n]`, уходит с
  сообщением), `Alt+D` — голосовой ввод, `Esc`/`Ctrl+C` — прервать ход, `Enter` во время хода — steer на следующем
  шаге того же хода, `Ctrl+D` — выход.
- **Slash-команды:** `/help`, `/model [имя]`, `/thinking [on|off|low|medium|high|extrahigh|show|hide]`,
  `/voice [команда]`, `/mcp [reload]`, `/skills`, `/skill <имя> [задача]`, `/context`,
  `/details [имя|full|commands|all|history|db]`, `/undo`, `/rewind [номер]`, `/export [файл]`,
  `/stats [дней] [--by-model]`, `/git`, `/commit <сообщение>`, `/push`, `/pull`, `/branch <имя> [база]`,
  `/worktree <ветка> [база]`, `/merge-back`, `/connections`, `/suggest`, `/clear`, `/exit`.
- **Свои команды:** `/init`, `/review`, `~/.freehand/commands/*.md`, `.freehand/commands/*.md`; `@файл` — путь,
  `!команда` — своя команда оболочки (вывод уходит модели), `!!команда` — без передачи модели.

---

## Настройки и секреты

- Основные настройки `freehand-agents` — `src/Freehand.Agents.Host/appsettings.json`; API-ключи и личные
  переопределения — только в `src/Freehand.Agents.Host/appsettings.Local.json` (файл в `.gitignore`) или в
  переменных `FREEHAND_*` (`FREEHAND_APIKEY`); порядок приоритета: `appsettings.json` → `appsettings.Local.json`
  → `FREEHAND_*` → флаги командной строки.
- `Type` подключения — `OpenAI` (Chat Completions), `OpenAI Responses` или `Anthropic`. Модели — массив `Models[]`
  с `Id`, `ContextLimit`, `OutputLimit`, ценами за миллион и `ReasoningEffort`.
- Веб-интерфейс, desktop и ACP читают `~/.freehand/config.json` и `auth.json` (`FREEHAND_HOME` меняет каталог);
  ключи в `auth.json` хранятся по имени переменной окружения (`OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, …), переменная
  окружения важнее сохранённого ключа.
- Полное описание всех ключей и файлов — в [docs/config.md](docs/config.md). MCP-серверы настраиваются в
  `Freehand:McpServers` (или `Freehand:McpProviders`: `serper`, `mcp-search`), `.mcp.json` / `~/.freehand/mcp.json`.

---

## Проект

**Проект** — рабочая папка агента: та, из которой запущена программа, либо заданная через `-C`. Её полный путь назван
в системном промпте, и модели сказано:

- внутри проекта она читает и меняет файлы, как требует задача;
- снаружи читает, когда вы просите или без этого задачу не выполнить;
- менять что-либо снаружи — только по вашей просьбе, иначе она заканчивает ход вопросом. Собственные файлы агента
  (память и файл контекста) под это не подпадают.

Это договорённость в промпте, а **не защита**: программа ничего не проверяет и не запрещает, и модель может её не
соблюсти. В режиме `-p` диалога нет, поэтому вопрос модели завершает задачу.

## Доверие к MCP-серверам проекта

MCP-сервер — это команда, которая выполняется с вашими правами, а рабочий каталог может быть чужим репозиторием.
Серверы из `Freehand:McpServers` и `~/.freehand/mcp.json` доверенные. Серверы из `.mcp.json` / `mcp.json` рабочего
каталога — нет:

- **Интерактивный запуск** (TUI или `--plain`): до запуска нового сервера проекта Freehand показывает его имя,
  файл-источник, полную команду (или URL), рабочий каталог, переменные окружения и заголовки вместе со значениями
  (длинные обрезаются) и спрашивает. По умолчанию — нет. Значения видны только на экране, в журнал идут имена.
- **Да** — сервер запускается, разрешение запоминается в `<FREEHAND_HOME>/trusted-mcp.json` для этого каталога, имени
  сервера и SHA-256 его конфигурации. Если изменились команда, аргументы, env, URL или заголовки, вопрос задаётся
  снова. Хеш считается по конфигурации: содержимое скриптов, которые запускает команда, в него не входит.
- **Нет** — сервер не запускается (`/mcp` показывает «не доверен»), отказ не запоминается. Если у сервера проекта то же
  имя, что у глобального, работает глобальный.
- **`-p` или перенаправленный stdin** — спросить некого: недоверенные серверы проекта пропускаются с предупреждением.
- **`--trust-project-mcp`** запускает их все в этом запуске и ничего не запоминает. `--auto-approve` на это не влияет.
- У серверов проекта из `env` всегда, даже у доверенных, выбрасываются переменные, которыми обычно меняют
  подгружаемый код: `PATH`, `PATHEXT`, `COMSPEC`, `NoDefaultCurrentDirectoryInExePath`, `NODE_OPTIONS`, `NODE_PATH`,
  `BASH_ENV`, `ENV`, `PYTHONSTARTUP`, `PYTHONPATH`, `PYTHONHOME`, `PYTHONINSPECT`, `JAVA_TOOL_OPTIONS`, `_JAVA_OPTIONS`,
  `JDK_JAVA_OPTIONS`, `PERL5OPT`, `PERL5LIB`, `RUBYOPT`, `RUBYLIB`, `DOTNET_STARTUP_HOOKS`, `LD_*`, `DYLD_*`, `CORECLR_*`,
  `COR_*`, `GIT_*`, `npm_config_*`. Список не может быть полным — читайте значения, прежде чем разрешать.
- У любого stdio-сервера, доверенного или нет, команда без каталога (`npx`) ищется только в `PATH`, но не в рабочем и
  не в текущем каталоге; если не найдена, сервер не запускается. Относительный путь (`./tools/x`) у доверенных серверов
  отсчитывается от каталога `~/.freehand/mcp.json` или `appsettings.json`, у серверов проекта — от рабочего каталога
  сервера. Каждый stdio-сервер ещё получает `NoDefaultCurrentDirectoryInExePath=1`: на Windows `cmd` не возьмёт
  одноимённый файл из рабочего каталога, когда сервер зовёт программу по имени.

## Память (`MEMORY.md`) и навыки (`SKILL.md`)

Память — два обычных Markdown-файла: глобальный `<FREEHAND_HOME>/MEMORY.md` и проектный
`<рабочий каталог>/.freehand/MEMORY.md`. Модель правит их оболочкой; в начале новой сессии оба файла попадают в
первое сообщение отдельным блоком со случайной границей (данные, не системный промпт), лимит 20 000 символов.
Отключить: `--no-memory` или `"Memory": { "Enabled": false }` в `appsettings.json`. Подробности — в
[README.md](README.md#memory-memorymd).

Навыки ищутся в `<workdir>/.freehand/skills/`, `.claude/skills/`, `.agents/skills/`, `~/.freehand/skills/`,
`~/.agents/skills/` и `Freehand:SkillDirectories`; каждый навык — каталог с `SKILL.md` (YAML frontmatter `name`,
`description`). В TUI доступны `/skills`, `/skill <имя>`, `/<имя>`, инструмент `load_skill`.

## Хранилище Valkey (необязательно)

Память и скиллы можно держать в Valkey (или Redis OSS — модули поиска не нужны), чтобы они были общими для сессий и
машин. Файлы при этом остаются: **Valkey — источник истины, файлы — рабочая копия**. Модель по-прежнему правит память
оболочкой как файл, а программа сверяет файлы с хранилищем.

**Включить**: `Freehand:Valkey:Enabled = true` в `appsettings.json` или переменная `FREEHAND_VALKEY=<host:port>`
(так же включается и у программы `freehand`, у которой нет файла настроек). Пароль — **только**
`FREEHAND_VALKEY_PASSWORD` или `appsettings.Local.json`; значение из `appsettings.json` не используется. Пароль не
попадает в журнал и сообщения; адрес в них — без пароля.

```json
"Valkey": {
  "Enabled": false, "Connection": "localhost:6379", "User": "", "UseSsl": false,
  "ConnectTimeoutMs": 500, "ResponseTimeoutMs": 1000, "KeyPrefix": "freehand", "ProjectId": "",
  "Memory": true, "Skills": true, "Kv": true, "KvMaxValueBytes": 262144,
  "HarnessChatHistory": false, "RetrySeconds": 60
}
```

| Что | Ключ в Valkey | Рабочая копия |
|---|---|---|
| Глобальная память | `freehand:global:memory` | `<FREEHAND_HOME>/MEMORY.md` |
| Память проекта | `freehand:project:<id>:memory` | `<проект>/.freehand/MEMORY.md` |
| Скилл (весь каталог: `SKILL.md`, `scripts/…`) | `freehand:{global\|project:<id>}:skill:<имя>` | `<FREEHAND_HOME>/skills/<имя>`, `<проект>/.freehand/skills/<имя>` |
| Ключи модели (`kv`) | `freehand:{global\|project:<id>}:kv:<ключ>` | нет |
| История `--harness` (`HarnessChatHistory`) | `freehand:history:<разговор>` | нет |

`<id>` — `ProjectId` или хеш полного пути папки проекта (на Windows без учёта регистра): одна и та же папка на разных
машинах даёт разные `<id>`, поэтому для общей памяти проекта задайте `ProjectId`. `index.json` скиллов не хранится —
он пересобирается по найденным `SKILL.md`. Скиллы из `.claude/skills` и `.agents/skills` не синхронизируются.

**Когда сверяется** — до начала сессии (до того, как память попадёт в первое сообщение) и **после каждой задачи**, в
том числе прерванной или упавшей, но не после каждого шага модели внутри задачи. Правка памяти посреди долгой задачи
попадёт в Valkey только по её окончании.

**Как сверяется** — по трём версиям: файл, значение в Valkey и хеш последней сверки (`valkey-sync.json` рядом с
памятью: `<FREEHAND_HOME>/` и `<проект>/.freehand/`):

- изменился только файл — он уходит в Valkey; изменилось только значение — оно ложится в файл;
- изменились оба — в файле версия из Valkey, а локальная сохраняется рядом: `MEMORY.local-<время>.md`, для скилла —
  каталог `skills-conflicts/<имя>-<время>`. Об этом пишется в журнал, а заметки первой сверки видит и модель;
- файл удалён — ключ удаляется из Valkey; ключ пропал из Valkey (новый сервер, очистка) — файл не трогается и
  выгружается заново. Удаление действует только из рабочей копии;
- память проекта и скиллы проекта по ссылке (symlink, junction) не читаются и не перезаписываются — как и в ядре;
  скилл с сервера с путями за пределами своего каталога отвергается.

**Перенос** существующих `MEMORY.md` и скиллов не нужен: при первой сверке их ещё нет в Valkey, и они выгружаются.

**Сервер не настроен** — всё работает как без этого раздела. **Сервер недоступен** — одна попытка подключения
(`ConnectTimeoutMs`), предупреждение в stderr и журнале, сессия работает на файлах; в промпте о Valkey ни слова.
**Обрыв посреди сессии** — файлы не трогаются, предупреждение, следующая попытка не раньше чем через `RetrySeconds`:
задачи не ждут таймаута. Нативный журнал клиента Valkey.Glide выключен — stdout остаётся только для итога задачи.

**Что видит модель** — при доступном хранилище в системный промпт добавляется короткое описание: память и скиллы —
рабочие копии записей Valkey, когда они сверяются, и что у неё есть собственные ключи — команда `<программа> kv --help`.
Правил, когда этим пользоваться, нет. В режиме `--harness` (нет оболочки) этого абзаца нет.

**`kv`** — отдельный запуск программы, без модели, MCP, вопросов о доверии и ключа API:

```powershell
freehand-agents kv set notes/plan "шаг 1" --ttl 12h
freehand-agents kv get notes/plan
freehand-agents kv list notes/ --limit 50
freehand-agents kv del notes/plan --scope global
```

Пространство проекта по умолчанию (`--scope global` — общее). Ключ — до 200 символов `A-Z a-z 0-9 . _ : / -`, значение —
текст до `KvMaxValueBytes`. Ключи модели не пересекаются с памятью и скиллами. Коды выхода: 0 — успех, 1 — ключа нет
или значение велико, 2 — ошибка в аргументах или хранилище выключено, 3 — сервер недоступен. Из оболочки модели `kv`
находит проект по переменной `FREEHAND_VALKEY_PROJECT`, которую задаёт сессия.

**Безопасность.** Удалённый адрес без пароля или без TLS — предупреждение при старте. Ключи проектов разделены
префиксом, а не правами доступа: на общем сервере разграничение — ACL Valkey. Содержимое Valkey попадает к модели так
же, как файл памяти — блоком данных со случайной границей, а не системным промптом.

**Проверка на своём сервере.** Тесты работают с подставным хранилищем; с живым сервером проверьте сами:

1. Поднимите Valkey: `docker run -d --name valkey -p 6379:6379 valkey/valkey:latest`.
2. `$env:FREEHAND_VALKEY = "localhost:6379"`; `freehand-agents kv set probe ok`; `freehand-agents kv get probe` → `ok`;
   `freehand-agents kv list`; `freehand-agents kv set probe2 x --ttl 5s`, через 6 секунд `kv get probe2` → код 1.
3. В папке проекта с `.freehand/MEMORY.md`: `freehand-agents -p "ответь ok"` — в журнале «Valkey localhost:6379 —
   память и скиллы синхронизируются»; `docker exec valkey valkey-cli keys 'freehand:*'` показывает ключи памяти.
4. Конфликт: измените `.freehand/MEMORY.md` и значение `freehand:project:<id>:memory`
   (`valkey-cli set ...`), запустите задачу — в файле версия сервера, рядом `MEMORY.local-*.md`.
5. Обрыв: запустите диалог, остановите контейнер (`docker stop valkey`), дайте задачу — предупреждение один раз,
   задача выполняется; запустите контейнер — после следующей задачи по прошествии `RetrySeconds` правки уходят в Valkey.
6. `--harness` с `"HarnessChatHistory": true` — после задачи `valkey-cli keys 'freehand:history:*'` показывает разговор.

## Хуки (`Microsoft.Agents.AI.AgentHooks`)

`freehand-agents` подключает протокол перехвата AGENT-HOOKS-0.1 из пакета `Microsoft.Agents.AI.AgentHooks`
(ядро — `ResponsibleAI.AgentHooks`) в **оба** режима. В каждой задаче срабатывают восемь точек:

| Точка | Когда | Обычный режим | `--harness` |
|-------|-------|---------------|-------------|
| `agent_startup` | начало задачи | ✓ | ✓ |
| `input` | задача пользователя до модели | ✓ | ✓ |
| `pre_model_call` / `post_model_call` | вокруг каждого запроса к модели | ✓ | ✓ |
| `pre_tool_call` / `post_tool_call` | вокруг каждой команды оболочки и вызова средства | ✓ (из событий ядра) | ✓ (слой вызова функций) |
| `output` | итог задачи | ✓ | ✓ |
| `agent_shutdown` | конец задачи (`completed`, `cancelled`, `error`) | ✓ | ✓ |

Фабрика самого пакета (`AsAIAgentWithAgentHooks`) собирает только свой `ChatClientAgent`, поэтому Freehand вызывает
публичный эмиттер пакета `InterceptionEmitter` из своих швов.

Два режима (`Freehand:Hooks:Enforce`):

- **Наблюдение** (`false`, по умолчанию) — эмиттер в `EvaluateOnly`. Ничто из подсистемы хуков не прерывает и не меняет
  запуск: вердикт `deny`/`transform`, ошибка сериализации, сбой нативной библиотеки становятся одной строкой предупреждения
  (`⚑ hook <точка> вернул deny … — в режиме наблюдения не применяется` или `⚑ hook <точка> не применён: …`), и запуск идёт
  дальше с исходными данными. Стриминг модели не задерживается; `pre_model_call` получает только роли сообщений (замер:
  200 сообщений по 2 КБ — 1,5 мс на вызов против 28 мс с полными текстами). Если ядро пакета не работает на платформе —
  одно предупреждение при старте, программа работает без хуков.
- **Принуждение** (`true`) — вердикты применяются, как в пакете: `deny` останавливает шаг, исключение или таймаут
  обработчика — запрет `host_error`, точка без обработчика тоже запрещается. Цена: ответ модели в стриминге буферизуется
  до вердикта `post_model_call`, а `pre_model_call` получает полные тексты сообщений. Включать, когда в заглушках появится
  настоящая логика.

По умолчанию на каждой точке стоит **заглушка** (`src/Freehand.Agents.Host/HookStubs.cs`): она ничего не блокирует,
не отменяет и не изменяет — всегда возвращает `Verdict.Allow` и только пишет строку в журнал (stderr и файл журнала;
в полноэкранном режиме — в ленту; в stdout — никогда, в режиме `-p` там только итог):

```text
⚑ hook pre_tool_call [14:02:11.305] bash: echo ХУК
⚑ hook post_tool_call [14:02:11.371] bash ok, 66 мс: ХУК ↵ [exit 0, 0.1s]
```

Сведения обрезаются до 200 символов; ключ API подключения и значения, похожие на ключи (`api_key=…`, `--api-key …`,
`Bearer …`, `sk-…`), заменяются на `***`. Выключить: `"Freehand": { "Hooks": { "Enabled": false } }` или `--no-hooks` —
тогда хуки к агенту не подключаются вовсе. Свою логику вписывайте в тело нужного метода `On…` (заглушку заменять,
а не удалять). Что можно вернуть (применяется только при принуждении):

- `Verdict.Deny(...)` на `pre_tool_call` в `--harness` — средство не выполняется, модель получает ошибку средства;
  в обычном режиме команды выполняет ядро, и запрет прерывает задачу до запуска команды.
- `Deny` на `input`, `pre_model_call`, `post_model_call`, `output` — задача останавливается с `InterceptionBlockedException`.
- `Transform` (подмена значения) пока не записывается обратно — такой запуск останавливается с ошибкой.
- В обычном режиме аргументы средств, кроме оболочки, видны только кратким изложением ядра (до 160 символов), а запрет
  `post_tool_call` прерывает задачу, но не убирает результат из истории ядра: ядро записывает его до события.

Дополнительно есть пользовательские хуки оболочки: раздел `hooks` в `~/.freehand/config.json`
(`on_session_start`, `pre_bash`, `post_bash`, `post_turn`). `pre_bash` подключён к `AgentOptions.PreBashHook` ядра
(`src/Freehand.Core/UserHooks.cs`, `CoreIntegration.PreBashHook` в Host и Web-сессия): ненулевой код (или
таймаут/сбой запуска) запрещает команду до выполнения и передаёт модели причину (`bash: blocked by hook: …`).
Он не зависит от режима наблюдения/принуждения AGENT-HOOKS и работает в `-p`, TUI и Web; `--no-hooks` /
`Freehand:Hooks:Enabled=false` отключает и пользовательские хуки.

---

## Каталог моделей, голос, превью, бенчмарки

- **Freehand.Catalog** — `ModelMetadata` (окна контекста, возможности, уровни рассуждений, цены) и `ModelIcons`
  из встроенных `model-metadata.json` / `model-icons.json` (совпадают с оригиналом по sha256, сеть не нужна);
  используются веб-интерфейсом и ACP.
- **Freehand.Voice** — локальное распознавание речи: захват микрофона WASAPI, ресемплинг 16 кГц, мел-спектрограмма,
  ONNX-модель GigaAM, словарь терминов; `Alt+D` и `/voice` в TUI.
- **Freehand.Preview** — библиотека loopback HTML-превью (грант на каталог, разрешённые типы, лимиты размера,
  CSP `sandbox allow-scripts` без `allow-same-origin`); покрыта `HtmlPreviewTests`, в `Freehand.Web`/`Freehand.Acp`
  пока не подключена.
- **Freehand.Harbor / integrations/harbor** — адаптер Harbor: `freehand-harbor` работает в контейнере задачи,
  питоновский шим сохраняет поток оригинала. См. [docs/benchmarks.md](docs/benchmarks.md) и
  [integrations/harbor/README.md](integrations/harbor/README.md).

---

## Тесты

```powershell
dotnet test Freehand.slnx
```

На момент написания решение собирается без предупреждений (0 предупреждений, 0 ошибок), а набор тестов
насчитывает 524 теста: 523 успешно, 1 пропущен на Windows (тесту с символической ссылкой нужны права). Все тесты
используют подставные `IChatClient`/HTTP-обработчики и не требуют сети или ключей API. Статические проверки
интерфейсов:

```powershell
node scripts/check-web.mjs          # файлы страницы, ссылки и node --check
node desktop/scripts/check.js       # файлы настольной оболочки и node --check
```

---

## Документация

- [docs/parity-report.md](docs/parity-report.md) — сверка с оригиналом FreeHand: совпадает / отличается намеренно /
  ещё уступает / не применимо.
- [docs/config.md](docs/config.md) — настройки всех программ, `config.json`, ключи, Valkey, хуки.
- [docs/web-ui.md](docs/web-ui.md) — веб-сервер, API и ограничения интерфейса.
- [docs/acp.md](docs/acp.md) — ACP-сервер, MCP-сессии и превью.
- [docs/security.md](docs/security.md) — модель безопасности и известные пробелы.
- [docs/benchmarks.md](docs/benchmarks.md) — benchmark-прогоны Harbor.
- [desktop/README.md](desktop/README.md) — настольная оболочка.

---

## Лицензия

Проект распространяется по лицензии [MIT](LICENSE).
Идеи и базовый системный промпт основаны на [microsoft/FreeHand](https://github.com/microsoft/FreeHand), Copyright (c) Microsoft Corporation (MIT).
