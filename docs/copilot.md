# GitHub Copilot в Freehand.NET

Freehand.NET использует подписку GitHub Copilot через **официальный Copilot CLI** (runtime `@github/copilot`,
протокол SDK v4) по JSON-RPC 2.0 поверх stdio. Сторонние OAuth-клиенты IDE, чужие токены и
недокументированные inference-endpoint'ы не используются. Мост — порт `runtime/copilot.py` и `copilot_bridge.py`
оригинала, но написан на C# и не требует Python.

## Где взять runtime

Закреплена версия CLI `1.0.119` (как в `microsoft-copilot-sdk==2.0.6`). Исполняемый файл ищется так:

1. `COPILOT_CLI_PATH` — путь к `copilot`/`copilot.exe` (ошибка, если файл пуст или отсутствует);
2. кэш `copilot-sdk/cli/<версия>/prebuilds/<платформа>/copilot[.exe]`
   (`%LOCALAPPDATA%` на Windows, `$XDG_CACHE_HOME` или `~/.cache` на Linux,
   `~/Library/Caches` на macOS — раскладка Python SDK сохранена);
3. `copilot`/`copilot.exe` в `PATH`;
4. загрузка официального релиза `github/copilot-cli` (asset платформы + `SHA256SUMS.txt`, проверка SHA-256) и
   распаковка в кэш. Отключается `COPILOT_SKIP_CLI_DOWNLOAD=1/true/yes`; базовый адрес загрузки можно
   переопределить через `COPILOT_CLI_DOWNLOAD_BASE_URL` (или `FREEHAND_COPILOT_DOWNLOAD_BASE_URL`).

Процесс запускается как `copilot --headless --no-auto-update --stdio` с `COPILOT_HOME=<FREEHAND_HOME>/copilot-sdk`,
`COPILOT_DISABLE_KEYTAR=1`; переменные `COPILOT_PROVIDER*`, `GITHUB_COPILOT_API_TOKEN` и `COPILOT_API_URL`
удаляются из окружения ребёнка, чтобы соединение не превратилось молча в BYOK/прокси.

## Вход и хранение

- Вход выполняет официальный runtime (GitHub device flow). Freehand показывает адрес
  `https://github.com/login/device` и одноразовый код; в терминале `freehand-agents login copilot` сначала
  спрашивает согласие на хранение входа в файле (или нужен `--allow-plaintext`), в Web — `POST /api/login`
  с `allow_plaintext: true` после подтверждения на странице.
- Связка ключей системы выключена, поэтому вход хранится в файле в `<FREEHAND_HOME>/copilot-sdk`. При отказе
  ничего не сохраняется; env-токены `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, `GITHUB_TOKEN` поддерживаются без
  сохранённого входа (приоритет — у официального runtime).
- `copilot-status.json` содержит только `authenticated` и `login` для интерфейса. Учётные данные не
  попадают в `auth.json`, журналы и трассы запросов. Смена файла статуса перезапускает процесс runtime.
- `freehand-agents logout copilot` / `POST /api/logout` удаляют активный вход, управляемый runtime; отзыв
  гранта на GitHub делается вручную в **Settings → Applications → Authorized OAuth Apps**.
- Поддерживаются `status`, `login`, `logout`, `models`, `call`:

```bash
freehand-agents login copilot --allow-plaintext [--no-browser] [--default]
freehand-agents models --provider copilot
freehand-agents status
freehand-agents logout copilot
```

## Что происходит на каждом вызове

1. Создаётся пустая сессия SDK с системным промптом Freehand (`mode: replace`) и объявлениями средств
   (`defer: never`, `hasHandler: false`, `overridesBuiltInTool: true`, `availableTools: ["custom:<имя>"]`).
2. Отключаются обнаружение конфигурации/инструкций, хуки репозитория и хоста, память, скиллы, бесконечные
   сессии, кросс-сессионное хранилище и автопродолжения; `maxToolTurns: 1`, потоковые события включены.
3. История Freehand (сообщения user/assistant/tool, вызовы и результаты средств, inline-картинки data URL)
   импортируется через `session.history.importConversation`; инструменты не исполняются внутри SDK.
4. Через `session.sendMessages` с пустым списком сообщений запрашивается один ход модели. Текст, рассуждения,
   использование и вызовы средств возвращаются Freehand; временная сессия прерывается и удаляется.
5. Если организация/устройство задаёт managed settings или политика не разрешена, соединение отклоняется
   (`403`), а не обходится. Текст ошибок сервиса не пересекает мост — только фиксированные объяснения.

Рассуждения (`reasoning_effort`) передаются только моделям, у которых Copilot сообщает
`capabilities.supports.reasoningEffort`. Окно контекста и размер импортированного контекста берутся из
`usage_info`/атрибуции метаданных и применяются ядром к счётчику и сжатию; в `config.json` они не пишутся и
переизмеряются при следующем запуске.

## Ограничения

- Свой `api_base`, шлюзы, альтернативный `auth`, `request_extra` и `max_output_tokens` отклоняются: Copilot
  использует только официальный вход runtime.
- Картинки — только inline `data:` URL; удалённые URL и пути не принимаются.
- Первый запуск требует сеть для загрузки runtime (если он не установлен и не задан `COPILOT_CLI_PATH`).
- Квоты, AI Credits и политики подписки Copilot применяются; локальная оценка стоимости Freehand — не счёт
  Copilot.
