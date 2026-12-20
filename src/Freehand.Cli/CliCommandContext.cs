using Freehand.Core;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace Freehand.Cli;

/// <summary>子命令 <c>freehand</c> 的环境：主目录、目录、流和环境（用于测试时无终端）。</summary>
public sealed class CliCommandContext
{
    /// <summary>Freehand 的主目录。</summary>
    public string Home { get; init; } = FreehandPaths.Home();

    /// <summary>工作目录。</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>输出。</summary>
    public TextWriter Out { get; init; } = Console.Out;

    /// <summary>错误。</summary>
    public TextWriter Error { get; init; } = Console.Error;

    /// <summary>输入。</summary>
    public TextReader In { get; init; } = Console.In;

    /// <summary>环境变量。</summary>
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>是否存在终端。</summary>
    public bool Interactive { get; init; }

    /// <summary>取消。</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>用于 <c>check</c> 的模型客户端；<see langword="null"/> — 真正的 OpenAI 兼容客户端。</summary>
    public Func<ModelSelection, IChatClient>? ClientFactory { get; init; }
}
