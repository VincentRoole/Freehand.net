using System.Collections.Concurrent;
using System.Globalization;
using Freehand.Agents;
using Serilog.Events;

namespace Freehand.Agents.Host;

// 下一消息预测：成功回合后的后台预测，以及 /suggest。
public sealed partial class OpenCodeConsole
{
    private readonly ConcurrentQueue<string> notices = new();

    // 成功回合后可选的后台预测下一条消息（next_question）。
    private void QueueAutoSuggestion()
    {
        if (!this.runtime.NextQuestion || this.session is not FreehandSession fs || this.agent is not FreehandAgent)
        {
            return;
        }

        var directory = fs.Directory;
        var selection = this.currentSelection;
        _ = Task.Run(async () =>
        {
            try
            {
                var entries = SessionExport.Timeline(directory)
                    .Where(e => e.Kind is "user" or "shared" or "assistant")
                    .Select(e => (Role: e.Kind == "assistant" ? "assistant" : "user", Text: e.Text))
                    .ToList();
                if (entries.Count == 0)
                {
                    return;
                }

                var turn = "messages-" + entries.Count(e => e.Role == "user").ToString(CultureInfo.InvariantCulture);
                var suggestions = new Suggestions(Path.Combine(directory, "suggestions.json"));
                if (suggestions.Saved?.Turn == turn)
                {
                    return;
                }

                using var client = selection.Provider.CreateChatClient(selection.Connection);
                var result = await suggestions.RequestAsync(client, turn, entries);
                if (result.Status == "ready" && result.Text.Length > 0)
                {
                    this.notices.Enqueue($"{this.palette.Ansi("accent")}建议：{Reset} {result.Text}");
                    this.journal.Write(LogEventLevel.Information, $"freehand-agents: 建议（{result.Status}）：{result.Text}");
                }
            }
            catch (Exception ex)
            {
                this.journal.Write(LogEventLevel.Debug, $"freehand-agents: 预测失败：{ex.Message}");
            }
        });
    }

    // 来自后台任务的消息（提示），在终端重新读取输入时输出。
    private bool DrainNotices()
    {
        var any = false;
        while (this.notices.TryDequeue(out var line))
        {
            this.WriteTranscript(line);
            any = true;
        }

        return any;
    }

    private async Task SuggestNextAsync()
    {
        if (this.session is not FreehandSession fs)
        {
            this.WriteTranscript($"{Yellow}只有 Freehand 会话支持预测（--harness 模式下上下文不在磁盘上）。{Reset}");
            return;
        }

        var entries = SessionExport.Timeline(fs.Directory)
            .Where(e => e.Kind is "user" or "shared" or "assistant")
            .Select(e => (Role: e.Kind == "assistant" ? "assistant" : "user", Text: e.Text))
            .ToList();
        if (entries.Count == 0)
        {
            this.WriteTranscript($"{Dim}对话中还没有可供预测的消息。{Reset}");
            return;
        }

        var turn = "messages-" + entries.Count(e => e.Role == "user").ToString(CultureInfo.InvariantCulture);
        var suggestions = new Suggestions(Path.Combine(fs.Directory, "suggestions.json"));
        this.activity = "预测中…";
        this.RenderStatusOnly();
        try
        {
            using var client = this.currentSelection.Provider.CreateChatClient(this.currentSelection.Connection);
            var result = await suggestions.RequestAsync(client, turn, entries);
            switch (result.Status)
            {
                case "ready":
                    this.WriteTranscript($"{Cyan}建议：{Reset} {result.Text}");
                    break;
                case "cancelled":
                    this.WriteTranscript($"{Dim}预测已取消（超时）。{Reset}");
                    break;
                case "failed":
                    this.WriteTranscript($"{Dim}无法预测下一条消息。{Reset}");
                    break;
                default:
                    this.WriteTranscript($"{Dim}没有建议。{Reset}");
                    break;
            }

            this.journal.Write(LogEventLevel.Information, $"freehand-agents: 建议（{result.Status}）：{result.Text}");
        }
        finally
        {
            this.activity = "就绪";
            this.RenderStatusOnly();
        }
    }
}
