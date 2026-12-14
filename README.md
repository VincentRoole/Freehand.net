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

- провайдер подключается через `Microsoft.Extensions.AI` (`IChatClient`); ядро от провайдера не зависит, CLI умеет
  OpenAI-совместимый endpoint (Chat Completions);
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
- `src/Freehand.Agents.Host/` — программа `freehand-agents` поверх harness.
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

Программа `freehand-agents` — то же через API `AIAgent`, с теми же переменными окружения, что у `freehand`:

```powershell
$env:OPENAI_API_KEY = "<ключ>"
dotnet run --project src/Freehand.Agents.Host -- -m gpt-5 -p "Найди в этом каталоге самый большой файл" --session s.json
```

Активность — в stderr, итог — в stdout; `--session <файл.json>` — сериализованная сессия: существующий файл
продолжает разговор, после задачи сессия записывается в него. Все параметры: `freehand-agents --help`.

## Лицензия оригинала

Идеи и текст системного промпта взяты из [microsoft/FreeHand](https://github.com/microsoft/FreeHand),
Copyright (c) Microsoft Corporation, лицензия MIT.
