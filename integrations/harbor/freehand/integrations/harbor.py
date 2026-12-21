"""Harbor 适配器：Freehand.NET 的运行时（freehand-harbor）完全在任务容器内运行。

    PYTHONPATH=integrations/harbor harbor run -p tasks/<task> -a freehand.integrations.harbor:FreehandAgent \
        -m gpt-6-astra --ak reasoning_effort=high --ak api_base=http://<proxy>/v1

api_base 包含 API 版本（".../v1"）；带标签的代理路径原样保留，例如 http://<host>:<port>/t/<job>/v1。
宿主机一侧只负责上传会话目录（src/，其中是发布好的 freehand-harbor，以及 config.json、task.md、run.sh），
在容器里启动 src/run.sh，轮询 .state/meta.json 把 token 数和费用报给 Harbor，最后把会话目录下载到代理的
logs_dir。与原版不同，容器里不需要 Python：里面运行的是自包含的 Freehand.Harbor 构建（由 publish.sh 放到旁边）。
"""

from __future__ import annotations

import asyncio
import json
import logging
import os
import shlex
import tempfile
import time
from pathlib import Path
from typing import Any

try:
    from harbor.agents.base import BaseAgent
    from harbor.environments.base import BaseEnvironment
    from harbor.models.agent.context import AgentContext
except ImportError as exc:      # 并非 Freehand.NET 的依赖：仅用于 benchmark 运行（Python 3.12+）
    raise ImportError("the Harbor adapter needs the harbor package, which Freehand does not install: "
                      "`pip install harbor` (Python 3.12 or later) in the environment that runs `harbor run`") from exc

log = logging.getLogger("freehand.harbor")
ADAPTER = Path(__file__).resolve().parents[2]          # integrations/harbor
RUNTIME = Path(os.environ.get("FREEHAND_HARBOR_RUNTIME") or ADAPTER / "runtime" / "freehand-harbor")
VERSION = "0.1.0"
ENV_NOTE = "<environment>\ncwd: {cwd} (the task's container; you are {user})\n</environment>\n\n"

# freehand-harbor 能识别的 config.json 字段；类型定义是 --ak key=value 所必需的。
DEFAULT_CONFIG: dict[str, Any] = {
    "model": "gpt-6-astra",
    "api_base": "https://api.openai.com/v1",
    "provider": "openai-responses",
    "api_key_env": "OPENAI_API_KEY",
    "auth": "api_key",
    "stream": False,
    "prompt_cache_key": False,
    "reasoning_effort": "high",
    "reasoning_summary": None,
    "service_tier": None,
    "progress_updates": False,
    "max_output_tokens": None,
    "parallel_tool_calls": True,
    "keep_reasoning_items": True,
    "compaction": {"enabled": False, "threshold_tokens": None, "reserve_tokens": 16384, "keep_recent_tokens": 20000},
    "workdir": "/app",
    "bash_timeout_s": 120,
    "tool_output_max_chars": 40000,
    "image_max_bytes": 4000000,
    "max_turns": 1000,
    "max_cost_usd": None,
    "pricing_per_token": None,
    "context_window": None,
    "send_reasoning": "auto",
    "request_extra": None,
    "accounts": None,
    "retry_budget_s": None,
    "request_max_retries": 4,
    "stream_max_retries": 5,
    "unbounded_connection_retries": True,
    "stream_idle_timeout_ms": 300000,
}

RUN_SH = """#!/usr/bin/env bash
# 会话目录的 Freehand.NET 运行器（容器模式）：只启动一次，修改 src/ 不会让它重启。
H="${FREEHAND_SESSION:-/freehand}"
cd "$H" || exit 2
mkdir -p log .state
exec ./src/freehand-harbor 2>> log/stderr.log
"""


def _coerce(raw: str, like: Any) -> Any:
    bool_words = ("1", "0", "true", "false", "yes", "no", "on", "off")
    if isinstance(like, bool) or (like == "auto" and raw.lower() in bool_words):
        return raw.lower() in ("1", "true", "yes", "on")
    if like is None or isinstance(like, (int, float)):
        try:
            return int(raw) if "." not in raw else float(raw)
        except ValueError:
            return None if raw.lower() in ("null", "none") else raw
    if isinstance(like, (dict, list)):          # 例如 --ak 'pricing_per_token={"input": 5e-6, ...}'
        return raw if isinstance(raw, (dict, list)) else json.loads(raw)
    return raw


class FreehandAgent(BaseAgent):
    SUPPORTS_ATIF = False

    def __init__(self, logs_dir: Path, model_name: str | None = None, logger: logging.Logger | None = None,
                 mcp_servers=None, skills_dir: str | None = None, *args, extra_env=None, load_trajectory=None,
                 environment_logs_dir=None, **kwargs) -> None:
        super().__init__(logs_dir, model_name, logger, mcp_servers, skills_dir, *args, extra_env=extra_env,
                         load_trajectory=load_trajectory, environment_logs_dir=environment_logs_dir)
        self.overrides: dict[str, Any] = dict(kwargs)
        self.root = str(self.overrides.pop("session_root", "/freehand"))
        self._user = "root"
        self._context: AgentContext | None = None
        self._t0 = 0.0

    @staticmethod
    def name() -> str:
        return "freehand"

    def version(self) -> str | None:
        return VERSION

    # ------------------------------------------------------------------ #
    def _config(self) -> dict[str, Any]:
        cfg = json.loads(json.dumps(DEFAULT_CONFIG))
        # Benchmark 运行保持固定的传输方式：仅一个不含 prompt_cache_key 的 JSON 响应
        #（注：端口核心仍会发送会话缓存键），密钥仅来自环境变量。
        cfg.update(stream=False, prompt_cache_key=False, auth="api_key")
        if self.model_name:
            cfg["model"] = self.model_name.split("/", 1)[-1]
        for key, raw in self.overrides.items():
            if key == "pricing_per_token":
                # 运行时默认是 None，_coerce 无法据此推断出 JSON 对象，这里单独解析。
                prices = json.loads(raw) if isinstance(raw, str) else raw
                if prices is not None and not isinstance(prices, dict):
                    raise ValueError("pricing_per_token must be a JSON object or null")
                cfg[key] = prices
            elif key in cfg and key != "_doc":
                cfg[key] = _coerce(raw if isinstance(raw, (dict, list)) else str(raw), cfg[key])
            else:
                self.logger.warning("freehand: ignoring unknown agent kwarg %s", key)
        return cfg

    # 代理的用户是任务镜像中声明的用户（Dockerfile 中的 USER）；并不总是 root。
    _ROOT_CANDIDATES = ("$HOME/.freehand/session", "/tmp/.freehand/session", "/var/tmp/.freehand/session")

    async def _pick_root(self, environment: BaseEnvironment) -> None:
        cands = [self.root, *(c for c in self._ROOT_CANDIDATES if c != self.root)]
        probe = "; ".join(
            f'r="{c}"; mkdir -p "$r/src" "$r/log" "$r/.state" 2>/dev/null && '
            'touch "$r/.state/.w" 2>/dev/null && { rm -f "$r/.state/.w"; echo "$r"; exit 0; }'
            for c in cands
        )
        r = await environment.exec(f"sh -c {shlex.quote(probe)}")
        picked = (r.stdout or "").strip().splitlines()[-1].strip() if (r.stdout or "").strip() else ""
        if not picked:
            raise RuntimeError("freehand setup failed: no writable harness root among "
                               f"{cands} (agent user {self._user or '?'}): {(r.stderr or '')[-400:]}")
        if picked != self.root:
            log.info("freehand: %s is not writable for this image's agent user, using %s instead", self.root, picked)
        self.root = picked

    async def setup(self, environment: BaseEnvironment) -> None:
        if not RUNTIME.is_dir():
            raise RuntimeError("freehand-harbor runtime is not built: run integrations/harbor/publish.sh "
                               f"(or set FREEHAND_HARBOR_RUNTIME); looked in {RUNTIME}")
        u = await environment.exec("id -un 2>/dev/null || id -u")
        self._user = (u.stdout or "").strip() or "an unknown user"
        await self._pick_root(environment)
        q = shlex.quote(self.root)
        r = await environment.exec(f"mkdir -p {q}/src {q}/log {q}/.state && command -v bash")
        if r.return_code != 0:
            raise RuntimeError("freehand setup failed (bash is missing in the task image): "
                               f"{(r.stderr or '')[-400:]}")
        log.info("freehand %s: runtime %s (container bash present)", VERSION, RUNTIME.name)

    async def run(self, instruction: str, environment: BaseEnvironment, context: AgentContext) -> None:
        self._context = context
        self._t0 = time.time()
        cfg = self._config()
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            (tmp / "config.json").write_text(json.dumps(cfg, indent=1) + "\n", encoding="utf-8")
            workdir = str(cfg.get("workdir") or "/app")
            (tmp / "task.md").write_text(ENV_NOTE.format(cwd=workdir, user=self._user) + instruction.strip() + "\n",
                                         encoding="utf-8")
            (tmp / "run.sh").write_text(RUN_SH, encoding="utf-8")
            # `docker cp` 会保留主机的权限模式；临时文件的 0600 权限对非 root 的代理不可读。
            for f in ("config.json", "task.md", "run.sh"):
                (tmp / f).chmod(0o644)
            # Harbor 通过 `docker cp` 加载文件，该方式会保留 uid/gid 和宿主机权限。当任务
            # 不以 root 运行时（Dockerfile 中的 USER），文件需要以代理用户身份放置。
            # 根目录的同级目录：`docker cp` 会以 root 创建它，下载的目录树不会包含它。
            stage = f"{self.root}.stage"
            await environment.exec(f"rm -rf {shlex.quote(stage)} && mkdir -p {shlex.quote(stage)}/src")
            await environment.upload_dir(RUNTIME, f"{stage}/src")
            await environment.upload_file(tmp / "run.sh", f"{stage}/src/run.sh")
            await environment.upload_file(tmp / "config.json", f"{stage}/config.json")
            await environment.upload_file(tmp / "task.md", f"{stage}/task.md")
        q = shlex.quote(self.root)
        st = shlex.quote(f"{self.root}.stage")
        install = (
            f"set -ex; cd {q}; mkdir -p src log .state; "
            f"cp -r {st}/src/. src/; cp {st}/config.json {st}/task.md .; "
            f"rm -rf {st} 2>/dev/null || true; "
            "chmod +x src/run.sh src/freehand-harbor 2>/dev/null || true; chmod -R u+rwX ."
        )
        r = await environment.exec(f"sh -c {shlex.quote(install)} 2>&1")
        if r.return_code != 0:
            raise RuntimeError(f"freehand: could not install the harness into {self.root} "
                               f"(agent user {self._user}, exit {r.return_code}): "
                               f"{((r.stdout or '') + (r.stderr or ''))[-900:]}")
        log.info("freehand: model=%s effort=%s api=%s", cfg["model"], cfg["reasoning_effort"], cfg["api_base"])

        poller = asyncio.create_task(self._poll_meta(environment))
        try:
            r = await environment.exec(f"bash {self.root}/src/run.sh", cwd=self.root, env={"FREEHAND_SESSION": self.root})
            log.info("freehand: run.sh exited %s", r.return_code)
        finally:
            poller.cancel()
            try:
                await poller
            except (asyncio.CancelledError, Exception):  # noqa: BLE001
                pass
            try:
                await self._refresh(environment)
                await environment.download_dir(self.root, self.logs_dir / "harness")
            except Exception:  # noqa: BLE001
                log.warning("freehand: could not download the harness dir", exc_info=True)

    # ------------------------------------------------------------------ #
    async def _poll_meta(self, environment: BaseEnvironment) -> None:
        while True:
            await asyncio.sleep(60)
            try:
                await self._refresh(environment)
            except Exception:  # noqa: BLE001
                log.debug("freehand: meta poll failed", exc_info=True)

    async def _refresh(self, environment: BaseEnvironment) -> None:
        r = await environment.exec(f"cat {self.root}/.state/meta.json 2>/dev/null")
        if r.return_code != 0 or not (r.stdout or "").strip():
            return
        meta = json.loads(r.stdout)
        ctx = self._context
        if ctx is None:
            return
        ctx.n_input_tokens = int(meta.get("input_tokens") or 0)
        ctx.n_cache_tokens = int(meta.get("cached_tokens") or 0)
        ctx.n_output_tokens = int(meta.get("output_tokens") or 0)
        # 未定价的调用会让运行时的累计费用停留在零或部分和上：把它们报成未知，而不是零。
        if not meta.get("cost_known", True):
            meta["cost_usd"] = None
        ctx.cost_usd = meta.get("cost_usd")
        meta.pop("t0", None)
        ctx.metadata = {"harness": "freehand", "version": VERSION, **meta,
                        "run_elapsed_s": round(time.time() - self._t0, 1), "logs": str(self.logs_dir / "harness")}
