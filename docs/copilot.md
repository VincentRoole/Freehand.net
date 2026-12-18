# GitHub Copilot in Freehand.NET

[English](copilot.md) | [中文](zh/copilot.md)

Freehand.NET uses a GitHub Copilot subscription through the **official Copilot CLI** (runtime `@github/copilot`,
SDK protocol v4) over JSON-RPC 2.0 on stdio. Third-party IDE OAuth clients, foreign tokens and undocumented
inference endpoints are not used. The bridge is a port of the original `runtime/copilot.py` and
`copilot_bridge.py`, written in C# and requiring no Python.

## Where the runtime comes from

The CLI version is pinned to `1.0.119` (as in `microsoft-copilot-sdk==2.0.6`). The executable is looked up in this
order:

1. `COPILOT_CLI_PATH` — path to `copilot`/`copilot.exe` (error if empty or missing);
2. the cache `copilot-sdk/cli/<version>/prebuilds/<platform>/copilot[.exe]` (`%LOCALAPPDATA%` on Windows,
   `$XDG_CACHE_HOME` or `~/.cache` on Linux, `~/Library/Caches` on macOS — the Python SDK layout is preserved);
3. `copilot`/`copilot.exe` on `PATH`;
4. download the official `github/copilot-cli` release (platform asset + `SHA256SUMS.txt`, SHA-256 verified) and
   unpack it into the cache. Disable with `COPILOT_SKIP_CLI_DOWNLOAD=1/true/yes`; the download base URL can be
   overridden with `COPILOT_CLI_DOWNLOAD_BASE_URL` (or `FREEHAND_COPILOT_DOWNLOAD_BASE_URL`).

The process is started as `copilot --headless --no-auto-update --stdio` with
`COPILOT_HOME=<FREEHAND_HOME>/copilot-sdk` and `COPILOT_DISABLE_KEYTAR=1`; `COPILOT_PROVIDER*`,
`GITHUB_COPILOT_API_TOKEN` and `COPILOT_API_URL` are removed from the child environment so the connection does not
silently become BYOK/a proxy.

## Sign-in and storage

- The official runtime performs sign-in (GitHub device flow). Freehand shows `https://github.com/login/device` and
  a one-time code; in the terminal `freehand-agents login copilot` first asks for consent to store the sign-in in a
  file (or requires `--allow-plaintext`); in Web it is `POST /api/login` with `allow_plaintext: true` after
  confirming on the page.
- The system keyring is disabled, so the sign-in is stored in a file under `<FREEHAND_HOME>/copilot-sdk`. A denial
  saves nothing; environment tokens `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, `GITHUB_TOKEN` work without a saved
  sign-in (the official runtime has priority).
- `copilot-status.json` holds only `authenticated` and `login` for the interface. Credentials never reach
  `auth.json`, logs or request traces. Changing the status file restarts the runtime process.
- `freehand-agents logout copilot` / `POST /api/logout` remove the runtime-managed active sign-in; revoking the
  GitHub grant is done manually in **Settings → Applications → Authorized OAuth Apps**.
- Supported commands: `status`, `login`, `logout`, `models`, `call`:

```bash
freehand-agents login copilot --allow-plaintext [--no-browser] [--default]
freehand-agents models --provider copilot
freehand-agents status
freehand-agents logout copilot
```

The standalone `freehand` CLI does not reference `Freehand.Auth`; `freehand login copilot` prints that sign-in is
unavailable there. Use `freehand-agents`, the Host TUI, or the web UI.

## What happens on every call

1. An empty SDK session is created with Freehand's system prompt (`mode: replace`) and tool declarations
   (`defer: never`, `hasHandler: false`, `overridesBuiltInTool: true`, `availableTools: ["custom:<name>"]`).
2. Config/instruction discovery, repository and host hooks, memory, skills, infinite sessions, cross-session
   storage and auto-continuation are disabled; `maxToolTurns: 1`, streaming events enabled.
3. Freehand history (user/assistant/tool messages, tool calls and results, inline image data URLs) is imported via
   `session.history.importConversation`; tools are not executed inside the SDK.
4. `session.sendMessages` with an empty message list requests one model turn. Text, reasoning, usage and tool calls
   come back to Freehand; the temporary session is interrupted and deleted.
5. If the organization/device sets managed settings or the policy is not allowed, the connection is rejected
   (`403`) rather than bypassed. Service error texts never cross the bridge — only fixed explanations.

Reasoning (`reasoning_effort`) is passed only to models where Copilot reports `capabilities.supports.reasoningEffort`.
The context window and imported context size come from `usage_info`/metadata attribution and are applied by the
core to the meter and compaction; they are not written into `config.json` and are re-measured on the next run.

## Limitations

- A custom `api_base`, gateways, alternative `auth`, `request_extra` and `max_output_tokens` are rejected: Copilot
  uses the official runtime sign-in only.
- Images are inline `data:` URLs only; remote URLs and paths are not accepted.
- First launch needs the network to download the runtime (unless installed or `COPILOT_CLI_PATH` is set).
- Copilot subscription quotas, AI Credits and policies apply; Freehand's local cost estimate is not a Copilot bill.
