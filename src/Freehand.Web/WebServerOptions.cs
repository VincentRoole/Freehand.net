using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Web;

/// <summary>Настройки запуска локального веб-сервера Freehand.</summary>
public sealed class WebServerOptions
{
    /// <summary>Рабочий каталог запуска (папка по умолчанию для новых сессий и поиска проекта).</summary>
    public string Cwd { get; init; } = Environment.CurrentDirectory;

    /// <summary>Домашний каталог Freehand; по умолчанию <see cref="Freehand.Core.FreehandPaths.Home"/>.</summary>
    public string? Home { get; init; }

    /// <summary>Порт на 127.0.0.1; 0 — свободный порт, выбранный системой.</summary>
    public int Port { get; init; }

    /// <summary>Каталог статических файлов страницы; по умолчанию ищется wwwroot рядом с программой и проектом.</summary>
    public string? StaticRoot { get; init; }

    /// <summary>Путь к model-icons.json оригинала; по умолчанию переменная FREEHAND_MODEL_ICONS.</summary>
    public string? ModelIconsPath { get; init; }

    /// <summary>Путь к model-metadata.json оригинала; по умолчанию переменная FREEHAND_MODEL_METADATA.</summary>
    public string? ModelMetadataPath { get; init; }

    /// <summary>Версия в ответах API (поле version).</summary>
    public string Version { get; init; } = "0.1.0";

    /// <summary>Идентификатор сборки для /api/ping (в оригинале — хеш файлов пакета).</summary>
    public string Build { get; init; } = "freehand-net";

    /// <summary>Подставная или своя модель для тестов и встраивания: каталог и конфиг сессии → IChatClient.</summary>
    public Func<string, JsonObject, IChatClient>? CreateChatClient { get; init; }

    /// <summary>Закрывает сервер по запросу POST /api/shutdown; <see langword="null"/> — эндпоинт отвечает 404.</summary>
    public Action? OnShutdown { get; init; }

    /// <summary>Период пинга потока событий в секундах; по умолчанию 15, как в оригинале.</summary>
    public double PingSeconds { get; init; } = 15.0;

    /// <summary>Срок жизни билета в секундах; по умолчанию 1800, как в оригинале.</summary>
    public double TicketTtlSeconds { get; init; } = 1800.0;
}
