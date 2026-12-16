using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Freehand.Valkey;

/// <summary>
/// Подкоманда <c>kv</c>: собственное пространство ключей модели в Valkey. Это отдельный запуск программы из оболочки:
/// ключи лежат под <see cref="ValkeyKeys.Kv"/> и не пересекаются с памятью и скиллами.
/// </summary>
public static class KvCommand
{
    /// <summary>Наибольшая длина имени ключа.</summary>
    public const int MaxKeyLength = 200;

    private static readonly Regex KeyName = new(@"^[A-Za-z0-9][A-Za-z0-9._:/-]*\z", RegexOptions.CultureInvariant);

    /// <summary>Справка подкоманды; <c>{0}</c> — команда запуска программы.</summary>
    public const string HelpTemplate = """
        Хранилище ключей Valkey: заметки, промежуточные данные, всё, что стоит сохранить между сессиями и машинами.
        Запуск: {0} kv <команда> ...

          kv get <ключ>                   значение ключа (нет ключа — код выхода 1)
          kv set <ключ> [значение]        записать; без значения или «-» — значение из stdin
            [--ttl 90s|30m|12h|7d]        срок жизни ключа (без него — бессрочно)
          kv del <ключ>                   удалить (нет ключа — код выхода 1)
          kv list [префикс]               ключи страницами
            [--limit N] [--cursor C]      размер страницы (до 1000) и продолжение списка

          --scope project|global          пространство проекта (по умолчанию) или общее для всех проектов

        Ключ: до 200 символов — латинские буквы, цифры и . _ : / -, первый символ — буква или цифра.
        Значение: текст до {1} байт UTF-8.
        """;

    /// <summary>Ошибка в имени ключа или <see langword="null"/>, если имя подходит.</summary>
    public static string? ValidateKey(string key) =>
        key.Length is 0 or > MaxKeyLength || !KeyName.IsMatch(key)
            ? $"Неподходящий ключ «{key}»: до {MaxKeyLength} символов, латинские буквы, цифры и . _ : / -, первый — буква или цифра."
            : null;

    /// <summary>
    /// Выполняет подкоманду; <paramref name="args"/> — аргументы после <c>kv</c>. Аргументы, ключ и размер значения
    /// проверяются до подключения: <paramref name="connect"/> вызывается только для верной команды
    /// (<see langword="null"/> — сервер недоступен, сообщение уже выведено). Коды выхода: 0 — успех, 1 — ключа нет
    /// или значение велико, 2 — ошибка в аргументах, 3 — сервер недоступен.
    /// </summary>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        Func<Task<KeyValueStore?>> connect,
        ValkeyKeys keys,
        int maxValueBytes,
        string selfCommand,
        TextReader input,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        var positional = new List<string>();
        var project = true;
        TimeSpan? ttl = null;
        string? cursor = null;
        var limit = 100;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h" or "help")
            {
                await output.WriteAsync(string.Format(CultureInfo.InvariantCulture, HelpTemplate, selfCommand, maxValueBytes));
                return 0;
            }

            if (arg is "--scope" or "--ttl" or "--cursor" or "--limit")
            {
                if (i + 1 >= args.Count)
                {
                    await error.WriteLineAsync($"У {arg} нет значения. Справка: {selfCommand} kv --help");
                    return 2;
                }

                var value = args[++i];
                switch (arg)
                {
                    case "--scope" when value is "project" or "global":
                        project = value == "project";
                        break;
                    case "--ttl" when Regex.Match(value, "^([1-9][0-9]{0,8})([smhd])$") is { Success: true } m:
                        var amount = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                        ttl = m.Groups[2].Value switch
                        {
                            "s" => TimeSpan.FromSeconds(amount),
                            "m" => TimeSpan.FromMinutes(amount),
                            "h" => TimeSpan.FromHours(amount),
                            _ => TimeSpan.FromDays(amount),
                        };
                        break;
                    case "--cursor" when value.All(char.IsAsciiDigit) && value.Length is > 0 and <= 20:
                        cursor = value;
                        break;
                    case "--limit" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 1000:
                        limit = n;
                        break;
                    default:
                        await error.WriteLineAsync($"Неподходящее значение {arg} «{value}». Справка: {selfCommand} kv --help");
                        return 2;
                }

                continue;
            }

            positional.Add(arg);
        }

        var verb = positional.Count > 0 ? positional[0] : null;
        var prefix = keys.Kv(project);
        var key = positional.Count > 1 ? positional[1] : null;
        if (verb is "get" or "set" or "del"
            && (key is null ? $"Нужен ключ. Справка: {selfCommand} kv --help" : ValidateKey(key)) is { } problem)
        {
            await error.WriteLineAsync(problem);
            return 2;
        }

        string? text = null;
        var filter = string.Empty;
        switch (verb)
        {
            case "get" or "del" when positional.Count == 2:
                break;
            case "set" when positional.Count is 2 or 3:
                text = positional.Count == 3 && positional[2] != "-" ? positional[2] : await input.ReadToEndAsync(cancellationToken);
                var bytes = Encoding.UTF8.GetByteCount(text);
                if (bytes > maxValueBytes)
                {
                    await error.WriteLineAsync($"Значение {bytes} байт больше предела {maxValueBytes} байт (Freehand:Valkey:KvMaxValueBytes).");
                    return 1;
                }

                break;
            case "list" when positional.Count is 1 or 2:
                filter = positional.Count == 2 ? positional[1] : string.Empty;
                if (filter.Length > 0 && ValidateKey(filter) is { } badFilter)
                {
                    await error.WriteLineAsync(badFilter);
                    return 2;
                }

                break;
            default:
                await error.WriteLineAsync($"Неизвестная команда. Справка: {selfCommand} kv --help");
                return 2;
        }

        if (await connect() is not { } store)
        {
            return 3;
        }

        switch (verb)
        {
            case "get":
                var found = await store.GetAsync(prefix + key, cancellationToken);
                if (found is null)
                {
                    await error.WriteLineAsync($"Ключа «{key}» нет.");
                    return 1;
                }

                await output.WriteAsync(found);
                if (!found.EndsWith('\n'))
                {
                    await output.WriteLineAsync();
                }

                return 0;

            case "set":
                await store.SetAsync(prefix + key, text!, ttl, cancellationToken);
                return 0;

            case "del":
                if (!await store.DeleteAsync(prefix + key, cancellationToken))
                {
                    await error.WriteLineAsync($"Ключа «{key}» нет.");
                    return 1;
                }

                return 0;

            default:
                var page = await store.ListAsync(prefix + filter, cursor, limit, cancellationToken);
                foreach (var name in page.Keys.Order(StringComparer.Ordinal))
                {
                    await output.WriteLineAsync(name[prefix.Length..]);
                }

                if (page.Cursor is not null)
                {
                    await output.WriteLineAsync($"(есть ещё: {selfCommand} kv list {filter} --cursor {page.Cursor})".Replace("  ", " "));
                }

                return 0;
        }
    }
}
