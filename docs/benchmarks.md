# Benchmark-прогоны (Harbor)

Оригинальный `src/freehand/integrations/harbor.py` перенесён на рантайм порта:

- **`src/Freehand.Harbor`** (`freehand-harbor`) — консольный рантайм, который кладётся в контейнер задачи вместо
  `src/freehand/runtime/`. Читает `$FREEHAND_SESSION/{config.json,task.md}`, поднимает один ход
  `Freehand.Core.Agent` (OpenAI Responses / OpenAI Chat Completions / Anthropic по `provider`), пишет
  `log/result.md`, `log/harness.log`, `log/outputs/`, `context.json` и счётчики в `meta.json` + копию
  `.state/meta.json` (её читает адаптер Harbor).
- **`integrations/harbor/`** — питоновский шим `freehand.integrations.harbor:FreehandAgent` (Harbor требует
  Python-класс `BaseAgent`), `publish.sh` и README. Поток тот же, что в оригинале: `setup` выбирает доступный
  корень сессии и пользователя образа, `run` загружает `config.json`, `task.md`, `run.sh` и рантайм, запускает
  `bash src/run.sh`, раз в минуту опрашивает `.state/meta.json`, после чего скачивает каталог сессии в
  `logs_dir/harness`.
- Фиксированные настройки benchmark совпадают: `stream=false`, `auth=api_key`, плоские цены
  `pricing_per_token = {input: 1e-5, cached_input: 1e-6, output: 5e-5}` ($10/$1/$50 за миллион), модель из `-m`.
  Исключение: `prompt_cache_key=false` ядро порта не отключает — оно всегда подставляет идентификатор сессии
  (`Agent.cs`), о чём `freehand-harbor` пишет в `log/harness.log`.

```bash
integrations/harbor/publish.sh   # dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained
PYTHONPATH=integrations/harbor harbor run -p tasks/<task> \
  -a freehand.integrations.harbor:FreehandAgent -m gpt-6-astra \
  --ak reasoning_effort=high --ak api_base=http://<proxy>/v1
```

Подробности, ограничения и результаты проверки — в [integrations/harbor/README.md](../integrations/harbor/README.md).
Коротко: `freehand-harbor` проверен локально против подставного OpenAI Chat Completions на `127.0.0.1`
(вызов оболочки, `log/result.md`, `.state/meta.json`, стоимость); `harbor run` в Docker и самодостаточная
публикация `linux-x64` в окружении подготовки порта не выполнялись (нет linux-runtime-пакетов .NET и Harbor/Docker).
