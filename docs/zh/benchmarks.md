# 基准测试（Harbor）

[English](benchmarks.md) | 中文

原版 `src/freehand/integrations/harbor.py` 已移植到本移植的运行时：

- **`src/Freehand.Harbor`**（`freehand-harbor`）——放入任务容器、替代 `src/freehand/runtime/` 的控制台运行时。读取 `$FREEHAND_SESSION/{config.json,task.md}`，按 `provider` 运行一个 `Freehand.Core.Agent` 回合（OpenAI Responses / OpenAI Chat Completions / Anthropic），写出 `log/result.md`、`log/harness.log`、`log/outputs/`、`context.json`，并把计数器写入 `meta.json` 和 `.state/meta.json` 副本（供 Harbor 适配器读取）。
- **`integrations/harbor/`** —— Python 适配器 `freehand.integrations.harbor:FreehandAgent`（Harbor 要求 Python `BaseAgent` 类）、`publish.sh` 与 README。流程与原版一致：`setup` 选择可用的会话根目录和镜像用户；`run` 上传 `config.json`、`task.md`、`run.sh` 与运行时，启动 `bash src/run.sh`，每分钟轮询 `.state/meta.json`，结束后把会话目录下载到 `logs_dir/harness`。
- 基准固定设置与原版一致：`stream=false`、`auth=api_key`、扁平价格 `pricing_per_token = {input: 1e-5, cached_input: 1e-6, output: 5e-5}`（每百万 $10/$1/$50），模型来自 `-m`。核心对 Responses 与 Chat Completions 均支持 `prompt_cache_key=false`：不再发送会话 id 作为提示缓存键或会话头。（此前运行时打印的该已知差异说明已删除。）

```bash
integrations/harbor/publish.sh   # dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained
PYTHONPATH=integrations/harbor harbor run -p tasks/<task> \
  -a freehand.integrations.harbor:FreehandAgent -m gpt-6-astra \
  --ak reasoning_effort=high --ak api_base=http://<proxy>/v1
```

详情、限制与验证结果见 [integrations/harbor/README.md](../../integrations/harbor/README.zh.md)。简而言之：`freehand-harbor` 已在本地对 `127.0.0.1` 上的假 OpenAI Chat Completions 端点验证（Shell 调用、`log/result.md`、`.state/meta.json`、费用）；Docker 中的 `harbor run` 与自包含 `linux-x64` 发布在移植准备环境中未执行（没有 .NET Linux runtime 包，也没有 Harbor/Docker）。
