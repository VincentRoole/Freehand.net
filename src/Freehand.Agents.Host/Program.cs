using System.ClientModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Freehand.Agents;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

// freehand-agents — Freehand как агент Microsoft Agent Framework: задача -p, активность в stderr, итог в stdout.
// Работает только через API AIAgent (сессия, стриминг, сериализация сессии) — так же агента примет любой потребитель фреймворка.

Console.OutputEncoding = Encoding.UTF8;

const string Help = """
    freehand-agents — Freehand как агент Microsoft Agent Framework (AIAgent).

    Использование:
      freehand-agents -p "задача" [параметры]

    Параметры:
      -p, --prompt <текст>      задача (обязательно); активность — в stderr, итог — в stdout
      -m, --model <id>          модель (или FREEHAND_MODEL / OPENAI_MODEL)
          --base-url <url>      OpenAI-совместимый endpoint, например http://localhost:11434/v1
                                (или FREEHAND_BASE_URL / OPENAI_BASE_URL; по умолчанию api.openai.com)
      -C, --workdir <каталог>   где выполняются команды (по умолчанию текущий)
          --session <файл.json> сериализованная сессия агента: существующий файл — продолжить разговор,
                                после задачи сессия записывается в него (каталоги сессий — ~/.freehand/sessions)
          --timeout <сек>       таймаут команды по умолчанию (120)
          --context-window <n>  окно контекста модели — для строки счётчика
      -h, --help                эта справка

    Ключ API — только из переменной окружения FREEHAND_API_KEY или OPENAI_API_KEY
    (для локального сервера без ключа задайте любое значение).

    Внимание: песочницы нет. Команды модели выполняются с правами текущего пользователя.
    """;

string? prompt = null, model = null, baseUrl = null, workdir = null, sessionFile = null;
int? timeout = null, contextWindow = null;
string? current = null, currentValue = null;
try
{
    for (var i = 0; i < args.Length; i++)
    {
        var name = args[i];
        if (name is "-h" or "--help" or "/?")
        {
            Console.WriteLine(Help);
            return 0;
        }

        if (i + 1 >= args.Length)
        {
            throw new ArgumentException($"после {name} нужно значение");
        }

        var value = args[++i];
        (current, currentValue) = (name, value);
        switch (name)
        {
            case "-p" or "--prompt": prompt = value; break;
            case "-m" or "--model": model = value; break;
            case "--base-url": baseUrl = value; break;
            case "-C" or "--workdir": workdir = value; break;
            case "--session": sessionFile = value; break;
            case "--timeout": timeout = int.Parse(value, CultureInfo.InvariantCulture); break;
            case "--context-window": contextWindow = int.Parse(value, CultureInfo.InvariantCulture); break;
            default: throw new ArgumentException($"неизвестный параметр {name}");
        }
    }

    if (string.IsNullOrWhiteSpace(prompt))
    {
        throw new ArgumentException("не задана задача: -p \"...\"");
    }
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
{
    var message = ex is ArgumentException ? ex.Message : $"неверное значение «{currentValue}» для {current}";
    Console.Error.WriteLine($"freehand-agents: {message}. Справка: freehand-agents --help");
    return 2;
}

model ??= Environment.GetEnvironmentVariable("FREEHAND_MODEL") ?? Environment.GetEnvironmentVariable("OPENAI_MODEL");
baseUrl ??= Environment.GetEnvironmentVariable("FREEHAND_BASE_URL") ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
var key = Environment.GetEnvironmentVariable("FREEHAND_API_KEY") ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
if (string.IsNullOrWhiteSpace(key))
{
    Console.Error.WriteLine(
        "freehand-agents: не задан ключ API. Задайте переменную окружения FREEHAND_API_KEY или OPENAI_API_KEY "
        + "(для локального сервера без ключа — любое значение). Справка: freehand-agents --help");
    return 2;
}

if (string.IsNullOrWhiteSpace(model))
{
    Console.Error.WriteLine("freehand-agents: не задана модель: --model <id> или переменная FREEHAND_MODEL. Справка: freehand-agents --help");
    return 2;
}

Uri? endpoint = null;
if (!string.IsNullOrWhiteSpace(baseUrl) && !Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint))
{
    Console.Error.WriteLine($"freehand-agents: неверный --base-url «{baseUrl}».");
    return 2;
}

var chat = new ChatClient(
    model,
    new ApiKeyCredential(key),
    endpoint is null ? new OpenAIClientOptions() : new OpenAIClientOptions { Endpoint = endpoint });
AIAgent agent = new FreehandAgent(
    chat.AsIChatClient(),
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand", "sessions"),
    directory => new AgentOptions
    {
        SessionDirectory = directory,
        WorkingDirectory = Path.GetFullPath(workdir ?? Environment.CurrentDirectory),
        DefaultTimeoutSeconds = timeout ?? 120,
        ContextWindow = contextWindow,
    });

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // Ctrl+C прерывает задачу (и идущую команду), а сессия успевает записаться.
    e.Cancel = true;
    cts.Cancel();
};

AgentSession session;
try
{
    session = sessionFile is not null && File.Exists(sessionFile)
        ? await agent.DeserializeSessionAsync(JsonDocument.Parse(await File.ReadAllBytesAsync(sessionFile)).RootElement)
        : await agent.CreateSessionAsync();
}
catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"freehand-agents: не удалось прочитать сессию {sessionFile}: {ex.Message}");
    return 2;
}

Console.Error.WriteLine($"freehand-agents: модель {model}, сессия {((FreehandSession)session).Directory}");
var exitCode = 0;
try
{
    await foreach (var update in agent.RunStreamingAsync(prompt, session, cancellationToken: cts.Token))
    {
        foreach (var content in update.Contents)
        {
            var line = content switch
            {
                TextContent text => text.Text,
                FunctionCallContent call => $"$ {Convert.ToString(call.Arguments?["command"], CultureInfo.InvariantCulture)?.ReplaceLineEndings(" ↵ ")}"
                                            + (call.Arguments?["description"] is { } d ? $"   # {d}" : ""),
                FunctionResultContent result when result.Result?.ToString() is { } r => "  " + r[(r.LastIndexOf('\n') + 1)..],
                _ => null,
            };
            if (line is not null)
            {
                Console.Error.WriteLine(line);
            }
        }

        switch (update.RawRepresentation)
        {
            case MeterEvent meter:
                Console.Error.WriteLine(meter.Line);
                break;
            case ContextEditedEvent edited:
                Console.Error.WriteLine($"[контекст изменён: {edited.MessagesBefore} -> {edited.MessagesAfter} сообщений]");
                break;
            case FreehandAgent.FinalReply final:
                Console.WriteLine(final.Text);
                break;
        }
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("freehand-agents: прервано.");
    exitCode = 130;
}
catch (Exception ex)
{
    // Сбой запроса к модели или ввода-вывода — сообщение без трассировки стека.
    Console.Error.WriteLine($"freehand-agents: ошибка: {(ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message)}");
    exitCode = 1;
}

if (sessionFile is not null)
{
    try
    {
        await File.WriteAllTextAsync(sessionFile, (await agent.SerializeSessionAsync(session)).GetRawText());
        Console.Error.WriteLine($"freehand-agents: сессия записана в {sessionFile}");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"freehand-agents: не удалось записать сессию в {sessionFile}: {ex.Message}");
        exitCode = exitCode == 0 ? 1 : exitCode;
    }
}

return exitCode;
