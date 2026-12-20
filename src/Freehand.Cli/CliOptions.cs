using System.Globalization;

namespace Freehand.Cli;

/// <summary>
/// <c>freehand</c> 不带子命令时的选项：<c>-p</c> 任务、模型与地址、工作目录、会话目录、超时与价格、内存与沙箱开关。
/// <see cref="Prompt"/> 为 <see langword="null"/> 表示交互模式。
/// </summary>
public sealed record CliOptions(
    string? Prompt,
    string? Model,
    string? BaseUrl,
    string? Workdir,
    string? Session,
    int? Timeout,
    int? ContextWindow,
    decimal? PriceIn,
    decimal? PriceOut,
    decimal? PriceCached,
    bool NoMemory,
    bool Sandbox)
{
    /// <summary>
    /// 解析命令行。选项与值成对出现；<c>--no-memory</c>、<c>--sandbox</c> 是开关；
    /// 价格必须成对给出。错误文本带程序名，<c>-h</c> 返回 <see cref="ParseResult{T}.Help"/>。
    /// </summary>
    public static ParseResult<CliOptions> Parse(IReadOnlyList<string> args, string program)
    {
        string? prompt = null, model = null, baseUrl = null, workdir = null, session = null;
        int? timeout = null, contextWindow = null;
        decimal? priceIn = null, priceOut = null, priceCached = null;
        var noMemory = false;
        var sandbox = false;
        string Fail(string message) => $"{program}: {message}. Справка: {program} --help";

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            switch (name)
            {
                case "-h" or "--help" or "/?":
                    return ParseResult<CliOptions>.Usage();
                case "--no-memory":
                    noMemory = true;
                    continue;
                case "--sandbox":
                    sandbox = true;
                    continue;
            }

            if (i + 1 >= args.Count)
            {
                return ParseResult<CliOptions>.Fail(Fail($"после {name} нужно значение"));
            }

            var value = args[++i];
            try
            {
                switch (name)
                {
                    case "-p" or "--prompt": prompt = value; break;
                    case "-m" or "--model": model = value; break;
                    case "--base-url": baseUrl = value; break;
                    case "-C" or "--workdir": workdir = value; break;
                    case "--session": session = value; break;
                    case "--timeout": timeout = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--context-window": contextWindow = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--price-in": priceIn = decimal.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--price-out": priceOut = decimal.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--price-cached": priceCached = decimal.Parse(value, CultureInfo.InvariantCulture); break;
                    default:
                        return ParseResult<CliOptions>.Fail(Fail($"неизвестный параметр {name}"));
                }
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                return ParseResult<CliOptions>.Fail(Fail($"неверное значение «{value}» для {name}"));
            }
        }

        if (priceIn is null != priceOut is null)
        {
            return ParseResult<CliOptions>.Fail(Fail("цены задаются парой: --price-in и --price-out"));
        }

        return ParseResult<CliOptions>.Ok(new CliOptions(
            prompt, model, baseUrl, workdir, session, timeout, contextWindow, priceIn, priceOut, priceCached, noMemory, sandbox));
    }
}
