using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAIChatToolCall = global::OpenAI.Chat.ChatToolCall;
using OpenAIResponseCall = global::OpenAI.Responses.FunctionCallResponseItem;

namespace Freehand.OpenAI;

/// <summary>Чтение дополнительных настроек запроса из <see cref="ChatOptions.AdditionalProperties"/>.</summary>
internal static class ProviderOptions
{
    /// <summary>Значение настройки по имени или <see langword="null"/>.</summary>
    public static object? Get(AdditionalPropertiesDictionary? properties, string key) =>
        properties is not null && properties.TryGetValue(key, out var value) ? value : null;

    /// <summary>Строковое представление значения настройки.</summary>
    public static string? AsString(object? value) => value switch
    {
        null => null,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement element => element.ToString(),
        bool flag => flag ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>Строковая настройка по имени.</summary>
    public static string? GetString(AdditionalPropertiesDictionary? properties, string key) =>
        AsString(Get(properties, key));

    /// <summary>Логическая настройка по имени.</summary>
    public static bool? GetBool(AdditionalPropertiesDictionary? properties, string key)
    {
        var value = Get(properties, key);
        return value switch
        {
            bool flag => flag,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            string text => text.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "on" or "yes" => true,
                "false" or "0" or "off" or "no" => false,
                _ => null,
            },
            _ => null,
        };
    }

    /// <summary>Целочисленная настройка по имени.</summary>
    public static int? GetInt(AdditionalPropertiesDictionary? properties, string key)
    {
        var value = Get(properties, key);
        return value switch
        {
            int number => number,
            long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
            double number when number is >= int.MinValue and <= int.MaxValue => (int)number,
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var number) => number,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };
    }

    /// <summary>Отображение «префикс → значение» из словаря или JSON-объекта.</summary>
    public static IReadOnlyDictionary<string, string>? GetStringMap(AdditionalPropertiesDictionary? properties, string key)
    {
        var value = Get(properties, key);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (value)
        {
            case null:
                return null;
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text)
                    {
                        map[property.Name] = text;
                    }
                }

                return map;
            case JsonObject node:
                foreach (var pair in node)
                {
                    if (AsString(pair.Value) is { } text)
                    {
                        map[pair.Key] = text;
                    }
                }

                return map;
            case IDictionary<string, object?> dictionary:
                foreach (var pair in dictionary)
                {
                    if (AsString(pair.Value) is { } text)
                    {
                        map[pair.Key] = text;
                    }
                }

                return map;
            case IDictionary other:
                foreach (DictionaryEntry pair in other)
                {
                    if (pair.Key is not null && AsString(pair.Value) is { } text)
                    {
                        map[Convert.ToString(pair.Key, CultureInfo.InvariantCulture) ?? string.Empty] = text;
                    }
                }

                return map;
            default:
                return null;
        }
    }

    /// <summary>Поля JSON-объекта для дополнительного тела запроса: имя и готовые байты JSON.</summary>
    public static List<(string Name, byte[] Utf8Json)> GetObjectFields(AdditionalPropertiesDictionary? properties, string key)
    {
        var fields = new List<(string Name, byte[] Utf8Json)>();
        var value = Get(properties, key);
        if (value is null)
        {
            return fields;
        }

        JsonElement element;
        try
        {
            if (value is JsonElement existing)
            {
                element = existing;
            }
            else if (value is string text)
            {
                using var document = JsonDocument.Parse(text);
                element = document.RootElement.Clone();
            }
            else
            {
                element = JsonSerializer.SerializeToElement(value, value.GetType(), AIJsonUtilities.DefaultOptions);
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return fields;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return fields;
        }

        foreach (var property in element.EnumerateObject())
        {
            fields.Add((property.Name, Encoding.UTF8.GetBytes(property.Value.GetRawText())));
        }

        return fields;
    }

    /// <summary>Усилие рассуждения из настроек или <see cref="ReasoningOptions"/>; <see langword="null"/> — не задано.</summary>
    public static string? ResolveReasoningEffort(ChatOptions? options)
    {
        var text = options?.AdditionalProperties is { } properties
            ? GetString(properties, "reasoning_effort")
            : null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            return NormalizeEffort(text);
        }

        return options?.Reasoning?.Effort switch
        {
            ReasoningEffort.None => "none",
            ReasoningEffort.Low => "low",
            ReasoningEffort.Medium => "medium",
            ReasoningEffort.High => "high",
            ReasoningEffort.ExtraHigh => "xhigh",
            _ => null,
        };
    }

    /// <summary>Приводит усилие к нижнему регистру; <c>off</c> — синоним <c>none</c>.</summary>
    public static string NormalizeEffort(string effort)
    {
        var value = effort.Trim().ToLowerInvariant();
        return value == "off" ? "none" : value;
    }

    /// <summary>Сообщение — заметка harness (порт <c>append_note</c>): на Responses она уходит developer-сообщением.</summary>
    public static bool IsNote(ChatMessage message) =>
        message.AdditionalProperties is { } properties &&
        properties.TryGetValue("freehand:note", out var value) &&
        value is bool flag && flag;

    /// <summary>Текст сообщения из его текстовых частей.</summary>
    public static string TextOf(ChatMessage message) =>
        string.Concat(message.Contents.OfType<TextContent>().Select(content => content.Text ?? string.Empty));

    /// <summary>Строка результата средства для тела запроса.</summary>
    public static string ResultText(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        JsonElement element => element.GetRawText(),
        IEnumerable<AIContent> contents => string.Concat(
            contents.OfType<TextContent>().Select(content => content.Text ?? string.Empty)),
        _ => JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions),
    };

    /// <summary>JSON аргументов вызова средства; сохранённая строка SDK предпочтительнее словаря.</summary>
    public static string ArgumentsJson(FunctionCallContent call)
    {
        if (call.RawRepresentation is OpenAIChatToolCall chatCall)
        {
            return Encoding.UTF8.GetString(chatCall.FunctionArguments.ToMemory().Span);
        }

        if (call.RawRepresentation is OpenAIResponseCall responseCall)
        {
            return Encoding.UTF8.GetString(responseCall.FunctionArguments.ToMemory().Span);
        }

        return JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);
    }
}

/// <summary>Состояние одного HTTP-вызова провайдера: заголовок сессии и «Retry-After» ответа.</summary>
internal sealed class ProviderCallState
{
    /// <summary>Имя заголовка сессии (<c>session_id</c> или <c>x-session-id</c>).</summary>
    public string? SessionHeaderName { get; init; }

    /// <summary>Значение заголовка сессии.</summary>
    public string? SessionHeaderValue { get; init; }

    /// <summary>Задержка из <c>Retry-After</c> ответа, если сервер её прислал.</summary>
    public TimeSpan? RetryAfter { get; private set; }

    /// <summary>Запоминает заголовки ответа до того, как SDK закроет ответ.</summary>
    public void Capture(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
        {
            this.RetryAfter = delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }
        else if (retry?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            this.RetryAfter = wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        else if (response.Headers.TryGetValues("retry-after-ms", out var values) &&
                 double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) &&
                 ms >= 0)
        {
            this.RetryAfter = TimeSpan.FromMilliseconds(ms);
        }
    }
}

/// <summary>Текущее состояние вызова для обработчика HTTP (асинхронно-локальное).</summary>
internal static class ProviderCallContext
{
    private static readonly AsyncLocal<ProviderCallState?> CurrentState = new();

    /// <summary>Состояние вызова в текущем асинхронном потоке.</summary>
    public static ProviderCallState? Current
    {
        get => CurrentState.Value;
        set => CurrentState.Value = value;
    }
}

/// <summary>Обработчик HTTP: добавляет заголовок сессии и запоминает «Retry-After».</summary>
internal sealed class ProviderHttpHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var state = ProviderCallContext.Current;
        if (state is { SessionHeaderName: { } name, SessionHeaderValue: { } value })
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        state?.Capture(response);
        return response;
    }
}

/// <summary>Транспорт провайдера по умолчанию.</summary>
internal static class ProviderTransport
{
    /// <summary>Обработчик с отключённым прокси для локальных адресов (как у оригинала).</summary>
    public static HttpMessageHandler CreateInnerHandler(Uri? baseUrl)
    {
        var handler = new HttpClientHandler();
        if (baseUrl is { IsLoopback: true })
        {
            handler.UseProxy = false;
        }

        return handler;
    }

    /// <summary>Идентификатор сессии в каноническом виде UUID, если его можно разобрать.</summary>
    public static string HeaderId(string sessionId) =>
        Guid.TryParse(sessionId, out var id) ? id.ToString("D") : sessionId;

    /// <summary>Преобразование имени модели с учётом карты <c>accounts</c> (deployment в оригинале).</summary>
    public static string Deployment(string model, IReadOnlyDictionary<string, string>? accounts)
    {
        if (accounts is not null)
        {
            foreach (var (prefix, account) in accounts)
            {
                if (prefix.Length > 0 && account.Length > 0 && model.StartsWith(prefix, StringComparison.Ordinal) &&
                    model.Length > prefix.Length)
                {
                    return $"{prefix.TrimEnd('-')}/{model[prefix.Length..]}@{account}";
                }
            }
        }

        return model;
    }
}
