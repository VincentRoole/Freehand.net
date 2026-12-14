# Freehand.NET

Порт идей [microsoft/FreeHand](https://github.com/microsoft/FreeHand) на C# / .NET 10.

> **Внимание: песочницы нет.** Команды, которые пишет модель, выполняются в вашей оболочке с правами текущего
> пользователя: они могут читать, менять и удалять любые доступные вам файлы и ходить в сеть. Запускайте агента
> в каталоге, который не жалко, а лучше — в виртуальной машине или контейнере.

## Идея

Правило оригинала: **дать модели оболочку, собственную память и счётчик — остальное она решает сама.**

- **Одно средство** — оболочка (`bash`, на Windows — Git Bash; если bash нет — `pwsh`). Таймаут каждой команды
  задаёт сама модель (`timeout_s`); по таймауту убивается всё дерево процессов команды. Долгие задачи модель
  запускает отсоединёнными (`nohup … &`) и читает их журнал позже.
- **Описательный системный промпт** примерно на 200 слов, без правил и стратегий (`src/Freehand.Core/prompt.md`).
- **Контекст в файле.** После каждого хода разговор записывается в `context.json` каталога сессии. Модель может
  править этот файл своими командами — сокращать, удалять, переупорядочивать; если файл изменился, на следующий
  ход уходит её версия.
- **Счётчик.** После каждого хода в разговор дописывается строка: номер хода, размер контекста, токены (с
  кэшированной долей), стоимость и прошедшее время. Модель видит, во что ей обходится контекст.

Ответ модели без вызова средства завершает задачу; этот ответ — итог.

## Чем отличается от оригинала

Перенесена суть, а не продукт:

- провайдер подключается через `Microsoft.Extensions.AI` (`IChatClient`); ядро от провайдера не зависит: `freehand`
  умеет OpenAI-совместимый endpoint (Chat Completions), `freehand-agents` — ещё и Anthropic;
- формат `context.json` — сериализация `ChatMessage` из `Microsoft.Extensions.AI`, а не родной формат API
  провайдера: `{"items": [{"role": "...", "contents": [{"$type": "text", "text": "..."}]}]}`;
- на Windows дерево процессов команды убивается через job object, а не через группу процессов POSIX;
- запросы без потоковой передачи; нет повторов при сбоях сети, автосжатия контекста, лимитов ходов и стоимости;
- нет web-интерфейса, desktop, TUI, ACP, MCP, снапшотов, каталога цен моделей: цены передаёт вызывающий, а без
  цен стоимость не выводится.

## Раскладка

- `src/Freehand.Core/` — библиотека: `Agent` (цикл, файл контекста, счётчик, события), `Shell` (средство оболочки).
- `src/Freehand.Cli/` — программа `freehand`.
- `src/Freehand.Agents/` — harness: Freehand как агент Microsoft Agent Framework.
- `src/Freehand.Agents.Host/` — программа `freehand-agents` поверх harness: настройки и журнал.
- `src/Freehand.OpenAI/`, `src/Freehand.Anthropic/` — провайдеры модели (`IChatClientProvider` из ядра).
- `tests/Freehand.Tests/` — модульные тесты ядра и harness.

## Запуск

Нужен .NET SDK 10. Сборка:

```powershell
dotnet build Freehand.slnx
```

Ключ API — только из переменной окружения (`FREEHAND_API_KEY` или `OPENAI_API_KEY`), модель — параметром или
переменной `FREEHAND_MODEL`, endpoint — `--base-url` или `FREEHAND_BASE_URL` (по умолчанию api.openai.com):

```powershell
$env:OPENAI_API_KEY = "<ключ>"
dotnet run --project src/Freehand.Cli -- -m gpt-5 -p "Найди в этом каталоге самый большой файл"
```

Без `-p` — интерактивный режим: каждая строка ввода — задача в одном и том же разговоре, `exit` — выход,
Ctrl+C прерывает текущую задачу. В режиме `-p` активность идёт в stderr, итог — в stdout.

Локальный OpenAI-совместимый сервер (Ollama, LM Studio, vLLM):

```powershell
$env:FREEHAND_API_KEY = "local"
dotnet run --project src/Freehand.Cli -- --base-url http://localhost:11434/v1 -m qwen3 -p "..."
```

Стоимость в строке счётчика появляется, если задать цены за миллион токенов:
`--price-in 1.25 --price-out 10 --price-cached 0.125`. Сессии по умолчанию лежат в `~/.freehand/sessions/`;
`--session <каталог>` с существующим `context.json` продолжает разговор. Все параметры: `freehand --help`.

## Тесты

`tests/Freehand.Tests/` — xUnit v3 на Microsoft.Testing.Platform (включено в `global.json`). Модель в тестах —
подставной `IChatClient`, без сети и ключей; команды выполняет настоящая оболочка (тесты bash пропускаются, если
bash не найден, тесты pwsh — если нет pwsh).

```powershell
dotnet test --solution Freehand.slnx
```

## Использование ядра

```csharp
using Freehand.Core;
using Microsoft.Extensions.AI;

IChatClient client = /* любой провайдер Microsoft.Extensions.AI */;
var agent = new Agent(client, new AgentOptions
{
    SessionDirectory = "session",
    WorkingDirectory = "work",
    Pricing = new ModelPricing(InputPerMillion: 1.25m, OutputPerMillion: 10m, CachedInputPerMillion: 0.125m),
});
agent.Event += e => Console.Error.WriteLine(e);
var result = await agent.RunAsync("задача", cancellationToken);
```

## Harness на Microsoft Agent Framework

`src/Freehand.Agents/` делает Freehand агентом [Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/)
(`Microsoft.Agents.AI`): `FreehandAgent` — наследник `AIAgent`, внутри каждой сессии крутится цикл `Agent` ядра.
Такого агента можно передать во всё, что принимает `AIAgent` (workflow, хостинг, DevUI); сами эти интеграции здесь
не сделаны.

- **Идея не меняется.** Модель видит одно средство оболочки и промпт ядра; фреймворк не добавляет ни средств, ни
  инструкций, ни сжатия контекста. Готовый `HarnessAgent` из `Microsoft.Agents.AI.Harness` не используется: он
  приносит свои инструкции, todo, режимы, навыки, файловую память, веб-поиск и компакцию.
- **Сессия = каталог сессии.** `CreateSessionAsync` создаёт подкаталог в корне сессий, `SerializeSessionAsync`
  записывает путь к нему, `DeserializeSessionAsync` продолжает тот же `context.json`. Каталог по выбору —
  `OpenSession(путь)`.
- **Стриминг по мере появления.** Текст модели — `TextContent`, команда — `FunctionCallContent`
  (`InformationalOnly`: уже выполнена агентом), её вывод — `FunctionResultContent`; исходное событие ядра
  (`MeterEvent`, `ContextEditedEvent` и др.) — в `RawRepresentation`; последнее обновление несёт
  `FreehandAgent.FinalReply` с итогом.
- **Отмена** через `CancellationToken` прерывает идущую команду (дерево процессов) и записывает результат вызова.
- Задача — текст входных сообщений; нетекстовое содержимое не передаётся. В одной сессии — одна задача за раз.

```csharp
using Freehand.Agents;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

IChatClient client = /* любой провайдер Microsoft.Extensions.AI */;
AIAgent agent = new FreehandAgent(client, sessionsRoot: "sessions",
    directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = "work" });

var session = await agent.CreateSessionAsync();
await foreach (var update in agent.RunStreamingAsync("Найди самый большой файл", session))
{
    Console.Error.Write(update.Text);   // текст модели по мере появления; команды — в update.Contents
}

var saved = await agent.SerializeSessionAsync(session);   // позже: DeserializeSessionAsync(saved) — продолжение
```

Программа `freehand-agents` — то же через API `AIAgent`, с выбором провайдера и журналом. Запуск без `-p` (в том
числе просто `freehand-agents.exe` или F5 в Visual Studio) открывает диалог: каждая строка — задача, разговор общий,
Ctrl+C прерывает задачу, `exit` или Ctrl+Z/Ctrl+D — выход. Команды выполняются в текущем каталоге (или `-C`); при
запуске из Visual Studio это каталог сборки `bin/`.

```powershell
dotnet run --project src/Freehand.Agents.Host
dotnet run --project src/Freehand.Agents.Host -- -p "Найди в этом каталоге самый большой файл" --session s.json
```

Активность — в stderr, итог — в stdout; `--session <файл.json>` — сериализованная сессия: существующий файл
продолжает разговор, после каждой задачи сессия записывается в него. Все параметры: `freehand-agents --help`.

## Настройки `freehand-agents`

Файл `appsettings.json` лежит рядом с программой (в исходниках — `src/Freehand.Agents.Host/`). Подключений может
быть сколько угодно; выбраны то, что названо в `Provider`, и модель из `Model`:

```json
{
  "Freehand": {
    "Provider": "local-ai",
    "Model": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M",
    "Providers": {
      "openai": {
        "Type": "OpenAI",
        "Name": "OpenAI",
        "ApiKey": "",
        "Models": [
          { "Id": "gpt-5", "Name": "GPT-5" }
        ]
      },
      "anthropic": {
        "Type": "Anthropic",
        "Name": "Anthropic",
        "ApiKey": "",
        "Models": [
          { "Id": "claude-sonnet-5-5", "Name": "Claude Sonnet 5.5", "ContextLimit": 200000, "OutputLimit": 16000 }
        ]
      },
      "local-ai": {
        "Type": "OpenAI",
        "Name": "local AI",
        "BaseUrl": "http://localhost:38000/v1",
        "ApiKey": "",
        "Models": [
          {
            "Id": "unsloth/Qwen4-35B-A3B-GGUF:UD-Q4_K_M",
            "Name": "Qwen4 35B A3B (local)",
            "ContextLimit": 65536,
            "OutputLimit": 16384
          }
        ]
      }
    }
  }
}
```

| Ключ раздела `Freehand` | Что задаёт |
|---|---|
| `Provider` | имя подключения из `Providers`, регистр не важен |
| `Model` | идентификатор модели; пусто — первая из списка подключения |
| `Providers.<имя>.Type` | `OpenAI` (и любой OpenAI-совместимый сервер) или `Anthropic` |
| `Providers.<имя>.BaseUrl` | свой endpoint; пусто — стандартный адрес провайдера |
| `Providers.<имя>.ApiKey` | ключ API; подключению с `BaseUrl` не обязателен |
| `Providers.<имя>.Models[]` | `Id`, `Name`, `ContextLimit` (окно контекста для счётчика), `OutputLimit` (лимит ответа) |
| `ContextTokenLimit`, `ResponseTokenLimit` | необязательно: перекрывают лимиты выбранной модели |

Модель, которой нет в `Models`, тоже работает, но без лимитов (в журнале предупреждение). Лимиты облачных моделей
в примере не сверялись с провайдерами — поставьте свои.

По умолчанию выбран локальный сервер `local-ai`: ключ ему не нужен.

```powershell
dotnet run --project src/Freehand.Agents.Host -- -p "Выведи текущую дату"
dotnet run --project src/Freehand.Agents.Host -- --provider anthropic -p "Выведи текущую дату"
```

**Своё подключение** — добавьте запись в `Providers` и назовите её в `Provider` (или передайте `--provider`).
Личное и ключи удобно держать в `src/Freehand.Agents.Host/appsettings.Local.json` (он в `.gitignore` и при сборке
копируется к программе):

```json
{
  "Freehand": {
    "Provider": "my-server",
    "Model": "",
    "Providers": {
      "anthropic": { "ApiKey": "<ключ>" },
      "my-server": {
        "Type": "OpenAI",
        "BaseUrl": "http://192.168.1.10:8000/v1",
        "Models": [ { "Id": "org/model:tag", "ContextLimit": 32768, "OutputLimit": 8192 } ]
      }
    }
  }
}
```

Списки `Models` из двух файлов объединяются по номеру элемента, а не по `Id`: чтобы изменить модели подключения из
`appsettings.json`, правьте их там или заведите своё подключение.

Источники по возрастанию приоритета: `appsettings.json` → `appsettings.Local.json` → переменные окружения
`FREEHAND_*` → параметры `--provider`, `-m`, `--base-url`, `--context-window`.

- `FREEHAND_PROVIDER`, `FREEHAND_MODEL` — подключение и модель;
- `FREEHAND_BASE_URL` — endpoint вместо адреса выбранного подключения;
- `FREEHAND_APIKEY` (или `FREEHAND_API_KEY`) — ключ для облачного подключения (без своего `BaseUrl`) или для адреса из
  `FREEHAND_BASE_URL` / `--base-url`;
- `FREEHAND_Providers__<имя>__ApiKey` — ключ конкретного подключения;
- `OPENAI_API_KEY`, `OPENAI_MODEL`, `OPENAI_BASE_URL` — только для подключения типа `OpenAI` без своего `BaseUrl`
  (ключ и адрес — только если у него нет своего `ApiKey`).

Ключ не уходит туда, для чего его не задавали: при `--base-url` или `FREEHAND_BASE_URL` ключ из файла не
отправляется, а подключение со своим `BaseUrl` получает только свой `ApiKey`.

Если `--provider` задан без `-m`, а модель из файла к этому подключению не относится, берётся первая из его списка.
Настройки читаются при каждом запуске. Разговор из `--session` продолжается и у другого провайдера, но это не
проверено на живых моделях.

Удалив локальный файл из исходников, удалите и его копию в `bin/`. Команды модели выполняются с вашими правами и
могут прочитать и этот файл, и переменные окружения.

**Журнал** настраивается разделом `Serilog` ([Serilog.Settings.Configuration](https://github.com/serilog/serilog-settings-configuration)):

```json
{
  "Serilog": {
    "Using": [ "Serilog.Sinks.Console", "Serilog.Sinks.File" ],
    "MinimumLevel": "Information",
    "WriteTo": [
      {
        "Name": "Console",
        "Args": {
          "standardErrorFromLevel": "Verbose",
          "outputTemplate": "{Message:lj}{NewLine}"
        }
      },
      {
        "Name": "File",
        "Args": {
          "path": "%FREEHAND_HOME%/logs/freehand-.log",
          "rollingInterval": "Day",
          "outputTemplate": "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}"
        }
      }
    ]
  }
}
```

По умолчанию пишет в stderr и `~/.freehand/logs/freehand-<дата>.log`: запуск, текст модели, команды с описанием,
код выхода и длительность, правки контекста, строка счётчика, ошибки и отмена; вывод команд не пишется.
Ключ выбранного подключения заменяется на `***`, но **другие секреты из текста модели и команд в журнал попадают** —
не выкладывайте его, не просмотрев. Чтобы оставить в файле только ошибки, добавьте в `Args` файла
`"restrictedToMinimumLevel": "Warning"`.

Программа `freehand` этих файлов не читает: она настраивается переменными окружения и параметрами.

## Лицензия оригинала

Идеи и текст системного промпта взяты из [microsoft/FreeHand](https://github.com/microsoft/FreeHand),
Copyright (c) Microsoft Corporation, лицензия MIT.
