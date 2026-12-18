# Harbor 基准：Freehand.NET 适配器

[English](README.md) | **中文**

原版 `src/freehand/integrations/harbor.py` 移植到本移植的运行时。Harbor 是 Python 框架（`pip install harbor`，Python 3.12+），因此适配器的主机部分仍是 Python 模块 `integrations/harbor/freehand/integrations/harbor.py`，而任务容器内的 Agent 是自包含的 C# 运行时 `src/Freehand.Harbor`（`freehand-harbor`）。容器内不需要 Python。

## 组成

| 路径 | 说明 |
|---|---|
| `src/Freehand.Harbor/` | 控制台运行时：读取 `$FREEHAND_SESSION/{config.json,task.md}`，运行一个 `Freehand.Core.Agent` 回合，写出 `log/result.md`、`log/harness.log`、`log/outputs/`、`context.json` 与计数器 |
| `integrations/harbor/freehand/integrations/harbor.py` | Harbor 适配器（`FreehandAgent(BaseAgent)`）：上传会话目录到容器，运行 `bash src/run.sh`，轮询 `.state/meta.json`，下载目录到 `logs_dir/harness` |
| `integrations/harbor/publish.sh` | `dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained true -o integrations/harbor/runtime/freehand-harbor` |
| `integrations/harbor/runtime/freehand-harbor/` | `publish.sh` 的结果（不在 git 中；在运行 Harbor 的机器上生成） |

## 运行

```bash
# 1. 为容器构建运行时（linux-x64，自包含：任务镜像中不需要 .NET）。
integrations/harbor/publish.sh

# 2. 运行基准；integrations/harbor 目录让 Python 包获得名称 freehand。
PYTHONPATH=integrations/harbor harbor run -p tasks/<task> \
  -a freehand.integrations.harbor:FreehandAgent -m gpt-6-astra \
  --ak reasoning_effort=high --ak api_base=http://<proxy>/v1
```

`api_base` 包含 API 版本（`.../v1`）。`FREEHAND_HARBOR_RUNTIME` 指向另一份已发布运行时目录；`session_root`（默认 `/freehand`）与其余 `--ak` 键同原版（未知键会给出警告）。

## 与原版流程一致的部分

1. `setup`：Agent 用户取自镜像（`id -un`），会话根目录在 `/freehand`、`$HOME/.freehand/session`、`/tmp/.freehand/session`、`/var/tmp/.freehand/session` 中选择第一个可写的；在容器中创建 `src/`、`log/`、`.state/`。
2. `run`：宿主机写入 `config.json`、`task.md`（含 `<environment>\ncwd: <workdir> ...`）与 `run.sh`，把它们和运行时上传到 `<root>.stage`，以 Agent 用户安装到 `<root>`，以 `FREEHAND_SESSION=<root>` 启动 `bash src/run.sh`，每分钟轮询 `.state/meta.json`，完成后把 `<root>` 下载到 `logs_dir/harness`。
3. 基准设置与原版一致：`stream=false`、`prompt_cache_key=false`、`auth=api_key`、`pricing_per_token = {input: 1e-5, cached_input: 1e-6, output: 5e-5}`（在 `ModelPricing` 中换算为每百万价格：$10 / $1 / $50），模型来自 `-m`。
4. `AgentContext` 获得 `n_input_tokens`、`n_cache_tokens`、`n_output_tokens`、`cost_usd` 以及包含版本、`meta.json` 字段和下载目录路径的 `metadata`。

## 已知差异与限制

- **`prompt_cache_key`**：核心读取会话 `config.json`；`prompt_cache_key: false` 对 OpenAI Responses 与 OpenAI Chat Completions 都会关闭提示缓存键和会话头（`Agent` 传入 `prompt_cache_key = false`，Provider 不发送会话/缓存键）。运行时不再打印相关说明。
- **`stream=false`** 与核心默认一致：除非 `config.json` 设置 `stream: true`，否则不流式。启用后核心支持流式。
- **`max_turns`**：数字值限制回合数；配置为 `null` 表示不限制（`int.MaxValue`）。
- **配置键**：核心直接从 `$FREEHAND_SESSION/config.json` 读取 `provider`、`model`、`api_base`、`api_key_env`、`auth`、`reasoning_effort`、`reasoning_summary`、`send_reasoning`、`request_extra`、`service_tier`、`accounts`、`max_output_tokens`、`context_window`、`max_cost_usd`、`bash_timeout_s`、`tool_output_max_chars`、`compaction`、`pricing_per_token`、`workdir`、`prompt_cache_key`、`stream`、`retry_budget_s`、`request_max_retries`、`stream_max_retries`、`unbounded_connection_retries`、`stream_idle_timeout_ms`、`parallel_tool_calls`、`keep_reasoning_items`、`image_max_bytes`、`status_line`、`shell_environment_policy`、`trace_dir`（运行时不需逐项转发）。`cache_keepalive_s` 与 `cache_keepalive_max` 会被接受但本移植没有保活行为。
- **`meta.json`**：核心把计数器写入 `<session>/meta.json`；`freehand-harbor` 在每个回合（计数器事件）和结束时复制到 `.state/meta.json`，以便适配器读取熟悉路径。
- **不上传 `prompt.md`**：系统提示来自 `Freehand.Core`（内嵌资源）；原版的该文件不放入容器。
- **验证**：`freehand-harbor` 已构建并在本地对 `127.0.0.1` 上的假 OpenAI Chat Completions 端点验证（Shell 调用、`log/result.md`、`.state/meta.json`、按 `pricing_per_token` 计算的费用）。自包含 `linux-x64` 发布、`harbor run` 与任务 Docker 容器**未验证**：移植准备环境没有 .NET Linux runtime 包，也没有 Harbor/Docker。
