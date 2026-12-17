# Google Cloud / Vertex AI в Freehand.NET

Vertex AI не принимает API-ключ: запросы подписываются access token'ом входа Google Cloud (Application Default
Credentials). Порт не использует Python-библиотеку `google.auth`: ADC читается и обновляется напрямую (HTTP +
подпись JWT), а вход можно выполнить из Freehand через OAuth loopback с PKCE.

## Источники учётных данных (ADC)

Порядок как в оригинале:

1. `GOOGLE_APPLICATION_CREDENTIALS` — файл сервисного аккаунта (`type: service_account`: `client_email`,
   `private_key`, `token_uri`) или авторизованного пользователя (`type: authorized_user`: `client_id`,
   `client_secret`, `refresh_token`, `token_uri`). Если файл назван, но отсутствует,
   `GoogleAuth.Problem()` сообщает об этом.
2. Файл gcloud `application_default_credentials.json`:
   - Windows: `%APPDATA%\gcloud`;
   - Linux/macOS: `$CLOUDSDK_CONFIG` или `~/.config/gcloud`.
3. Сервер метаданных GCE (`GCE_METADATA_HOST`, по умолчанию `metadata.google.internal`):
   `GET /computeMetadata/v1/instance/service-accounts/default/token` с `Metadata-Flavor: Google`.

Типы `external_account` и `impersonated_service_account` пока не поддерживаются и дают понятную ошибку.

Обновление токена:

- `authorized_user` — `grant_type=refresh_token` на `token_uri` (по умолчанию
  `https://oauth2.googleapis.com/token`);
- `service_account` — JWT assertion RS256 (`iss`, `scope=https://www.googleapis.com/auth/cloud-platform`,
  `aud`, `iat`, `exp` на час) и `grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer`;
- метаданные — тот же запрос токена;
- токен кэшируется в памяти до истечения (с запасом 60 с) и обновляется при `401`/`forceRefresh`.
- Отозванный вход (`invalid_grant` и т. п.) даёт `NeedLogin` с советом выполнить
  `gcloud auth application-default login`; недоступность сети — отдельную `AuthError`, её можно повторить.

## Вход из Freehand

`gcloud auth application-default login` остаётся штатным способом (Файл читается как есть). Кроме того,
Freehand умеет войти сам:

- `freehand-agents login vertex [--project ID]` и `login vertex-claude` в интерактивном терминале при
  отсутствии ADC запускают OAuth loopback (`127.0.0.1`, случайный порт, PKCE S256, `access_type=offline`,
  `prompt=consent`) со встроенным публичным клиентом установленного приложения Google Cloud SDK
  (переопределяется `FREEHAND_GOOGLE_CLIENT_ID`/`FREEHAND_GOOGLE_CLIENT_SECRET`, адреса —
  `FREEHAND_GOOGLE_AUTH_ENDPOINT`/`FREEHAND_GOOGLE_TOKEN_ENDPOINT`). Результат пишется в ADC-совместимый
  `authorized_user` файл gcloud (`0600` на Unix) с `token_uri` и `universe_domain`.
- В Web вход доступен кнопкой «Войти через Google» у подключения Vertex (`POST /api/login` с
  `service: "google"`); поток тот же.
- Неинтерактивный `login vertex --project ID` сохраняет настройки провайдера и печатает
  `Not signed in to Google Cloud...` в stderr, если входа нет (как оригинал, код возврата 0).

## Провайдеры и адреса

- **Gemini** (`provider: openai-chat`, `auth: google`) — OpenAI-совместимый Chat Completions:
  `https://aiplatform.googleapis.com/v1/projects/<project>/locations/global/endpoints/openapi`
  (`POST .../chat/completions`), заголовок `Authorization: Bearer <token>`, поток и инструменты как у
  Chat Completions. Модель по умолчанию `google/gemini-4-neon`.
- **Claude** (`provider: anthropic`, `auth: google`) — Messages API переписывается в Vertex-форму:
  `POST https://aiplatform.googleapis.com/v1/projects/<project>/locations/<location>/publishers/anthropic/models/<model>:rawPredict`
  (или `:streamRawPredict`), модель убирается из тела, добавляется `anthropic_version: "vertex-2023-10-16"`,
  `x-api-key`/`anthropic-version` удаляются, ставится `Authorization: Bearer`. Ответ (включая SSE) —
  стандартный Messages API. Модель по умолчанию `claude-opus-5-5`.
- `401` обновляет токен и повторяет запрос один раз.
- Vertex AI не отдаёт список моделей для этих маршрутов: Web/CLI предлагают ввести ID модели вручную
  (`google/gemini-4-neon`, `claude-opus-5-5`).

## Настройки и подключения

- В `config.json`/`appsettings`: `provider: openai-chat|anthropic`, `auth: google`, `api_base` — адрес
  Vertex с подставленным проектом, `model` — ID модели. `api_key_env` не создаётся; ключ API не нужен.
- `login vertex --project my-project` создаёт подключение `Google Vertex AI` (`auth: google`,
  `api_base` с проектом) и делает его провайдером новых сессий; проект берётся из `--project` или
  `GOOGLE_CLOUD_PROJECT`/`CLOUDSDK_CORE_PROJECT`/`GCLOUD_PROJECT` и проверяется шаблоном
  `[a-z][a-z0-9-]{4,28}[a-z0-9]`.
- В Web пресеты `vertex` и `vertex-claude` содержат `places.project`, `address`, `signin`
  (`GoogleAuth.Problem()`); `credential` показывает `source: "sign-in"` и `ready` по наличию ADC.
- В Host `Freehand:Providers:<имя>`: `Type: "OpenAI"` (Chat Completions) или `"Anthropic"` вместе с
  `"Auth": "google"` и `BaseUrl` Vertex; также допустимы прямые типы `GoogleVertex`/`VertexAnthropic`.
