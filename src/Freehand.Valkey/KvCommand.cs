using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Freehand.Valkey;

/// <summary>
/// <c>kv</c> 子命令：模型在 Valkey 中的自有键空间。这是从 shell 独立启动的程序：
/// 键位于 <see cref="ValkeyKeys.Kv"/> 之下，与记忆和技能不重叠。
/// </summary>
public static class KvCommand
{
    /// <summary>键名的最大长度。</summary>
    public const int MaxKeyLength = 200;

    private static readonly Regex KeyName = new(@"^[A-Za-z0-9][A-Za-z0-9._:/-]*\z", RegexOptions.CultureInvariant);

    /// <summary>子命令的帮助；<c>{0}</c> 为程序启动命令。</summary>
    public const string HelpTemplate = """
        Valkey 键值存储：笔记、中间数据——任何值得在会话与机器之间保留的内容。
        运行：{0} kv <命令> ...

          kv get <键>                    键的值（键不存在时退出码为 1）
          kv set <键> [值]               写入；不带值或值为「-」时从 stdin 读取
            [--ttl 90s|30m|12h|7d]       键的存活时间（不带则永久）
          kv del <键>                    删除（键不存在时退出码为 1）
          kv list [前缀]                 分页列出键
            [--limit N] [--cursor C]     页大小（最多 1000）与续页游标

          --scope project|global         项目空间（默认）或所有项目共享的空间

        键：最多 200 个字符——拉丁字母、数字与 . _ : / -，首字符须为字母或数字。
        值：最多 {1} 字节的 UTF-8 文本。
        """;

    /// <summary>键名中的错误；如果名称合适则为 <see langword="null"/>。</summary>
    public static string? ValidateKey(string key) =>
        key.Length is 0 or > MaxKeyLength || !KeyName.IsMatch(key)
            ? $"键「{key}」不合法：最多 {MaxKeyLength} 个字符，只能用拉丁字母、数字与 . _ : / -，首字符须为字母或数字。"
            : null;

    /// <summary>
    /// 执行子命令；<paramref name="args"/> 为 <c>kv</c> 之后的参数。参数、键和值的大小
    /// 在连接之前校验：<paramref name="connect"/> 仅在命令正确时才被调用
    /// （<see langword="null"/> 表示服务器不可用，消息已输出）。退出码：0 — 成功，1 — 键不存在
    /// 或值过大，2 — 参数错误，3 — 服务器不可用。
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
                    await error.WriteLineAsync($"参数 {arg} 后面要跟一个值。帮助：{selfCommand} kv --help");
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
                        await error.WriteLineAsync($"参数 {arg} 的值「{value}」无效。帮助：{selfCommand} kv --help");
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
            && (key is null ? $"需要指定键。帮助：{selfCommand} kv --help" : ValidateKey(key)) is { } problem)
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
                    await error.WriteLineAsync($"值的大小 {bytes} 字节超过了上限 {maxValueBytes} 字节（Freehand:Valkey:KvMaxValueBytes）。");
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
                await error.WriteLineAsync($"未知命令。帮助：{selfCommand} kv --help");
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
                    await error.WriteLineAsync($"键「{key}」不存在。");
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
                    await error.WriteLineAsync($"键「{key}」不存在。");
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
                    await output.WriteLineAsync($"（还有更多：{selfCommand} kv list {filter} --cursor {page.Cursor}）".Replace("  ", " "));
                }

                return 0;
        }
    }
}
