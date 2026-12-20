using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

// 工具调用：shell 命令工具与附加工具（MCP、技能）——参数校验、pre_bash/post_bash 钩子、输出截断、完整输出的保存。
public sealed partial class Agent
{
    /// <summary>
    /// 执行附加工具（MCP 或技能）：异常变成交给模型的错误文本；结果文本超出上限时从中间截断。
    /// </summary>
    /// <param name="tool">按名称找到的工具。</param>
    /// <param name="call">模型的调用。</param>
    /// <param name="cancellationToken">取消。</param>
    private async Task<(string Text, TimeSpan Duration, bool IsError)> RunAdditionalToolAsync(
        AIFunction tool, FunctionCallContent call, CancellationToken cancellationToken)
    {
        var callName = call.Name ?? string.Empty;
        var argsSummary = call.Arguments is { Count: > 0 }
            ? JsonSerializer.Serialize(call.Arguments, JsonOptions).ReplaceLineEndings(" ")
            : null;
        if (argsSummary is { Length: > 160 })
        {
            argsSummary = argsSummary[..160] + "…";
        }

        this.Event?.Invoke(new ToolStartedEvent(callName, argsSummary));
        var toolWatch = Stopwatch.StartNew();
        var isError = false;
        string toolText;
        try
        {
            var rawResult = await tool.InvokeAsync(new AIFunctionArguments(call.Arguments), cancellationToken);
            toolText = rawResult switch
            {
                null => string.Empty,
                string s => s,
                JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString() ?? string.Empty,
                JsonElement je => je.GetRawText(),
                _ => JsonSerializer.Serialize(rawResult, JsonOptions),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            isError = true;
            toolText = $"[tool {callName} error] {ex.Message}";
            this.log.Journal("tool_error", new JsonObject
            {
                ["tool"] = callName,
                ["error"] = toolText.Length > 3000 ? toolText[..3000] : toolText,
            });
        }

        toolWatch.Stop();
        return (TruncateMiddle(toolText, this.options.ToolOutputMaxChars, "chars truncated"), toolWatch.Elapsed, isError);
    }

    /// <summary>
    /// 执行 shell 命令工具：校验参数与超时、先问 <c>pre_bash</c> 钩子、运行命令、调用 <c>post_bash</c> 钩子，
    /// 把完整输出保存到 <c>log/outputs</c>。校验失败或工具出错时结果为 <see langword="null"/>，
    /// 模型看到的是说明原因的文本。
    /// </summary>
    /// <param name="call">模型的调用。</param>
    /// <param name="index">本回合内的调用序号（输出文件名）。</param>
    /// <param name="cancellationToken">取消。</param>
    private async Task<(string Command, string Text, ShellResult? Result)> RunShellToolAsync(
        FunctionCallContent call, int index, CancellationToken cancellationToken)
    {
        var args = call.Arguments ?? new Dictionary<string, object?>();
        var command = args.TryGetValue("command", out var c) && c is not null
            ? Convert.ToString(c, CultureInfo.InvariantCulture) ?? string.Empty
            : string.Empty;
        var description = args.TryGetValue("description", out var d) && d is not null
            ? Convert.ToString(d, CultureInfo.InvariantCulture)
            : null;
        var timeout = this.options.DefaultTimeoutSeconds;
        string? error = null;
        if (call.Name != this.Shell.Name)
        {
            error = this.additionalTools.Count == 0
                ? $"unknown tool {call.Name}; the only tool is {this.Shell.Name}"
                : $"unknown tool {call.Name}; available tools: {string.Join(", ", new[] { this.Shell.Name }.Concat(this.additionalTools.Keys))}";
        }
        else if (string.IsNullOrWhiteSpace(command))
        {
            error = $"{this.Shell.Name}: missing argument command; nothing was run";
        }
        else if (args.TryGetValue("timeout_s", out var t) && t is not null)
        {
            if (!double.TryParse(Convert.ToString(t, CultureInfo.InvariantCulture), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var seconds) || seconds < 1 || seconds > 86_400)
            {
                error = $"{this.Shell.Name}: timeout_s must be a number of seconds between 1 and 86400, "
                        + $"got {t}; the command was not run";
            }
            else
            {
                timeout = (int)seconds;
            }
        }

        if (error is null && this.preBashHook is not null)
        {
            try
            {
                var blocked = this.preBashHook(command);
                if (!string.IsNullOrEmpty(blocked))
                {
                    error = $"{this.Shell.Name}: blocked by hook: {blocked}";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = $"{this.Shell.Name}: the tool call failed ({ex.GetType().Name}: {ex.Message})";
            }
        }

        if (error is not null)
        {
            return (command, error, null);
        }

        this.Event?.Invoke(new CommandStartedEvent(command, description, timeout));
        var outputPath = Path.Combine(this.outputsDirectory, $"t{this.turn:000}_c{index}.txt");
        ShellResult result;
        try
        {
            result = await this.Shell.RunAsync(
                command, timeout, this.options.WorkingDirectory,
                this.options.EnvironmentPolicy,
                new Dictionary<string, string> { ["FREEHAND_SESSION"] = this.sessionDirectory },
                this.Sandbox, cancellationToken);
            if (this.postBashHook is not null)
            {
                try
                {
                    this.postBashHook(command, result.ExitCode, result.Duration.TotalSeconds);
                }
                catch (Exception)
                {
                    // 观察性钩子不应导致回合失败
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 工具失败 — 将错误文本交给模型，而不是让回合崩溃。
            var failure = $"{this.Shell.Name}: the tool call failed ({ex.GetType().Name}: {ex.Message})";
            this.log.Journal("tool_error", new JsonObject
            {
                ["tool"] = this.Shell.Name,
                ["error"] = failure,
            });
            return (command, failure, null);
        }

        var fullOutput = result.Output;
        this.log.Journal("tool_result", new JsonObject
        {
            ["tool"] = this.Shell.Name,
            ["exit_code"] = result.ExitCode,
            ["killed"] = result.TimedOut,
            ["duration_s"] = Math.Round(result.Duration.TotalSeconds, 1),
            ["chars"] = fullOutput.Length,
            ["output"] = outputPath,
        });
        try
        {
            Directory.CreateDirectory(this.outputsDirectory);
            await File.WriteAllTextAsync(
                outputPath, $"$ {command}\n{fullOutput}", new UTF8Encoding(false), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 输出文件只是便利功能；写入错误不应取消命令的结果。
        }

        var shown = TruncateMiddle(fullOutput, this.options.ToolOutputMaxChars, $"chars truncated; full output: {outputPath}");
        var status = result.TimedOut
            ? $"[killed after {timeout}s timeout]"
            : $"[exit {result.ExitCode}, {result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s]";
        var text = (string.IsNullOrWhiteSpace(shown) ? string.Empty : shown.TrimEnd('\n', '\r') + "\n") + status;
        return (command, text, result);
    }

    /// <summary>超出上限的文本从中间截断：保留头尾，中间写明省略了多少字符（<paramref name="note"/>）。</summary>
    internal static string TruncateMiddle(string text, int limit, string note)
    {
        if (limit <= 0 || text.Length <= limit)
        {
            return text;
        }

        var head = limit / 2;
        var tail = limit - head;
        return text[..head] + $"\n…[{text.Length - head - tail} {note}]…\n" + text[^tail..];
    }

    /// <summary>shell 工具的参数模式：<c>command</c>、<c>timeout_s</c> 与 <c>description</c>。</summary>
    private static JsonElement ShellToolSchema(bool interactive)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string" },
                ["timeout_s"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "seconds before the command is killed",
                },
                ["description"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "A clear, concise description of what this command does, in active voice and in "
                                      + "the person's language; the person often reads it without seeing the command.",
                },
            },
            ["required"] = interactive ? new JsonArray("command", "description") : new JsonArray("command"),
            ["additionalProperties"] = false,
        };
        if (!interactive)
        {
            schema["properties"]!.AsObject().Remove("description");
        }

        return JsonSerializer.SerializeToElement(schema);
    }

    /// <summary>向模型描述 shell 工具：运行方式、工作目录、超时，以及应后台运行的任务的写法。</summary>
    private static string ShellToolDescription(Shell shell, string workingDirectory, int defaultTimeoutSeconds)
    {
        var how = shell.Name == "bash"
            ? OperatingSystem.IsWindows()
                ? "Run a bash command (Git Bash on Windows; Windows programs are on PATH too)"
                : "Run a bash command"
            : $"Run a PowerShell 7 (pwsh) command on {(OperatingSystem.IsWindows() ? "Windows" : "this machine")}";
        var detach = shell.Name == "bash"
            ? "nohup CMD > LOG 2>&1 &"
            : "Start-Process pwsh -ArgumentList '-NoProfile','-Command','CMD *> LOG' -WindowStyle Hidden";
        return $"{how} in {Path.GetFullPath(workingDirectory)}. Returns combined stdout+stderr and the exit code; "
               + $"the process tree is killed after timeout_s seconds (default {defaultTimeoutSeconds}). "
               + $"For a job that should keep running, start it detached and log to a file: {detach}  then read LOG later.";
    }
}
