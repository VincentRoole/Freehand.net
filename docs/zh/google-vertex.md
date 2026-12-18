# Freehand.NET 中的 Google Cloud / Vertex AI

[English](google-vertex.md) | 中文

Vertex AI 不接受 API 密钥：请求使用 Google Cloud 登录的访问令牌（Application Default Credentials）签名。本移植不使用 Python 的 `google.auth` 库：ADC 直接读取并刷新（HTTP + JWT 签名），并且可以在 Freehand 中通过带 PKCE 的 OAuth loopback 完成登录。

## 凭据来源（ADC）

顺序与原版一致：

1. `GOOGLE_APPLICATION_CREDENTIALS` —— 服务账号文件（`type: service_account`：`client_email`、`private_key`、`token_uri`）或授权用户（`type: authorized_user`：`client_id`、`client_secret`、`refresh_token`、`token_uri`）。若指定了文件但不存在，`GoogleAuth.Problem()` 会报告。
2. gcloud 文件 `application_default_credentials.json`：
   - Windows：`%APPDATA%\gcloud`；
   - Linux/macOS：`$CLOUDSDK_CONFIG` 或 `~/.config/gcloud`。
3. GCE 元数据服务器（`GCE_METADATA_HOST`，默认 `metadata.google.internal`）：`GET /computeMetadata/v1/instance/service-accounts/default/token`，带 `Metadata-Flavor: Google`。

暂不支持 `external_account` 与 `impersonated_service_account`，会给出明确错误。

令牌刷新：

- `authorized_user` —— 向 `token_uri`（默认 `https://oauth2.googleapis.com/token`）发送 `grant_type=refresh_token`；
- `service_account` —— RS256 JWT 断言（`iss`、`scope=https://www.googleapis.com/auth/cloud-platform`、`aud`、`iat`、`exp` 一小时）和 `grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer`；
- 元数据 —— 相同的令牌请求；
- 令牌在过期前（留 60 秒余量）缓存在内存中，遇 `401`/`forceRefresh` 刷新；
- 登录被撤销（`invalid_grant` 等）返回 `NeedLogin` 并建议运行 `gcloud auth application-default login`；网络故障是独立的 `AuthError`，可重试。

## 从 Freehand 登录

`gcloud auth application-default login` 仍是标准方式（文件按原样读取）。Freehand 也可以自己登录：

- `freehand-agents login vertex [--project ID]` 和 `login vertex-claude` 在交互式终端中没有 ADC 时启动 OAuth loopback（`127.0.0.1`、随机端口、PKCE S256、`access_type=offline`、`prompt=consent`），使用已安装 Google Cloud SDK 应用的内置公共客户端（可用 `FREEHAND_GOOGLE_CLIENT_ID`/`FREEHAND_GOOGLE_CLIENT_SECRET` 覆盖，端点用 `FREEHAND_GOOGLE_AUTH_ENDPOINT`/`FREEHAND_GOOGLE_TOKEN_ENDPOINT`）。结果写成 ADC 兼容的 gcloud `authorized_user` 文件（Unix 为 `0600`），带 `token_uri` 与 `universe_domain`。
- Web 中可通过 Vertex 连接上的“使用 Google 登录”按钮（`POST /api/login`，`service: "google"`）登录，流程相同。
- 非交互式 `login vertex --project ID` 会保存 Provider 设置；没有登录时向 stderr 打印 `Not signed in to Google Cloud...`（与原版一致，退出码 0）。

## Provider 与端点

- **Gemini**（`provider: openai-chat`，`auth: google`）—— OpenAI 兼容 Chat Completions：`https://aiplatform.googleapis.com/v1/projects/<project>/locations/global/endpoints/openapi`（`POST .../chat/completions`），请求头 `Authorization: Bearer <token>`，流式与工具调用同 Chat Completions。默认模型 `google/gemini-4-neon`。
- **Claude**（`provider: anthropic`，`auth: google`）—— Messages API 被改写为 Vertex 形式：`POST https://aiplatform.googleapis.com/v1/projects/<project>/locations/<location>/publishers/anthropic/models/<model>:rawPredict`（或 `:streamRawPredict`），从请求体移除模型，加入 `anthropic_version: "vertex-2023-10-16"`，移除 `x-api-key`/`anthropic-version`，设置 `Authorization: Bearer`。响应（含 SSE）为标准 Messages API。默认模型 `claude-opus-5-5`。
- `401` 会刷新令牌并重试一次。
- Vertex AI 不会为这些路由返回模型列表：Web/CLI 要求手动输入模型 ID（`google/gemini-4-neon`、`claude-opus-5-5`）。

## 设置与连接

- `config.json`/appsettings 中：`provider: openai-chat|anthropic`、`auth: google`、`api_base` 为填入项目的 Vertex 地址、`model` 为模型 ID。不创建 `api_key_env`，不需要 API 密钥。
- `login vertex --project my-project` 创建名为 `Google Vertex AI` 的连接（`auth: google`、含项目的 `api_base`）并设为新会话的 Provider；项目来自 `--project` 或 `GOOGLE_CLOUD_PROJECT`/`CLOUDSDK_CORE_PROJECT`/`GCLOUD_PROJECT`，并按 `[a-z][a-z0-9-]{4,28}[a-z0-9]` 校验。
- Web 中 `vertex` 与 `vertex-claude` 预设包含 `places.project`、`address`、`signin`（`GoogleAuth.Problem()`）；`credential` 显示 `source: "sign-in"`，按 ADC 是否存在显示 `ready`。
- Host 的 `Freehand:Providers:<name>`：`Type: "OpenAI"`（Chat Completions）或 `"Anthropic"` 配合 `"Auth": "google"` 与 Vertex `BaseUrl`；也接受直接类型 `GoogleVertex`/`VertexAnthropic`。

独立 `freehand` CLI 未接入 Google 登录（`freehand login vertex` 提示不可用）；请使用 `freehand-agents` 或 Web UI。
