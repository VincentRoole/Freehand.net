using Freehand.Core;
using Microsoft.Extensions.AI;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>
/// 宿主与核心 API 的集成点：用户消息中的图片、回合进行中的消息队列（steer）
/// 以及通过 <see cref="AgentOptions.PreBashHook"/> 实现的用户自定义钩子 <c>pre_bash</c>。
/// </summary>
public static class CoreIntegration
{
    /// <summary>
    /// 将准备好的附件（路径和字节）转换为供内核使用的图片。非图片（签名不是 PNG/JPEG/GIF/WEBP）——
    /// 会被跳过，如同原始代码中的 <c>image_part</c>。
    /// </summary>
    /// <param name="images">准备好的图片字节及其路径。</param>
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
    /// 从用户钩子 <c>~/.freehand/config.json</c> 构建 <see cref="AgentOptions.PreBashHook"/>
    /// （移植自 <c>hooks.py: attach</c>）：<c>pre_bash</c> 返回非零代码时会在命令执行前禁止该命令，原因
    /// 会返回给模型（<c>bash: blocked by hook: …</c>），并写入日志和 TUI 信息流。
    /// 用户钩子是独立机制，与原版一致：在 AGENT-HOCKS 两种模式下都可用，
    /// 直到钩子被关闭（<c>--no-hooks</c> / <c>Freehand:Hooks:Enabled=false</c>）。
    /// </summary>
    /// <param name="userHooks">来自个人 config.json 的钩子；<see langword="null"/> 表示没有。</param>
    /// <param name="session">会话目录名（事件的 <c>session</c> 字段）。</param>
    /// <param name="workingDirectory">代理的工作目录。</param>
    /// <param name="enabled">钩子是否启用（<c>Freehand:Hooks:Enabled</c>/<c>--no-hooks</c>）。</param>
    /// <param name="journal">日志：禁止信息会写入 stderr 和文件。</param>
    /// <param name="show">额外的行显示（TUI 信息流）；<see langword="null"/> 表示仅写日志。</param>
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
