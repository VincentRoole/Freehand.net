# Freehand.NET security model

[English](security.md) | [中文](zh/security.md)

Freehand is a local tool that acts with your permissions. There is no sandbox by default and no confirmation prompt:
you draw the boundary around Freehand, and the model makes decisions inside it. This matches the original
(`docs/security.md` in FreeHand); below is what the port does and where it still differs from the original.

- **Commands run as you.** Any model command can read or change accessible files, use the network and use your
  credentials (SSH keys, git, cloud CLIs). Nobody asks first — in the terminal, the browser, the desktop shell,
  headless runs or ACP. The `pre_bash` hook from `~/.freehand/config.json` sees the command first and can block it
  (non-zero exit): it is connected to the core `AgentOptions.PreBashHook` and fires before execution in `-p`, the
  TUI and Web; the command does not start and the model gets the reason (`bash: blocked by hook: …`). User hooks are
  a separate mechanism: the AGENT-HOOKS observe mode (`Freehand:Hooks:Enforce=false`) does not disable them; only
  `--no-hooks` / `Freehand:Hooks:Enabled=false` does.
- **Untrusted code goes into a container or VM.** Isolation comes from running Freehand in a container with the
  project and without the rest of the home directory.
- **Optional write sandbox (`sandbox: true` / `--sandbox`).** An explicit opt-in, ported from Neo's `bash.rs`: it
  limits *writes* only (reads, network and your credentials are unaffected). Model commands may write to the working
  directory, the session directory and its `tmp` subdirectory (`TMPDIR`/`TEMP`/`TMP` point there), plus the linked
  Git directories when the working directory is a `git worktree`; everything else is read-only. Linux runs commands
  through `bwrap` (`--ro-bind / /`, `--dev`, `--proc`, `--tmpfs /tmp`, `--bind` for each writable root), macOS through
  `sandbox-exec` with a generated profile; Windows has no supported mechanism. Without `bwrap` on `PATH`, or on
  Windows, enabling the sandbox is an error *before any command runs* — Freehand never silently runs unsandboxed.
  This is a deliberate addition over the original FreeHand. Timeouts, cancellation and the Windows job object behave
  the same. See [config.md](config.md).
- **Repository content is untrusted input.** On the first run in a folder, `freehand` asks whether to trust it; Web
  answers `409 needs_trust` when a session is created in a new folder and waits for `POST /api/trust`. `AGENTS.md` /
  `CLAUDE.md`, project skills and project `MEMORY.md` are connected only in a trusted folder (the `projects` key in
  `~/.freehand/config.json`). An ACP session never trusts a folder automatically. The model still reads whatever it
  asks for, and a hostile file/page can steer it (prompt injection); without a sandbox, a steered model can do
  anything a command can.
- **Opening a folder starts nothing from it.** Reading files, the Git panel and snapshots use Git without hooks and
  external diff: `-c core.fsmonitor=false`, for reads additionally `--no-optional-locks` and `core.hooksPath` on an
  empty device, `core.quotePath=false`; `GIT_*` variables are removed from the environment, `GIT_TERMINAL_PROMPT=0`,
  `GIT_LITERAL_PATHSPECS=1`, `credential.interactive=false`. Only human-confirmed actions (commit, push, pull,
  merge) run hooks and signing.
- **Push goes where it was confirmed.** The Git panel and `/push` show the remote branch before confirmation; Web
  passes `expect` ("remote/branch") and does not push if the configuration changed; the refspec does not let the
  remote widen the push.
- **Snapshots and cleanup stay in their directories.** `Snapshots` (`Freehand.Workbench`, used by Host `/undo`,
  `/rewind` and by the web `changes`/`rewind` API) keeps a private git repository in `~/.freehand/snapshots/` (or
  `snapshots.git` in the session), does not write the project index or branches, does not read or write links
  outside the directory, skips `.gitignore`d files, files over 1 MB and service directories (`node_modules`,
  `.venv`, caches); rollback is disabled when the working directory is the home directory or a drive root.
- **Environment is filtered by default, with an optional policy.** Model commands and user hooks (`pre_bash` and the
  other hooks from `~/.freehand/config.json`) get the process environment minus the variables whose names contain
  `KEY`, `SECRET`, `TOKEN`, `PASSWORD` or `CREDENTIAL` (case-insensitive): API keys do not reach the model's shell
  by accident, while `PATH`, `HOME`, `TEMP`/`TMPDIR`, `SystemRoot`, `COMSPEC`, `PATHEXT` and everything else stay.
  `shell_environment_policy` (`inherit`/`ignore_default_excludes`/`exclude`/`include_only`/`allow`/`set`, read by
  the core from the session `config.json` or the home `config.json` and validated when the file is read — an invalid
  value is an error, not a silent pass-through) changes that: `allow` hands named variables back on purpose,
  `ignore_default_excludes: true` restores the original's full inheritance. `FREEHAND_SESSION` is always added to
  the command environment; hooks use the policy from the same home `config.json` they are configured in. This is
  a deliberate deviation from the original FreeHand, which inherits everything unless asked otherwise. The policy
  is a filter, not a sandbox — a command can still read any file the process can (a key stored in a file, or the
  value of an allowed variable in a log). MCP servers are configured by you and keep their own environment rules
  (above). See [parity-report.md](parity-report.md) and [config.md](config.md).
- **`/undo` is a convenience, not a backup** (and in Web/`/undo`/`/rewind` it is limited to the snapshot rules
  above): it does not cover `.gitignore`d files, files over 1 MB, dependencies and caches, anything outside the
  working directory, or network changes.
- **Copilot and Google Cloud sign-in.** GitHub Copilot does not copy tokens into `auth.json`: the official Copilot
  CLI runs with `COPILOT_DISABLE_KEYTAR=1` and `COPILOT_HOME=<FREEHAND_HOME>/copilot-sdk`, so the sign-in (after
  explicit consent) lives in a file in that folder; `copilot-status.json` keeps only the login name and a flag. The
  bridge removes `COPILOT_PROVIDER*`, `GITHUB_COPILOT_API_TOKEN`, `COPILOT_API_URL` from the child environment and
  does not print runtime stderr or service error texts. Google Cloud uses the gcloud ADC file or
  `GOOGLE_APPLICATION_CREDENTIALS` (service account/`authorized_user`); the built-in OAuth loopback with PKCE writes
  `authorized_user` to the gcloud file with `0600` on Unix (on Windows the profile's ACLs), the access token lives
  only in memory, and refresh uses refresh token/JWT/GCE metadata. API keys and these sign-ins do not reach logs or
  model traces.
- **Local files.** Sessions in `~/.freehand/sessions/` are plain text with everything the model saw, including
  secrets from command output. A session directory and `~/.freehand/logs` on Unix are created with mode 0700
  (`Agent`, Host `Program.cs`); on Unix the Freehand home directory is kept at 0700 by `AuthStore`/Web
  `SecureHome`, and `auth.json` and `web.json` are written 0600. Other files such as `config.json` follow the
  process umask. The temporary shell script on Unix is 0600 and deleted after the command; saved skill scripts are
  0700. Chat provider responses may return a `401`; error texts are built without key material (`ProviderTests`).
- **Browser interface is local.** `freehand-web` listens only on `127.0.0.1`, checks `Host`/`Origin`, requires a
  Bearer token (or a short-lived ticket for images/PDF/files/SSE/`bootstrap.js`), serves CSP and
  `nosniff`/`no-referrer`. Anyone who knows the address with the token while the server runs can run commands as
  you. In normal mode the token is printed to stdout only; in `--daemon` mode the address and token are stored in
  `~/.freehand/web.json` with mode 0600 (the daemon log file is 0600 as well).
- **Desktop shell** — an Electron window with `contextIsolation`, `sandbox`, no `nodeIntegration`; the page cannot
  navigate outside the server origin, external links open in the system browser; IPC handlers check that the
  request came from the page window at the expected origin. The draft recovery copy in `<userData>/draft-recovery.json`
  is written with mode 0600 and limited to 96 MB. `Check for Updates…` downloads nothing while no feed is
  configured.
- **MCP servers are yours.** They come from your `appsettings.json`/`~/.freehand/mcp.json` or the project's
  `.mcp.json`/`mcp.json` (project servers only after confirmation showing the command, env and headers; with `-p` or
  redirected stdin untrusted project servers are skipped; `--trust-project-mcp` is for one run; for project servers
  `PATH`, `NODE_OPTIONS`, `LD_*`, `DYLD_*`, `DOTNET_STARTUP_HOOKS` and other code-loading variables are removed, and
  programs without a directory are looked up only in `PATH`). Calling an MCP tool runs with your permissions. In
  ACP, client servers live only in the session and their secrets are not written to disk.
- **ACP clients are trusted local applications.** `Freehand.Acp` accepts commands and MCP servers from the client
  that launched it, adds no sandbox, uses no ACP permission requests and does not delegate the client's
  file/terminal facilities.
- **No telemetry.** Apart from the configured model service, added MCP servers, the configured sign-in provider and
  the official Copilot runtime download (verified against the release `SHA256SUMS.txt`), network requests are made
  only by: the `wwwroot` page for site favicons from answers (`https://www.google.com/s2/favicons`, with
  `no-referrer`; private addresses and large code hosts are skipped; model icons are embedded); desktop update checks
  only when a feed is configured (`freehandUpdateApi`/`FREEHAND_UPDATE_API`). `Freehand.Catalog` and model metadata
  are read locally (`models.json`, bundled JSON); catalog sync does not use the network.
- **Classifier refusal stops the turn.** `ContentFilter` → status `stopped_refusal`; the answer is not saved and not
  executed, and the request is not retried on another model.
- **Secrets in logs.** `Journal.cs` masks the API key and key-like values; `ChatProviderSettings.ToString()` and
  error messages do not print the key (`ProviderTests` check that a 401 response contains no key parts).

## What to check on a shared computer

On Unix, Freehand sets `~/.freehand` to 0700 and `auth.json`/`web.json` to 0600 itself (see above); on Windows the
files use the user profile's ACLs. Keys passed as environment variables stay out of the model's commands unless their
names are allowed through `shell_environment_policy`. Review `~/.freehand/config.json` hooks (`pre_bash`) and
trusted `projects` before letting someone else use the same account.
