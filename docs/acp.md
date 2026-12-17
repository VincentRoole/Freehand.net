# ACP: Freehand.NET в редакторе или другом клиенте

`src/Freehand.Acp` — перенос `src/freehand/acp.py`, `acp_mcp.py` и `html_preview.py` поверх
[Agent Client Protocol v1](https://agentclientprotocol.com/). Клиент запускает локальный процесс и обменивается
строками JSON-RPC 2.0 на stdin/stdout (по одному сообщению в строке). Это не сетевой сервер: stdout занят только
протоколом, диагностика идёт в stderr.

## Запуск

```powershell
dotnet build Freehand.slnx
dotnet run --project src/Freehand.Acp            # или собранный src/Freehand.Acp/bin/Debug/net11.0/Freehand.Acp
```

```text
Freehand.Acp [acp]                 ACP-сервер: строки JSON-RPC на stdin/stdout
Freehand.Acp mcp tools <сервер> [инструмент] [--json]
Freehand.Acp mcp call <сервер> <инструмент> ['<JSON>'|-]
Freehand.Acp mcp list
Freehand.Acp --version | --help
```

Модель берётся из окружения, как у `freehand`: `FREEHAND_MODEL`/`OPENAI_MODEL`, `FREEHAND_API_KEY`/`OPENAI_API_KEY`,
`FREEHAND_BASE_URL`/`OPENAI_BASE_URL` (OpenAI Chat Completions через `OpenAIChatClientProvider`). Без ключа
`session/new` ещё открывается, а первый `session/prompt` завершается ошибкой аутентификации с подсказкой задать
ключ. Сессии создаются в `<FREEHAND_HOME>/sessions` (по умолчанию `~/.freehand/sessions`), память `MEMORY.md`
обоих уровней подключается; окно контекста берётся из `Freehand.Catalog.ModelMetadata` по имени модели.

Пример настройки клиента (Zed, формат из документации оригинала):

```json
{
  "agent_servers": {
    "Freehand": {
      "type": "custom",
      "command": "/absolute/path/to/Freehand.Acp",
      "args": [],
      "env": {}
    }
  }
}
```

## Поддерживаемая поверхность протокола

- `initialize` — протокол v1; `agentInfo` (`freehand`, версия), `agentCapabilities`: `loadSession: true`,
  `promptCapabilities: { image: true, embeddedContext: true }`, `mcpCapabilities: { http: true, sse: false }`,
  `authMethods: []`. Повторный `initialize` — ошибка.
- `session/new` — новая сессия в существующем абсолютном `cwd`; принимает `mcpServers` клиента.
- `session/load` — загрузка сохранённой сессии по точному `sessionId`; `cwd` должен совпадать с сохранённым
  рабочим каталогом; история повторяется (`session/update`), а не исполняется; следующий ход обновляет
  модель-видимый список MCP-серверов.
- `session/prompt` — ход с потоком `session/update` (`agent_message_chunk`, `agent_thought_chunk` при
  рассуждениях, `tool_call`/`tool_call_update`). Текст, ссылки на ресурсы, встроенные UTF-8-ресурсы и картинки
  (`image`, `resource` с image-содержимым) принимаются; до 8 картинок на запрос. Картинки подставляются в
  сообщение пользователя через `AcpImageChatClient` частями `DataContent`, поэтому сохраняются в `context.json`.
- `session/cancel` — отмена запроса модели, команды и активного MCP-вызова; исходный `session/prompt`
  разрешается как `cancelled`, сессия остаётся пригодной для следующего хода.
- Второй `session/prompt` в занятую сессию отклоняется, а не превращается в steering. Разные сессии могут идти
  параллельно (до 64 открытых на процесс).

## Сессионные MCP-серверы

Клиент может передать в `session/new`/`session/load` **stdio**-серверы (`name`, `command`, `args`, `env`) и
**Streamable HTTP** (`type: "http"`, `name`, `url`, `headers`); `env`/`headers` — массивы `{ "name", "value" }`.
Поддерживаются `AcpMcpBroker`, `AcpMcp`, `AcpMcpBridge`, `AcpMcpCli`:

- серверы клиента принадлежат только сессии; имена проверяются (буквы, цифры, `_ . -`, до 128 символов), коллизии
  с глобальными именами (`AcpServerOptions.GlobalMcpServerNames`) и дубли отклоняются;
- модель видит имена и вызывает инструменты через оболочку командой `McpCommand` (`Freehand.Acp mcp --session
  "{session}" …`); метка `{session}` заменяется каталогом сессии, потому что ядро порта не передаёт оболочке
  `FREEHAND_SESSION`;
- живые соединения и stdio-процессы переиспользуются внутри сессии, но не между сессиями; одновременные вызовы
  одного сервера отклоняются как занятые; значения `env`/заголовки — литеральные, без раскрытия `${VAR}`;
- спецификации и секреты живут только в памяти и приватных каналах; на диск попадают имена, маркеры удаления и
  адрес приватного сокета; ошибки транспорта очищаются от заголовков и URL; удалённые/отключённые привязки
  закрываются (fail closed), а не падают на одноимённый глобальный сервер;
- ограничения: 16 МиБ на входящий кадр ACP, 64 открытые сессии, 64 MCP-сервера клиента на сессию, ожидание
  MCP-вызова до 120 с; очередь вывода ограничена (застрявший клиент отключается, `stallTimeout` по умолчанию 5 с).

## HTML-превью (`Freehand.Preview`)

`src/Freehand.Acp/Preview` — отдельная библиотека `Freehand.Preview` (порт `html_preview.py`), в сам
`AcpServer`/`AcpSession` пока не подключённая (используется тестами `HtmlPreviewTests`).
`HtmlPreviews` поднимает loopback-сервер на `127.0.0.1:0` по первому `Url(path)`,
выдаёт случайный грант на каталог файла и отдаёт только статические файлы разрешённых типов из этого каталога:
до 30 МБ, без скрытых сегментов, проверка `Host`, CSP `sandbox allow-scripts` без `allow-same-origin`,
`Access-Control-Allow-Origin: *`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`,
`Referrer-Policy: no-referrer`. Выдача грантов и файловые API остаются за веб-бэкендом.

## Отличия от оригинала

- Ядро порта (`Freehand.Core.Agent`) не потоковое: текст ответа приходит одним `agent_message_chunk`, вывод
  команды — итоговым `tool_call_update` (без промежуточных `tool_output`).
- Нет событий повтора запроса (`retry`/`transport_fallback`) и статусов `stopped_refusal`/`context_full` — их нет
  в ядре порта.
- Первое сообщение сессии получает только заметку `<mcp_servers>`: окружение, `AGENTS.md` и скиллы в ядре порта
  в блок `<context>` не собираются для ACP (как и в оригинальном `AcpServer`, где это делает `session.py`).
- Отдельной подкоманды `freehand acp` у CLI нет — это самостоятельная программа `Freehand.Acp`. Вход в ChatGPT
  и выбор провайдера/модели через ACP не поддерживаются: модель задаётся переменными окружения.
- `session.json`/`config.json` сессии создаются в раскладке оригинала (`workdir`, `project`, `interactive`,
  `project_instructions=false`), но без полей конфигурации провайдера.
- Живая проверка в Zed/JetBrains/браузерных хостах не проводилась; тесты `AcpTests`, `AcpMcpTests`,
  `AcpStdioTests`, `HtmlPreviewTests` используют подставные модель и MCP-серверы.

## Безопасность

ACP — интеграция, а не песочница и не слой подтверждений: команды по-прежнему исполняются с правами
пользователя без ACP-permission-запросов; stdio MCP-серверы клиента исполняются от того же пользователя.
Открытие ACP-сессии не делает папку доверенной автоматически — доверие к проекту берётся из `config.json`
(решение принимается интерактивным запуском Freehand в этой папке), иначе проектные инструкции и скиллы не
подключаются. Подробнее — [security.md](security.md).
