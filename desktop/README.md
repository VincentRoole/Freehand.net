# Freehand desktop (Electron)

Окно вокруг локального `freehand-web` — сервера браузерного интерфейса из `src/Freehand.Web`.
Оболочка не содержит логики агента: она находит исполняемый файл `freehand-web`, запускает его на свободном порту
`127.0.0.1`, ждёт адрес страницы с одноразовым токеном и открывает его в окне Electron. Сессии, настройки и ключи
те же, что у терминала и браузера, — в `~/.freehand` (`FREEHAND_HOME`).

```
desktop app (Electron)  ──запускает──▶  freehand-web --port 0 --cwd <папка>  ──▶  http://127.0.0.1:<порт>/?token=…
        │                                       │
        └──────── показывает страницу ◀─────────┘   src/Freehand.Web/wwwroot/ (та же страница, что в браузере)
```

## Отличия от оригинала

- **Сервер — C# `freehand-web`.** В оригинале оболочка вызывала `freehand web --background` и находила фоновый
  сервер через `~/.freehand/web.json`; у `freehand-web` такого режима нет (он работает на переднем плане и не пишет
  `web.json`). Поэтому `main.js` запускает `freehand-web --port 0 --cwd <папка>`, читает строку
  `Freehand web is running: http://127.0.0.1:<порт>/?token=…` и сам владеет процессом: при выходе из приложения
  сервер останавливается через `POST /api/shutdown` (а при отказе — принудительно). Запущенные ходы при закрытии
  окна завершаются вместе с сервером; сессии и черновики остаются на диске.
- **Нет Python и PyInstaller.** В оригинале `scripts/bundle-cli.sh` собирал frozen-CLI PyInstaller и клал его в
  `Resources/freehand/`. Здесь `npm run publish:web` (`scripts/publish-web.js`) вызывает
  `dotnet publish ../src/Freehand.Web -c Release -r <rid> --self-contained true -o runtime/freehand-web`;
  electron-builder кладёт эту папку в `Resources/freehand-web/`. Сборка требует .NET 11 SDK и пакеты runtime для
  целевой платформы; в этом окружении она не выполнялась.
- **Проверка обновлений настраивается и деградирует.** В `package.json` поля `freehandUpdateApi` (база GitHub API,
  например `https://api.github.com/repos/<owner>/<repo>/releases`) и `freehandUpdateReleases` (база страниц релизов,
  например `https://github.com/<owner>/<repo>/releases`) по умолчанию пусты. Их можно задать также переменными
  `FREEHAND_UPDATE_API` и `FREEHAND_UPDATE_RELEASES`. Пока они пусты, **Help → Check for Updates…** отвечает
  «Updates are not configured for this build», ничего не скачивая и не устанавливая. Если лента задана, но
  `electron-updater` недоступен или загрузка не удалась, предлагается ручная загрузка установщика или страница
  релиза. Канал (`freehandUpdateChannel`) и признак подписи macOS (`freehandMacSigned`) — как в оригинале.
  Публикация релизов (`scripts/release-updates.js`) требует задать `freehandReleaseRepository` или
  `FREEHAND_RELEASE_REPO`; в репозитории порта она не настроена.
- **Окна и уведомления** перенесены без изменений: размер и место окна запоминаются в `state.json` Electron,
  ссылки открываются в системном браузере, навигация за пределы страницы сервера запрещена, своя карточка
  уведомления (`notice.js`, `notice.html`, `notice-sound.js`) показывает завершившийся в фоне ход и открывает его
  сессию, `attention` ставит точку на значке Dock или мигает кнопкой в панели задач.
- **Восстановление черновиков** (`recovery.js`) пишет изменения интерфейса, не дошедшие до сервера, в
  `<userData>/draft-recovery.json` (0600, не больше 96 МБ) и повторяет их через `POST /api/workbench/state` после
  перезапуска сервера. Ключи — `freehand.*`, `folded`, `next`, `noside`, как в оригинале и в `Workbench.UiKeys`.
- **Режим разработки** (`development.js`): при запуске не из упакованной сборки страница берётся из
  `src/Freehand.Web/wwwroot/` этого репозитория, а не из встроенной копии сервера; API, вход и поток событий
  остаются у сервера.
- **Меню и горячие клавиши** — те же: File (New Session, Open Folder…, Go Anywhere…, Settings…), Edit (Find…,
  Find Next/Previous), View (панели рабочей области Files/Git/Terminal/Inbox/Service Health, Toggle Sidebar,
  масштаб), Help (Service Health & Recovery, Check for Updates…). Страница слушает команды меню через
  `window.freehandDesktop.onCommand`. Горячие клавиши можно менять через IPC `set-shortcuts` (как в оригинале).

## Запуск из исходников

Нужны Node 22.12 или новее, .NET 11 SDK и собранный `freehand-web`.

```powershell
# из корня репозитория
dotnet build Freehand.slnx

cd desktop
npm install
npm start          # FREEHAND_WEB_BIN=/path/to/freehand-web npm start — указать конкретный файл
npm run check      # статическая проверка без Electron и node_modules
npm run smoke      # загрузить страницу в скрытом окне, напечатать одну строку JSON, выйти
```

`main.js` ищет `freehand-web` (`freehand-web.exe` на Windows) в таком порядке:

1. переменные `FREEHAND_WEB_BIN`, затем `FREEHAND_BIN`;
2. вывод сборки рядом с репозиторием: `src/Freehand.Web/bin/{Release,Debug}/<tfm>/freehand-web[.exe]`
   (и `publish/` внутри них), затем `desktop/runtime/freehand-web/`;
3. `Resources/freehand-web/` упакованного приложения (`process.resourcesPath`);
4. путь, выбранный когда-то в диалоге восстановления (`state.json`, поле `cli`);
5. `PATH` и обычные места установки (`~/.local/bin`, `/opt/homebrew/bin`, `/usr/local/bin`).

Если сервер не стартовал, диалог предлагает повторить, выбрать файл, открыть папку данных, показать подсказку по
сборке или выйти. Пока окно открыто, `keepServer` раз в минуту проверяет `GET /api/ping` (с Bearer-токеном) и после
двух неудач перезапускает сервер; `restart-service` и Settings → Service Health делают то же по требованию.
Поле `stale` из ответа будущего фонового режима оболочка понимает, но `freehand-web` сейчас его не возвращает.

`FREEHAND_DESKTOP_SHOT=/путь/к/окну.png npm run smoke` (или переменная перед `node scripts/run-electron.js
--smoke`) дополнительно сохраняет снимок окна.

## Проверка

```powershell
npm run check      # файлы, package.json, node --check всех .js, хеши значков
```

`npm run check` не требует Electron и `node_modules`. `npm start`, `npm run smoke` и `npm run dist` требуют
установленных npm-зависимостей и графической сессии; в окружении, где готовился порт, Electron не устанавливался,
поэтому запуск окна, уведомления, восстановление и упаковка **не проверены** — проверены только синтаксис
(`node --check`) и логика `updates.js`/`recovery.js` в Node.

## Сборка приложения и установщиков

```bash
npm run app        # dotnet publish freehand-web + распакованное приложение Electron (scripts/dev-app.js)
npm run dist       # dotnet publish freehand-web + electron-builder: dmg/zip на macOS, AppImage/deb/rpm на Linux
```

`npm run app` — отладочная сборка: на macOS она подписывается ad-hoc и отключает hardened runtime, чтобы загрузились
фреймворки Electron; распространять её как подписанный релиз нельзя. `npm run dist` оставляет hardened runtime и
нотаризацию. Для подписи и нотаризации macOS нужны учётные данные Apple Developer ID; Windows-сборка в
`package.json` описана только значком (`build.win.icon`), установщик и обновления для Windows не настраивались.

`build/icon.png` и `build/icon-mac.png` взяты из оригинала (MIT, `microsoft/FreeHand`) и соответствуют
`src/Freehand.Web/wwwroot/favicon.svg`; хеши в `build/icons.json` пересчитаны под путь порта. Скрипт оригинала
`render-icons.py` (Python + Pillow/resvg) не переносился — при смене значка его можно отрисовать любым способом и
обновить `icons.json`.

## Файлы

| Файл | Назначение |
|---|---|
| `main.js` | окно, запуск и перезапуск `freehand-web`, меню, IPC, уведомления, обновления |
| `preload.js` | мост `window.freehandDesktop` (папка, сохранение, уведомления, команды меню, миниатюры) |
| `recovery.js` | write-ahead копия черновиков и настроек интерфейса на время недоступности сервера |
| `updates.js` | поиск релизов, установка обновлений, ручная загрузка; без настроенной ленты — отказ без действий |
| `notice.js`, `notice.html`, `notice-preload.js`, `notice-sound.js` | своя карточка уведомления о завершившемся ходе |
| `development.js` | подмена файлов страницы на `src/Freehand.Web/wwwroot/` в режиме разработки |
| `scripts/check.js` | статическая проверка без Electron |
| `scripts/run-electron.js` | запуск Electron из Node, `--smoke` выставляет `FREEHAND_DESKTOP_SMOKE=1` |
| `scripts/publish-web.js` | `dotnet publish` самодостаточного `freehand-web` в `runtime/freehand-web/` |
| `scripts/dev-app.js` | отладочная сборка electron-builder (`freehandDevelopment=true`) |
| `scripts/release-updates.js` | слияние и публикация артефактов релиза (репозиторий не настроен) |
| `build/` | значки, `entitlements.mac.plist`, хеши `icons.json` |
