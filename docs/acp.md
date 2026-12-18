# ACP: Freehand.NET in an editor or another client

[English](acp.md) | [中文](zh/acp.md)

`src/Freehand.Acp` ports `src/freehand/acp.py`, `acp_mcp.py` and `html_preview.py` onto
[Agent Client Protocol v1](https://agentclientprotocol.com/). A client starts a local process and exchanges JSON-RPC
2.0 lines on stdin/stdout (one message per line). It is not a network server: stdout carries only the protocol,
diagnostics go to stderr.

## Launch

```powershell
dotnet build Freehand.slnx
dotnet run --project src/Freehand.Acp            # or the built src/Freehand.Acp/bin/Debug/net11.0/Freehand.Acp
freehand acp [-m <model>] [--base-url <url>] [--thinking <level>]   # from the CLI, with saved provider settings
```

```text
Freehand.Acp [acp]                 ACP server: JSON-RPC lines on stdin/stdout
Freehand.Acp mcp tools <server> [tool] [--json]
Freehand.Acp mcp call <server> <tool> ['<JSON>'|-]
Freehand.Acp mcp list
Freehand.Acp --version | --help
```

The model comes from the environment, as with `freehand`: `FREEHAND_MODEL`/`OPENAI_MODEL`,
`FREEHAND_API_KEY`/`OPENAI_API_KEY`, `FREEHAND_BASE_URL`/`OPENAI_BASE_URL` (OpenAI Chat Completions through
`OpenAIChatClientProvider`). Without a key `session/new` still opens, and the first `session/prompt` ends with an
authentication error suggesting a key. Sessions live in `<FREEHAND_HOME>/sessions` (default
`~/.freehand/sessions`); both `MEMORY.md` levels are connected; the context window comes from
`Freehand.Catalog.ModelMetadata` by model name.

The CLI's `freehand acp` builds the same server with the configured provider (including saved keys and the
`config.json` model/base URL) and accepts `-m/--model`, `--base-url`, `--thinking`.

Example client setup (Zed, format from the original documentation):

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

## Supported protocol surface

- `initialize` — protocol v1; `agentInfo` (`freehand`, version), `agentCapabilities`: `loadSession: true`,
  `promptCapabilities: { image: true, embeddedContext: true }`, `mcpCapabilities: { http: true, sse: false }`,
  `authMethods: []`. A second `initialize` is an error.
- `session/new` — a new session in an existing absolute `cwd`; accepts client `mcpServers`.
- `session/load` — load a saved session by exact `sessionId`; `cwd` must match the saved working directory;
  history is replayed (`session/update`), not executed; the next turn updates the model-visible MCP server list.
- `session/prompt` — a turn with a stream of `session/update` (`agent_message_chunk`, `agent_thought_chunk` for
  reasoning, `tool_call`/`tool_call_update`). Text, resource links, embedded UTF-8 resources and images (`image`,
  `resource` with image content) are accepted; up to 8 images per request. Images are inserted into the user
  message via `AcpImageChatClient` as `DataContent` parts, so they are kept in `context.json`.
- `session/cancel` — cancels the model request, a command and an active MCP call; the original `session/prompt`
  resolves as `cancelled`, and the session remains usable for the next turn.
- A second `session/prompt` into a busy session is rejected rather than becoming steering. Different sessions may
  run in parallel (up to 64 open per process).

## Session MCP servers

The client can pass **stdio** servers (`name`, `command`, `args`, `env`) and **Streamable HTTP** servers
(`type: "http"`, `name`, `url`, `headers`) in `session/new`/`session/load`; `env`/`headers` are arrays of
`{ "name", "value" }`. `AcpMcpBroker`, `AcpMcp`, `AcpMcpBridge`, `AcpMcpCli` implement this:

- client servers belong to the session only; names are validated (letters, digits, `_ . -`, up to 128 chars),
  collisions with global names (`AcpServerOptions.GlobalMcpServerNames`) and duplicates are rejected;
- the model sees names and calls tools through the shell via the `McpCommand` bridge (`Freehand.Acp mcp --session
  "{session}" …`); the `{session}` label is replaced with the session directory, and the core also exports
  `FREEHAND_SESSION` to shell commands;
- live connections and stdio processes are reused within a session but not between sessions; concurrent calls to
  one server are rejected as busy; `env` values and headers are literal, with no `${VAR}` expansion;
- specifications and secrets stay in memory and private channels; disk gets names, deletion markers and the
  private socket address only; transport errors are stripped of headers and URLs; removed/disabled bindings fail
  closed instead of falling back to a same-named global server;
- limits: 16 MiB per incoming ACP frame, 64 open sessions, 64 client MCP servers per session, MCP call wait up to
  120 s; the output queue is bounded (a stuck client is disconnected, `stallTimeout` defaults to 5 s).

## HTML previews (`Freehand.Preview`)

`src/Freehand.Acp/Preview` is the separate `Freehand.Preview` library (a port of `html_preview.py`). It is now
referenced by `Freehand.Web` (the web API returns a loopback `preview_url` for eligible files) and is not connected
to `AcpServer`/`AcpSession` yet. `HtmlPreviews` starts a loopback server on `127.0.0.1:0` at the first
`Url(path)`, issues a random grant for the file's folder and serves only static files of allowed types from that
folder: up to 30 MB, no hidden segments, `Host` check, CSP `sandbox allow-scripts` without `allow-same-origin`,
`Access-Control-Allow-Origin: *`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`,
`Referrer-Policy: no-referrer`. Grant issuance and file APIs remain with the web backend.

## Differences from the original

- The ACP host creates `AgentOptions` without enabling streaming, and session config leaves `stream` at its default
  `false`: a reply arrives as one `agent_message_chunk`, and command output as a final `tool_call_update` (without
  intermediate `tool_output`). The core (`Freehand.Core.Agent`) itself supports streaming; ACP does not enable it
  yet.
- There are no request-retry notifications (`retry`/`transport_fallback`) and no `stopped_refusal`/`context_full`
  statuses as ACP notifications.
- The first message of a session gets only the `<mcp_servers>` note: environment, `AGENTS.md` and skills are not
  assembled into a `<context>` block for ACP (as in the original `AcpServer`, where `session.py` does that).
- `session.json`/`config.json` are created in the original layout (`workdir`, `project`, `interactive`,
  `project_instructions=false`) without provider settings fields.
- Live checks in Zed/JetBrains/browser hosts were not performed; `AcpTests`, `AcpMcpTests`, `AcpStdioTests` and
  `HtmlPreviewTests` use fake models and MCP servers.

## Security

ACP is an integration, not a sandbox or an approval layer: commands still run with the user's permissions without
ACP permission requests; client stdio MCP servers run as the same user. Opening an ACP session does not make the
folder trusted automatically — trust comes from `config.json` (decided by an interactive Freehand run in that
folder); otherwise project instructions and skills are not connected. See [security.md](security.md).
