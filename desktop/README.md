# Freehand desktop (Electron)

**English** | [中文](README.zh.md)

A window around the local `freehand-web`, the browser-interface server from `src/Freehand.Web`. The shell contains
no agent logic: it finds the `freehand-web` executable, starts it on a free port on `127.0.0.1`, waits for the page
address with the one-time token and opens it in an Electron window. Sessions, settings and keys are the same as in
the terminal and browser — in `~/.freehand` (`FREEHAND_HOME`).

```
desktop app (Electron)  ──starts──▶  freehand-web --port 0 --cwd <folder>  ──▶  http://127.0.0.1:<port>/?token=…
        │                                       │
        └──────── shows the page ◀──────────────┘   src/Freehand.Web/wwwroot/ (same page as in the browser)
```

## Differences from the original

- **The server is the C# `freehand-web`.** In the original the shell ran `freehand web --background` and found the
  background server through `~/.freehand/web.json`; the C# server now also has a daemon mode (`freehand-web --daemon`,
  `web.json`, idle exit, `freehand-agents web --background`), but the desktop shell still launches
  `freehand-web --port 0 --cwd <folder>` in the foreground, reads the line
  `Freehand web is running: http://127.0.0.1:<port>/?token=…` and owns the process: when the app exits the server
  is stopped through `POST /api/shutdown` (or forcibly). Turns running when the window closes end with the server;
  sessions and drafts remain on disk.
- **No Python and no PyInstaller.** The original's `scripts/bundle-cli.sh` built a frozen PyInstaller CLI and put it
  in `Resources/freehand/`. Here `npm run publish:web` (`scripts/publish-web.js`) calls
  `dotnet publish ../src/Freehand.Web -c Release -r <rid> --self-contained true -o runtime/freehand-web`;
  electron-builder places that folder in `Resources/freehand-web/`. The build needs the .NET 11 SDK and runtime
  packs for the target platform; it was not executed in this environment.
- **Update checks are configurable and degrade gracefully.** In `package.json` the fields `freehandUpdateApi`
  (GitHub API base, e.g. `https://api.github.com/repos/<owner>/<repo>/releases`) and `freehandUpdateReleases`
  (release page base, e.g. `https://github.com/<owner>/<repo>/releases`) are empty by default. They can also be
  set with `FREEHAND_UPDATE_API` and `FREEHAND_UPDATE_RELEASES`. While empty, **Help → Check for Updates…** answers
  that updates are not configured for this build ("Updates are not configured for this build. Install the new
  version manually.", in Chinese “此构建没有配置更新，请手动安装新版本。”) without downloading or installing
  anything. If a feed is configured but `electron-updater` is unavailable or the download fails, the user is
  offered a manual installer download or the release page. The channel (`freehandUpdateChannel`) and the macOS
  signing flag (`freehandMacSigned`) match the original. Publishing releases (`scripts/release-updates.js`)
  requires `freehandReleaseRepository` or `FREEHAND_RELEASE_REPO`; it is not configured in this repository.
- **Windows and notifications** are ported unchanged: window size and position are stored in Electron's
  `state.json`, links open in the system browser, navigation outside the server page is blocked; the shell's own
  notification card (`notice.js`, `notice.html`, `notice-sound.js`) shows a turn that finished in the background
  and opens its session; `attention` sets a Dock dot or flashes the taskbar button.
- **Draft recovery** (`recovery.js`) writes UI changes that did not reach the server into
  `<userData>/draft-recovery.json` (0600, at most 96 MB) and replays them through `POST /api/workbench/state` after
  the server restarts. Keys: `freehand.*`, `folded`, `next`, `noside`, as in the original and `Workbench.UiKeys`.
- **Development mode** (`development.js`): when launched from an unpackaged build, the page is taken from this
  repository's `src/Freehand.Web/wwwroot/` rather than the server's embedded copy; API, sign-in and the event stream
  stay with the server.
- **Menus and shortcuts** are the same: File (New Session, Open Folder…, Go Anywhere…, Settings…), Edit (Find…,
  Find Next/Previous), View (Files/Git/Terminal/Inbox/Service Health panels, Toggle Sidebar, zoom), Help (Service
  Health & Recovery, Check for Updates…). The page listens for menu commands through
  `window.freehandDesktop.onCommand`. Shortcuts can be changed through the `set-shortcuts` IPC (as in the original).
- **The shell's own texts are Chinese and English** (`words.js`, one table per language, no i18n library): menu
  labels, the recovery and update dialogs, the notices the shell asks the page to show and the notification card.
  Once the page has loaded they follow the page's language (the one chosen in its Settings); before that, and for
  the startup recovery dialog, the system language decides — Chinese environments get Chinese, everything else
  English. `npm run check` verifies that both tables have the same keys.

## Running from source

Requires Node 22.12 or newer, the .NET 11 SDK and a built `freehand-web`.

```powershell
# from the repository root
dotnet build Freehand.slnx

cd desktop
npm install
npm start          # FREEHAND_WEB_BIN=/path/to/freehand-web npm start — pick a specific binary
npm run check      # static check without Electron and node_modules
npm run smoke      # load the page in a hidden window, print one JSON line, exit
```

`main.js` looks for `freehand-web` (`freehand-web.exe` on Windows) in this order:

1. `FREEHAND_WEB_BIN`, then `FREEHAND_BIN`;
2. build output next to the repository: `src/Freehand.Web/bin/{Release,Debug}/<tfm>/freehand-web[.exe]` (and
   `publish/` inside them), then `desktop/runtime/freehand-web/`;
3. `Resources/freehand-web/` of the packaged app (`process.resourcesPath`);
4. the path once chosen in the recovery dialog (`state.json`, field `cli`);
5. `PATH` and common install locations (`~/.local/bin`, `/opt/homebrew/bin`, `/usr/local/bin`).

If the server did not start, the dialog offers to retry, choose a file, open the data folder, show build advice or
quit. While the window is open, `keepServer` checks `GET /api/ping` (with the Bearer token) once a minute and
restarts the server after two failures; `restart-service` and Settings → Service Health do the same on demand. The
shell accepts the `stale` field of the daemon `ensure` response if it appears, but `freehand-web` itself does not
return it from `/api/ping`.

`FREEHAND_DESKTOP_SHOT=/path/to/window.png npm run smoke` (or the variable before `node scripts/run-electron.js
--smoke`) additionally saves a window screenshot.

## Verification

```powershell
npm run check      # files, package.json, node --check for every .js, icon hashes
```

`npm run check` needs no Electron and no `node_modules`. `npm start`, `npm run smoke` and `npm run dist` need
installed npm dependencies and a graphical session; in the environment where the port was prepared Electron was not
installed, so the window, notifications, recovery and packaging were **not verified** — only `node --check`
syntax and the `updates.js`/`recovery.js` logic in Node were checked.

## Building the app and installers

```bash
npm run app        # dotnet publish freehand-web + unpacked Electron app (scripts/dev-app.js)
npm run dist       # dotnet publish freehand-web + electron-builder: dmg/zip on macOS, AppImage/deb/rpm on Linux
```

`npm run app` is a debug build: on macOS it is ad-hoc signed and disables the hardened runtime so Electron
frameworks load; it must not be distributed as a signed release. `npm run dist` keeps the hardened runtime and
notarization. Signing and notarization on macOS need Apple Developer ID credentials; the Windows build in
`package.json` only has an icon (`build.win.icon`), the installer and updates for Windows were not configured.

`build/icon.png` and `build/icon-mac.png` come from the original (MIT, `microsoft/FreeHand`) and match
`src/Freehand.Web/wwwroot/favicon.svg`; the hashes in `build/icons.json` were recalculated for the port's path. The
original `render-icons.py` script (Python + Pillow/resvg) was not ported — if the icon changes, render it any way
and update `icons.json`.

## Files

| File | Purpose |
|---|---|
| `main.js` | window, starting/restarting `freehand-web`, menus, IPC, notifications, updates |
| `preload.js` | `window.freehandDesktop` bridge (folder, save, notifications, menu commands, thumbnails) |
| `recovery.js` | write-ahead copy of drafts and UI settings while the server is unavailable |
| `updates.js` | release lookup, update install, manual download; without a configured feed — no-op refusal |
| `words.js` | the shell's own texts in English and Chinese (menus, dialogs, update notices, notification card); which language counts as Chinese is decided only here |
| `notice.js`, `notice.html`, `notice-preload.js`, `notice-sound.js` | the shell's own notification card for a finished turn |
| `development.js` | serving page files from `src/Freehand.Web/wwwroot/` in development mode |
| `scripts/check.js` | static check without Electron |
| `scripts/run-electron.js` | launching Electron from Node, `--smoke` sets `FREEHAND_DESKTOP_SMOKE=1` |
| `scripts/publish-web.js` | `dotnet publish` of a self-contained `freehand-web` into `runtime/freehand-web/` |
| `scripts/dev-app.js` | debug electron-builder build (`freehandDevelopment=true`) |
| `scripts/release-updates.js` | merging and publishing release artifacts (repository not configured) |
| `build/` | icons, `entitlements.mac.plist`, `icons.json` hashes |
