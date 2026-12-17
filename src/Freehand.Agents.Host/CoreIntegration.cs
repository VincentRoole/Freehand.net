namespace Freehand.Agents.Host;

/// <summary>
/// Точки интеграции хоста с новыми API ядра: картинки в сообщении пользователя и очередь сообщений во время хода
/// (steer). В master ядра (<c>Agent.RunTurnAsync(string, CancellationToken)</c>) их ещё нет; вызовы подготовлены здесь,
/// чтобы подключение свелось к замене тела методов.
/// </summary>
public static class CoreIntegration
{
    /// <summary>Пояснение для ленты, пока ядро не принимает картинки.</summary>
    public const string ImagesPendingMessage =
        "Передача картинок модели пока недоступна: ядру Freehand.NET нужен API Submit(text, images) "
        + "(CoreIntegration.PrepareTurn). Файлы сохранены в images/ сессии.";

    /// <summary>Пояснение для ленты, пока ядро не умеет принимать steer во время хода.</summary>
    public const string SteeringPendingMessage =
        "Сообщение во время хода встанет в очередь после его конца: ядру нужен API QueueMessage/steer.";

    /// <summary>
    /// Готовит текст хода с вложениями. TODO(Freehand.Core): когда <c>Agent</c> получит <c>RunTurnAsync(task, images, ct)</c>
    /// (или <c>submit(text, images)</c>), вернуть рядом с текстом <c>DataContent</c> по каждому файлу и передать их агенту
    /// в <c>OpenCodeConsole.ExecuteTaskAsync</c> (там отмечено место вызова).
    /// </summary>
    /// <param name="task">Текст сообщения.</param>
    /// <param name="images">Подготовленные байты картинок и их пути.</param>
    /// <param name="pending">Есть ли картинки, которые ждут передачи.</param>
    public static string PrepareTurn(string task, IReadOnlyList<(string Path, byte[] Data)> images, out bool pending)
    {
        pending = images.Count > 0;
        // Картинки уже прочитаны и проверены бюджетом (Inputs.FindImages/ImageAttachments); ядро master их не принимает.
        return task;
    }

    /// <summary>Ставит сообщение в очередь идущего хода (будущий steer): пустое не ставится.</summary>
    /// <param name="queue">Очередь хода.</param>
    /// <param name="message">Текст человека.</param>
    public static bool QueueSteer(Queue<string> queue, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        queue.Enqueue(message);
        return true;
    }
}
