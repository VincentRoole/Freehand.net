# Google Cloud / Vertex AI in Freehand.NET

[English](google-vertex.md) | [中文](zh/google-vertex.md)

Vertex AI does not accept an API key: requests are signed with a Google Cloud sign-in access token (Application
Default Credentials). The port does not use the Python `google.auth` library: ADC is read and refreshed directly
(HTTP + JWT signing), and sign-in can be performed from Freehand through an OAuth loopback with PKCE.

## Credential sources (ADC)

Order as in the original:

1. `GOOGLE_APPLICATION_CREDENTIALS` — a service account file (`type: service_account`: `client_email`,
   `private_key`, `token_uri`) or an authorized user (`type: authorized_user`: `client_id`, `client_secret`,
   `refresh_token`, `token_uri`). If the file is named but missing, `GoogleAuth.Problem()` reports it.
2. The gcloud file `application_default_credentials.json`:
   - Windows: `%APPDATA%\gcloud`;
   - Linux/macOS: `$CLOUDSDK_CONFIG` or `~/.config/gcloud`.
3. The GCE metadata server (`GCE_METADATA_HOST`, default `metadata.google.internal`):
   `GET /computeMetadata/v1/instance/service-accounts/default/token` with `Metadata-Flavor: Google`.

`external_account` and `impersonated_service_account` are not supported yet and produce a clear error.

Token refresh:

- `authorized_user` — `grant_type=refresh_token` to `token_uri` (default
  `https://oauth2.googleapis.com/token`);
- `service_account` — an RS256 JWT assertion (`iss`, `scope=https://www.googleapis.com/auth/cloud-platform`,
  `aud`, `iat`, `exp` for one hour) and `grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer`;
- metadata — the same token request;
- the token is cached in memory until expiry (with a 60 s margin) and refreshed on `401`/`forceRefresh`.
- A revoked sign-in (`invalid_grant`, etc.) yields `NeedLogin` with advice to run
  `gcloud auth application-default login`; a network failure yields a separate `AuthError` that can be retried.

## Sign-in from Freehand

`gcloud auth application-default login` remains the standard way (the file is read as is). Freehand can also sign
in itself:

- `freehand-agents login vertex [--project ID]` and `login vertex-claude` in an interactive terminal, when ADC is
  absent, start an OAuth loopback (`127.0.0.1`, random port, PKCE S256, `access_type=offline`, `prompt=consent`)
  with the installed Google Cloud SDK application's built-in public client (overridable with
  `FREEHAND_GOOGLE_CLIENT_ID`/`FREEHAND_GOOGLE_CLIENT_SECRET`, endpoints with
  `FREEHAND_GOOGLE_AUTH_ENDPOINT`/`FREEHAND_GOOGLE_TOKEN_ENDPOINT`). The result is written to an ADC-compatible
  gcloud `authorized_user` file (`0600` on Unix) with `token_uri` and `universe_domain`.
- In Web, sign-in is available through the "Sign in with Google" button on a Vertex connection (`POST /api/login`
  with `service: "google"`); the flow is the same.
- Non-interactive `login vertex --project ID` saves provider settings and prints
  `Not signed in to Google Cloud...` to stderr when there is no sign-in (as the original, exit code 0).

## Providers and endpoints

- **Gemini** (`provider: openai-chat`, `auth: google`) — OpenAI-compatible Chat Completions:
  `https://aiplatform.googleapis.com/v1/projects/<project>/locations/global/endpoints/openapi`
  (`POST .../chat/completions`), header `Authorization: Bearer <token>`, streaming and tools as in Chat
  Completions. Default model `google/gemini-4-neon`.
- **Claude** (`provider: anthropic`, `auth: google`) — the Messages API is rewritten to Vertex form:
  `POST https://aiplatform.googleapis.com/v1/projects/<project>/locations/<location>/publishers/anthropic/models/<model>:rawPredict`
  (or `:streamRawPredict`), the model is removed from the body, `anthropic_version: "vertex-2023-10-16"` is added,
  `x-api-key`/`anthropic-version` are removed, and `Authorization: Bearer` is set. The response (including SSE) is
  the standard Messages API. Default model `claude-opus-5-5`.
- `401` refreshes the token and retries the request once.
- Vertex AI does not return a model list for these routes: Web/CLI ask for a model ID manually
  (`google/gemini-4-neon`, `claude-opus-5-5`).

## Settings and connections

- In `config.json`/`appsettings`: `provider: openai-chat|anthropic`, `auth: google`, `api_base` — the Vertex URL
  with the project substituted, `model` — the model ID. `api_key_env` is not created; no API key is needed.
- `login vertex --project my-project` creates a connection named `Google Vertex AI` (`auth: google`, `api_base`
  with the project) and makes it the provider for new sessions; the project comes from `--project` or
  `GOOGLE_CLOUD_PROJECT`/`CLOUDSDK_CORE_PROJECT`/`GCLOUD_PROJECT` and is validated with
  `[a-z][a-z0-9-]{4,28}[a-z0-9]`.
- In Web, the `vertex` and `vertex-claude` presets contain `places.project`, `address`, `signin`
  (`GoogleAuth.Problem()`); `credential` shows `source: "sign-in"` and `ready` based on ADC presence.
- In Host `Freehand:Providers:<name>`: `Type: "OpenAI"` (Chat Completions) or `"Anthropic"` together with
  `"Auth": "google"` and a Vertex `BaseUrl`; the direct types `GoogleVertex`/`VertexAnthropic` are also accepted.

The standalone `freehand` CLI does not wire Google sign-in (`freehand login vertex` reports that it is
unavailable); use `freehand-agents` or the web UI.
