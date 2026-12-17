# Freehand.Acp

Перенос ACP v1 (`src/freehand/acp.py`, `acp_mcp.py`) поверх JSON-RPC 2.0 на stdio.

## Публичный вход

- `AcpServer` — разбор и обработка сообщений (`Receive`, `ReceiveUtf8`), сессии, `session/update`, отмена,
  загрузка истории; транспорт передаётся делегатом `send`.
- `AcpStdio.RunAsync(Stream input, Stream output, AcpServerOptions options, ...)` — stdio-транспорт с кадром до
  16 МиБ и ограниченной очередью вывода (застрявший клиент отпускается через `stallTimeout`, по умолчанию 5 с).
- `AcpMcpBroker`, `AcpMcp`, `AcpMcpBridge`, `AcpMcpCli` — проверка `mcpServers` клиента, привязка сессии с
  надгробиями, приватный сокет брокера, stdio/Streamable HTTP подключения через `ModelContextProtocol`,
  CLI-мост `mcp tools/call` для модели.
- Исполняемый файл `Freehand.Acp`: без аргументов (или `acp`) запускает ACP на stdio (модель из окружения
  `FREEHAND_*`/`OPENAI_*`), `mcp ...` — мост к сессионным MCP-серверам по `FREEHAND_SESSION`/`--session`.

## Подключение из Host/CLI

```csharp
var options = new AcpServerOptions
{
    SessionsRoot = Path.Combine(FreehandPaths.Home(), "sessions"),
    Version = MyVersion,
    GlobalMcpServerNames = mcpConfigs.Keys,          // имена глобальных MCP-серверов: клиент не может их занять
    McpCommand = "\"dotnet\" \"путь/Freehand.Acp.dll\" mcp --session \"{session}\"",
    Configure = info =>
    {
        // Проверить ключ/подключение; при отсутствии учётных данных бросить AcpAuthenticationException.
        var selection = settings.Resolve();
        return new AcpAgentSetup(
            selection.Provider.CreateChatClient(selection.Connection),
            selection.CreateAgentOptions(
                info.SessionDirectory, info.WorkingDirectory, commandTimeout,
                additionalTools, combinedSystemPrompt, memory: settings.Memory));
    },
};
return await AcpStdio.RunAsync(
    Console.OpenStandardInput(), Console.OpenStandardOutput(), options, cancellationToken);
```

`Configure` вызывается при первом ходе сессии (не в `session/new`), чтобы отсутствие ключа не мешало открыть
сессию. Каталог сессии и рабочий каталог ACP подставляет сам. `{session}` в `McpCommand` заменяется каталогом
сессии: ядро порта не передаёт оболочке `FREEHAND_SESSION` (в оригинале его ставил `runtime/agent.py`).

## Отличия от оригинала

- Ядро порта (`Freehand.Core.Agent`) не потоковое: текст ответа приходит одним `agent_message_chunk`, вывод
  команды — итоговым `tool_call_update` (без промежуточных `tool_output`).
- Нет событий повтора запроса (`retry`/`transport_fallback`) и статусов `stopped_refusal`/`context_full` — их
  нет в ядре порта.
- Первое сообщение сессии получает только заметку `<mcp_servers>` (окружение/`AGENTS.md`/скиллы в ядре порта
  не формируются); при загрузке сессии заметка обновления MCP подставляется в следующий ход как в оригинале.
- `session.json`/`config.json` сессии создаются в формате оригинала (`workdir`, `project`, `interactive`,
  `project_instructions=false`), но без полей конфигурации провайдера.
