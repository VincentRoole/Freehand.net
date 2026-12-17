"""Адаптер Harbor: рантайм Freehand.NET (freehand-harbor) целиком работает внутри контейнера задачи.

    PYTHONPATH=integrations/harbor harbor run -p tasks/<task> -a freehand.integrations.harbor:FreehandAgent \
        -m gpt-6-astra --ak reasoning_effort=high --ak api_base=http://<proxy>/v1

api_base включает версию API (".../v1"); путь прокси с тегом сохраняется, например http://<host>:<port>/t/<job>/v1.
Хост-сторона только загружает каталог сессии (src/ с опубликованным freehand-harbor, config.json, task.md,
run.sh), запускает src/run.sh в контейнере, опрашивает .state/meta.json ради токенов и стоимости для Harbor и потом
скачивает каталог сессии в logs_dir агента. В отличие от оригинала, в контейнере не нужен Python: там исполняется
самодостаточная сборка Freehand.Harbor (её кладёт рядом publish.sh).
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
except ImportError as exc:      # не зависимость Freehand.NET: нужен только для benchmark-прогонов (Python 3.12+)
    raise ImportError("the Harbor adapter needs the harbor package, which Freehand does not install: "
                      "`pip install harbor` (Python 3.12 or later) in the environment that runs `harbor run`") from exc

log = logging.getLogger("freehand.harbor")
ADAPTER = Path(__file__).resolve().parents[2]          # integrations/harbor
RUNTIME = Path(os.environ.get("FREEHAND_HARBOR_RUNTIME") or ADAPTER / "runtime" / "freehand-harbor")
VERSION = "0.1.0"
ENV_NOTE = "<environment>\ncwd: {cwd} (the task's container; you are {user})\n</environment>\n\n"

# Поля config.json, которые понимает freehand-harbor; типы нужны для --ak key=value.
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
# Freehand.NET runner для каталога сессии (режим контейнера): стартует один раз, правки src/ не перезапускают его.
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
    if isinstance(like, (dict, list)):          # например, --ak 'pricing_per_token={"input": 5e-6, ...}'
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
        # Benchmark-прогоны держат фиксированный транспорт и цены: один JSON-ответ без prompt_cache_key
        # (оговорка: ядро порта всё равно шлёт ключ кэша сессии), ключ только из окружения, плоские цены —
        # чтобы стоимость в строке счётчика совпадала с записями benchmark.
        cfg.update(stream=False, prompt_cache_key=False, auth="api_key")
        cfg.update(pricing_per_token={"input": 1e-5, "cached_input": 1e-6, "output": 5e-5})
        if self.model_name:
            cfg["model"] = self.model_name.split("/", 1)[-1]
        for key, raw in self.overrides.items():
            if key in cfg and key != "_doc":
                cfg[key] = _coerce(raw if isinstance(raw, (dict, list)) else str(raw), cfg[key])
            else:
                self.logger.warning("freehand: ignoring unknown agent kwarg %s", key)
        return cfg

    # Пользователь агента — тот, что объявлен в образе задачи (USER в Dockerfile); это не всегда root.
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
            # `docker cp` сохраняет режим хоста; 0600 временного файла был бы нечитаем агенту не из root.
            for f in ("config.json", "task.md", "run.sh"):
                (tmp / f).chmod(0o644)
            # Harbor загружает файлы через `docker cp`, который сохраняет uid/gid и режим хоста. При задаче,
            # работающей не от root (USER в Dockerfile), файлы нужно положить от имени пользователя агента.
            # Соседний с корнем каталог: `docker cp` создаёт его от root, и скачиваемое дерево его не включает.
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
        ctx.cost_usd = float(meta.get("cost_usd") or 0.0)
        ctx.metadata = {"harness": "freehand", "version": VERSION, **{k: v for k, v in meta.items() if k not in ("t0",)},
                        "run_elapsed_s": round(time.time() - self._t0, 1), "logs": str(self.logs_dir / "harness")}
