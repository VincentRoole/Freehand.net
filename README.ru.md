<div align="center">

# Freehand.NET

**Консольный AI-агент в стиле OpenCode на .NET 10, `Microsoft.Extensions.AI`, `Microsoft.Agents.AI` и MCP.**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![CI](https://github.com/tdav/Freehand.net/actions/workflows/ci.yml/badge.svg)](https://github.com/tdav/Freehand.net/actions/workflows/ci.yml)
[![MCP](https://img.shields.io/badge/MCP-Model%20Context%20Protocol-00A67E)](https://modelcontextprotocol.io/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[English](README.md) | **Русский**

</div>

---

Freehand.NET — порт и развитие идей [microsoft/FreeHand](https://github.com/microsoft/FreeHand) на C# / .NET 10.
Объединяет минималистичное ядро FreeHand (**оболочка, редактируемый файл памяти `context.json` и счётчик токенов**) с **консольным TUI в стиле OpenCode**, **Model Context Protocol (MCP)**, **скиллами (`SKILL.md`)**, **мгновенным переключением моделей** и **отображением рассуждений (thinking)**.

> [!WARNING]
> **Песочницы нет.** Команды, которые пишет модель, выполняются в вашей оболочке с правами текущего пользователя: они могут читать, менять и удалять любые доступные файлы и обращаться в сеть. Запускайте агента в изолированном каталоге, виртуальной машине или контейнере.

---

## Возможности

- **Консольный интерфейс в стиле OpenCode (ANSI TUI)** — прокручиваемая лента диалога, редактор ввода с историей (`↑`/`↓`), многострочный ввод (`Alt+Enter`), автодополнение slash-команд (`Tab`) и фиксированный нижний статус-бар.
- **Нижний статус-бар со статистикой токенов** — показывает активного провайдера/модель, заполнение контекста с цветовой индикацией (`ctx 14.2k/200k (7%)`), суммарные `in` / `cache` / `out` токены, стоимость, номер хода и счётчики MCP/скиллов.
- **Переключение AI-моделей на лету (`Ctrl+P` / `Ctrl+M`)** — интерактивный выбор среди всех настроенных провайдеров (`OpenAI`, `Anthropic`, локальные OpenAI-совместимые серверы) с поиском, без потери текущей сессии.
- **Поддержка MCP (Model Context Protocol)** — на базе официального SDK `ModelContextProtocol.Core`. Поддерживаются транспорты `stdio` и `http`/`sse`, загрузка из `appsettings.json` (`Freehand:McpServers`) и `.mcp.json`, изоляция ошибок отдельных серверов.
- **Поддержка скиллов (`SKILL.md`)** — автоматический поиск локальных (`.freehand/skills`, `.claude/skills`, `.agents/skills`) и глобальных (`~/.freehand/skills`, `~/.agents/skills`) скиллов, прогрессивная подгрузка через инструмент `load_skill` и команды `/skills`, `/skill <имя>`.
- **Отображение рассуждений (Thinking / Reasoning)** — вывод `TextReasoningContent` (Anthropic/OpenAI) и блоков `<think>...</think>` (локальные модели вроде Qwen) приглушённым курсивом (`💭 Рассуждения:`), управление через `--thinking` и `/thinking`.
- **Редактируемый контекст `context.json`** — после каждого хода разговор сохраняется в файл, который модель или пользователь могут редактировать.
- **Harness на `Microsoft.Agents.AI`** — `FreehandAgent : AIAgent` с потоковыми событиями и сериализацией сессий.
- **Headless-режим (`-p`)** — выполнение одной задачи для скриптов (активность в `stderr`, итог в `stdout`) и `--plain` для классического линейного режима.

---

## Быстрый старт

Требуется [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) и `bash` (Git Bash на Windows) или `pwsh`.

```powershell
dotnet build Freehand.slnx

# Запуск TUI OpenCode с провайдером по умолчанию
dotnet run --project src/Freehand.Agents.Host

# Запуск с Anthropic (ключ в src/Freehand.Agents.Host/appsettings.Local.json) и рассуждениями
dotnet run --project src/Freehand.Agents.Host -- --provider anthropic --thinking medium

# Одна задача в headless-режиме
dotnet run --project src/Freehand.Agents.Host -- --provider anthropic -p "Найди самый большой файл в каталоге"
```

---

## Управление в TUI

- **Горячие клавиши:** `Ctrl+P` / `Ctrl+M` — выбор модели, `Alt+Enter` — новая строка, `Tab` — автодополнение, `↑`/`↓` — история, `Ctrl+L` — очистка экрана, `Ctrl+C` — прервать задачу, `Ctrl+D` — выход.
- **Slash-команды:** `/help`, `/model [имя]`, `/thinking [on|off|low|medium|high|extrahigh|show|hide]`, `/mcp [reload]`, `/skills`, `/skill <имя> [задача]`, `/context`, `/clear`, `/exit`.

---

## Настройки и секреты

- Основные настройки — `src/Freehand.Agents.Host/appsettings.json`.
- API-ключи храните **только** в `src/Freehand.Agents.Host/appsettings.Local.json` (файл в `.gitignore`) или в переменных окружения `FREEHAND_*`.
- MCP-серверы настраиваются в `Freehand:McpServers` или в `.mcp.json` / `~/.freehand/mcp.json`.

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

---

## Тесты

```powershell
dotnet test Freehand.slnx
```

Все 71 тест используют подставной `IChatClient` и не требуют сети или ключей API.

---

## Лицензия

Проект распространяется по лицензии [MIT](LICENSE).
Идеи и базовый системный промпт основаны на [microsoft/FreeHand](https://github.com/microsoft/FreeHand), Copyright (c) Microsoft Corporation (MIT).
