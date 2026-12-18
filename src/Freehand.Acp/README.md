# Freehand.Acp

**English** | [中文](README.zh.md)

A port of ACP v1 (`src/freehand/acp.py`, `acp_mcp.py`) over JSON-RPC 2.0 on stdio.

## Public entry points

- `AcpServer` — message parsing and handling (`Receive`, `ReceiveUtf8`), sessions, `session/update`, cancellation,
  history loading; the transport is supplied through the `send` delegate.
- `AcpStdio.RunAsync(Stream input, Stream output, AcpServerOptions options, ...)` — the stdio transport with a
  16 MiB frame limit and a bounded output queue (a stuck client is released after `stallTimeout`, 5 s by default).
- `AcpMcpBroker`, `AcpMcp`, `AcpMcpBridge`, `AcpMcpCli` — validation of client `mcpServers`, session bindings with
  tombstones, the broker's private socket, stdio/Streamable HTTP connections through `ModelContextProtocol`, and
  the `mcp tools/call` CLI bridge for the model.
- The `Freehand.Acp` executable: with no arguments (or `acp`) it starts ACP on stdio (model from the environment
  `FREEHAND_*`/`OPENAI_*`); `mcp ...` is the bridge to session MCP servers via `FREEHAND_SESSION`/`--session`.

## Connecting from Host/CLI

```csharp
var options = new AcpServerOptions
{
    SessionsRoot = Path.Combine(FreehandPaths.Home(), "sessions"),
    Version = MyVersion,
    GlobalMcpServerNames = mcpConfigs.Keys,          // global MCP names the client may not occupy
    McpCommand = "\"dotnet\" \"path/Freehand.Acp.dll\" mcp --session \"{session}\"",
    Configure = info =>
    {
        // Check the key/connection; throw AcpAuthenticationException when credentials are missing.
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

`Configure` is called on the first turn of a session (not in `session/new`), so a missing key does not prevent
opening a session. The session directory and working directory are filled in by ACP itself. `{session}` in
`McpCommand` is replaced with the session directory; the core also passes `FREEHAND_SESSION` to shell commands.
The CLI's `freehand acp` subcommand uses the same options with the saved provider settings.

## Differences from the original

- The ACP host creates `AgentOptions` with streaming off (and session config leaves `stream` at `false`): a reply
  arrives as one `agent_message_chunk`, and command output as a final `tool_call_update` (without intermediate
  `tool_output`). The core does support streaming; ACP does not enable it yet.
- There are no request-retry notifications (`retry`/`transport_fallback`) and no `stopped_refusal`/`context_full`
  statuses as ACP notifications.
- The first message of a session gets only the `<mcp_servers>` note (environment, `AGENTS.md` and skills are not
  assembled into a `<context>` block for ACP); on session load the MCP update note is inserted for the next turn as
  in the original.
- `session.json`/`config.json` are created in the original format (`workdir`, `project`, `interactive`,
  `project_instructions=false`) without provider settings fields.
- `Preview/` is the separate `Freehand.Preview` library; `Freehand.Web` uses it, `AcpServer` does not yet.
