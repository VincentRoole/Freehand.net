namespace Freehand.Agents.Host;

// /help 的文本：命令与快捷键一览。放在单独的文件里，免得它夹在命令处理代码中间。
public sealed partial class OpenCodeConsole
{
    /// <summary><c>/help</c>：命令与快捷键。</summary>
    private void WriteHelp()
    {
        this.WriteTranscript($"{Bold}Команды и горячие клавиши:{Reset}");
        this.WriteTranscript($"  {Cyan}Alt+D{Reset}            — голосовой ввод (старт/стоп диктовки; Enter — отправить, Esc — отмена)");
        this.WriteTranscript($"  {Cyan}/voice [команда]{Reset} — статус голосового ввода, выбор микрофона и ASR-модели");
        this.WriteTranscript($"  {Cyan}Ctrl+P / Ctrl+M{Reset}  — интерактивное переключение AI-модели");
        this.WriteTranscript($"  {Cyan}/model [имя]{Reset}     — выбрать модель из списка или по имени");
        this.WriteTranscript($"  {Cyan}/thinking [уровень]{Reset} — рассуждения модели: on/off/low/medium/high/show/hide");
        this.WriteTranscript($"  {Cyan}/mcp [reload]{Reset}    — статус MCP-серверов и список их инструментов");
        this.WriteTranscript($"  {Cyan}/skills{Reset}          — список доступных скиллов");
        this.WriteTranscript($"  {Cyan}/skill <имя> ...{Reset} — выполнить задачу с активацией скилла (или /<имя>)");
        this.WriteTranscript($"  {Cyan}/context{Reset}         — информация о контексте, сессии и токенах");
        this.WriteTranscript($"  {Cyan}/details [имя|full [имя]|commands [имя]|all|history [с] [по]|db]{Reset} — детализация сессии и история в SQLite (JSON)");
        this.WriteTranscript($"  {Cyan}/undo{Reset}            — вернуть файлы, как было до прошлого сообщения");
        this.WriteTranscript($"  {Cyan}/rewind [номер]{Reset}  — вернуть файлы к состоянию до выбранного хода (/rewind без номера — список снимков)");
        this.WriteTranscript($"  {Cyan}/export [файл]{Reset}   — сохранить сессию в HTML (или Markdown: /export notes.md)");
        this.WriteTranscript($"  {Cyan}/stats [дней]{Reset}    — расход токенов за период; --by-model — по моделям");
        this.WriteTranscript($"  {Cyan}/git{Reset}             — состояние репозитория и следующее действие");
        this.WriteTranscript($"  {Cyan}/commit <сообщение>{Reset} — закоммитить все изменения");
        this.WriteTranscript($"  {Cyan}/push{Reset}            — отправить ветку (цель показывается до подтверждения)");
        this.WriteTranscript($"  {Cyan}/pull{Reset}            — обновить ветку только перемоткой (git pull --ff-only)");
        this.WriteTranscript($"  {Cyan}/branch <имя> [база]{Reset} — создать ветку и перейти в неё");
        this.WriteTranscript($"  {Cyan}/worktree <ветка> [база]{Reset} — отдельный worktree для новой беседы");
        this.WriteTranscript($"  {Cyan}/merge-back{Reset}      — слить ветку worktree в основную ветку репозитория");
        this.WriteTranscript($"  {Cyan}/connections [use|add|set|remove]{Reset} — именованные подключения: список, активация, правка");
        this.WriteTranscript($"  {Cyan}/theme [dark|light|auto]{Reset} — тема терминала (тёмная, светлая, по фону)");
        this.WriteTranscript($"  {Cyan}/models [запрос]{Reset} — модели настроек; с запросом — переключить");
        this.WriteTranscript($"  {Cyan}/status{Reset}, {Cyan}/usage{Reset} — модель, учётные данные, контекст, токены, MCP и навыки");
        this.WriteTranscript($"  {Cyan}/doctor{Reset}          — офлайн-самопроверка окружения и безопасности");
        this.WriteTranscript($"  {Cyan}/gc [дней] [--dry-run]{Reset} — очистка ~/.freehand (корзина, trace, outputs)");
        this.WriteTranscript($"  {Cyan}/limits{Reset}          — остаток тарифного плана (нужен Freehand.Auth)");
        this.WriteTranscript($"  {Cyan}/suggest{Reset}         — предсказать следующее сообщение (по запросу)");
        this.WriteTranscript($"  {Dim}Свои команды: /init, /review и ~/.freehand/commands/*.md; @файл — дополнение пути, !команда — своя команда оболочки{Reset}");
        this.WriteTranscript($"  {Cyan}/clear{Reset}           — начать новую чистую сессию");
        this.WriteTranscript($"  {Cyan}/exit{Reset}            — выйти из программы");
        this.WriteTranscript($"  {Dim}Alt+Enter — новая строка, Tab — дополнить команду, Ctrl+V — картинка из буфера, Enter во время хода — steer на следующем шаге, ↑ на пустом вводе — вернуть из очереди, Esc/Ctrl+C — прервать задачу{Reset}");
    }
}
