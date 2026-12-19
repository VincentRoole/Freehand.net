using System.Text;

namespace Freehand.Core;

/// <summary>
/// 系统提示词：读取嵌入的 <c>prompt.md</c>，填入记忆文件段落、shell 工具名、上下文文件路径与工作目录，
/// 再按设置追加补充提示、交互说明与进度提醒。
/// </summary>
public static class AgentPrompt
{
    private const string InteractiveNote =
        "\nThis is an interactive session with a person. A reply without a tool call ends your turn and is shown to them; "
        + "their next message continues the session.\n";

    /// <summary>组装发送给模型的系统提示词（<see cref="Agent.SystemPrompt"/>）。</summary>
    /// <param name="options">生效的设置。</param>
    /// <param name="shell">执行命令的 shell；其名称即工具名。</param>
    /// <param name="contextPath">上下文文件的完整路径。</param>
    /// <param name="progressReminder">是否附加关于进度指示与保持沉默的提醒。</param>
    public static string Build(AgentOptions options, Shell shell, string contextPath, bool progressReminder)
    {
        using var stream = typeof(AgentPrompt).Assembly.GetManifestResourceStream("Freehand.Core.prompt.md")
                         ?? throw new InvalidOperationException("В сборке нет ресурса prompt.md.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // 关于记忆的段落——只包含已启用的层级；若无任何层级，则整个段落省略。
        var global = options.GlobalMemoryPath is { } g ? $"the global one at {Path.GetFullPath(g)} applies in every directory" : null;
        var project = options.ProjectMemoryPath is { } p ? $"the project one at {Path.GetFullPath(p)} applies to this working directory" : null;
        var memory = (global, project) switch
        {
            (null, null) => string.Empty,
            ({ }, { }) => $"Two memory files persist across sessions: {global}; {project}.",
            _ => $"A memory file persists across sessions: {global ?? project}.",
        };
        if (memory.Length > 0)
        {
            memory += " Their contents are included in the first message of each new session, marked as memory and "
                      + "separate from the user's request; a missing file is reported as empty. You can create and edit "
                      + "these files with {tool_name} like any other file: what they contain is what the next session sees. "
                      + "These memory files and the context file are your own files, so changing them is not a change outside the project.\n\n";
        }

        var prompt = reader.ReadToEnd()
            .ReplaceLineEndings("\n")
            .Replace("{memory}\n\n", memory)
            .Replace("{tool_name}", shell.Name)
            .Replace("{transcript_path}", contextPath)
            .Replace("{image_part}", """{"$type": "data", "uri": "data:image/png;base64,..."}""")
            .Replace("{project_path}", Path.GetFullPath(options.WorkingDirectory));
        if (!string.IsNullOrWhiteSpace(options.AdditionalSystemPrompt))
        {
            prompt = prompt.TrimEnd() + "\n\n" + options.AdditionalSystemPrompt.Trim();
        }

        if (options.Interactive)
        {
            prompt += InteractiveNote;
        }

        if (progressReminder)
        {
            prompt += ProgressReminder.Prompt;
        }

        return prompt;
    }
}
