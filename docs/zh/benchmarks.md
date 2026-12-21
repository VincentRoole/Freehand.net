# 基准测试（Harbor）

[English](benchmarks.md) | 中文

原版 `src/freehand/integrations/harbor.py` 已移植到本移植的运行时：

- **`src/Freehand.Harbor`**（`freehand-harbor`）——放入任务容器、替代 `src/freehand/runtime/` 的控制台运行时。读取 `$FREEHAND_SESSION/{config.json,task.md}`，按 `provider` 运行一个 `Freehand.Core.Agent` 回合（OpenAI Responses / OpenAI Chat Completions / Anthropic），写出 `log/result.md`、`log/harness.log`、`log/outputs/`、`context.json`，并把计数器写入 `meta.json` 和 `.state/meta.json` 副本（供 Harbor 适配器读取）。
- **`integrations/harbor/`** —— Python 适配器 `freehand.integrations.harbor:FreehandAgent`（Harbor 要求 Python `BaseAgent` 类）、`publish.sh` 与 README。流程与原版一致：`setup` 选择可用的会话根目录和镜像用户；`run` 上传 `config.json`、`task.md`、`run.sh` 与运行时，启动 `bash src/run.sh`，每分钟轮询 `.state/meta.json`，结束后把会话目录下载到 `logs_dir/harness`。
- 基准固定设置与原版一致：`stream=false`、`auth=api_key`，模型来自 `-m`。核心对 Responses 与 Chat Completions 均支持 `prompt_cache_key=false`：不再发送会话 id 作为提示缓存键或会话头。（此前运行时打印的该已知差异说明已删除。）

## 费用估算

Harbor 报告的费用与运行时在模型状态行中使用的估算一致。Freehand 把所选模型的价格套到 API 报告的 token 数上，
适用时包含缓存读、缓存写与长文本费率。它使用内置价格表；适配器不会把本地的价格目录复制进容器。

没有可用价格时，若 API 提供了费用则采用它；否则会话费用记为未知（Harbor 里是 `null`），而不是零。

要复现此前的扁平价格（每百万输入 / 缓存输入 / 输出 token $10 / $1 / $50），给 `harbor run` 加上这个选项。
价格单位是**每 token** 美元，覆盖整个运行期间模型的价格；省略 `cache_write` 时缓存写按普通输入计价。

```bash
--ak 'pricing_per_token={"input":0.00001,"cached_input":0.000001,"output":0.00005}'
```

```bash
integrations/harbor/publish.sh   # dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained
PYTHONPATH=integrations/harbor harbor run -p tasks/<task> \
  -a freehand.integrations.harbor:FreehandAgent -m gpt-6-astra \
  --ak reasoning_effort=high --ak api_base=http://<proxy>/v1
```

详情、限制与验证结果见 [integrations/harbor/README.md](../../integrations/harbor/README.zh.md)。简而言之：`freehand-harbor` 已在本地对 `127.0.0.1` 上的假 OpenAI Chat Completions 端点验证（Shell 调用、`log/result.md`、`.state/meta.json`、费用）；Docker 中的 `harbor run` 与自包含 `linux-x64` 发布在移植准备环境中未执行（没有 .NET Linux runtime 包，也没有 Harbor/Docker）。
