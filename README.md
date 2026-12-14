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
- `tests/Freehand.Tests/` — модульные тесты ядра.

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

## Лицензия оригинала

Идеи и текст системного промпта взяты из [microsoft/FreeHand](https://github.com/microsoft/FreeHand),
Copyright (c) Microsoft Corporation, лицензия MIT.
