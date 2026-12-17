using Freehand.Core;
using Microsoft.Extensions.AI;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>
/// Точки интеграции хоста с API ядра: картинки в сообщении пользователя, очередь сообщений во время хода (steer)
/// и пользовательский хук <c>pre_bash</c> через <see cref="AgentOptions.PreBashHook"/>.
/// </summary>
public static class CoreIntegration
{
    /// <summary>
    /// Переводит подготовленные вложения (путь и байты) в картинки для ядра. Не картинка (сигнатура не PNG/JPEG/GIF/WEBP) —
    /// пропускается, как <c>image_part</c> в оригинале.
    /// </summary>
    /// <param name="images">Подготовленные байты картинок и их пути.</param>
    public static IReadOnlyList<AgentImage> ToAgentImages(IReadOnlyList<(string Path, byte[] Data)> images)
    {
        var result = new List<AgentImage>(images.Count);
        foreach (var (path, data) in images)
        {
            var mime = ImageAttachments.Mime(data);
            if (mime is null)
            {
                continue;
            }

            result.Add(AgentImage.FromDataContent(new DataContent(data, mime) { Name = Path.GetFileName(path) }));
        }

        return result;
    }

    /// <summary>
    /// Готовит <see cref="AgentOptions.PreBashHook"/> из пользовательских хуков <c>~/.freehand/config.json</c>
    /// (порт <c>hooks.py: attach</c>): ненулевой код <c>pre_bash</c> запрещает команду до её выполнения, причина
    /// возвращается модели (<c>bash: blocked by hook: …</c>) и пишется в журнал и ленту TUI.
    /// Пользовательские хуки — отдельный механизм, как в оригинале: работают в обоих режимах AGENT-HOOKS,
    /// пока хуки не выключены (<c>--no-hooks</c> / <c>Freehand:Hooks:Enabled=false</c>).
    /// </summary>
    /// <param name="userHooks">Хуки из личного config.json; <see langword="null"/> — их нет.</param>
    /// <param name="session">Имя каталога сессии (поле <c>session</c> события).</param>
    /// <param name="workingDirectory">Рабочий каталог агента.</param>
    /// <param name="enabled">Включены ли хуки (<c>Freehand:Hooks:Enabled</c>/<c>--no-hooks</c>).</param>
    /// <param name="journal">Журнал: строка о запрете идёт в stderr и файл.</param>
    /// <param name="show">Дополнительный показ строки (лента TUI); <see langword="null"/> — только журнал.</param>
    public static Func<string, string?>? PreBashHook(
        UserHooks? userHooks,
        string session,
        string workingDirectory,
        bool enabled,
        Journal journal,
        Action<string>? show = null)
    {
        if (!enabled || userHooks is null || userHooks.IsEmpty)
        {
            return null;
        }

        return userHooks.PreBashHook(session, workingDirectory, reason =>
        {
            var line = HookStubs.Secrets().Replace(journal.Mask($"⚑ hook pre_bash запретил команду: {reason}"), "$1***");
            journal.Write(LogEventLevel.Information, line);
            show?.Invoke(line);
        });
    }
}
