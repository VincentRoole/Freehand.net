using System.Diagnostics;
using System.Text;
using Freehand.Voice.Models;
using Freehand.Voice;

namespace Freehand.Agents.Host;

// 语音输入：Alt+D 听写、ASR 模型下载与 /voice 子命令。
public sealed partial class OpenCodeConsole
{
    /// <summary>将识别出的文本以整洁的空格插入到 <paramref name="prefix"/> 与 <paramref name="suffix"/> 之间。</summary>
    public static (string Text, int Cursor) InsertVoiceText(string prefix, string suffix, string dictated)
    {
        var clean = dictated.Trim();
        if (clean.Length == 0)
        {
            return (prefix + suffix, prefix.Length);
        }

        var needLeadingSpace = prefix.Length > 0 && !char.IsWhiteSpace(prefix[^1]);
        var needTrailingSpace = suffix.Length > 0 && !char.IsWhiteSpace(suffix[0]);
        var sb = new StringBuilder(prefix.Length + clean.Length + suffix.Length + 2);
        sb.Append(prefix);
        if (needLeadingSpace)
        {
            sb.Append(' ');
        }

        sb.Append(clean);
        var cursor = sb.Length;
        if (needTrailingSpace)
        {
            sb.Append(' ');
        }

        sb.Append(suffix);
        return (sb.ToString(), cursor);
    }

    /// <summary>
    /// Alt+D 的一次语音听写：录音期间持续显示预览；Enter 停止并发送，Alt+D 停止并插入文本，
    /// Esc/Ctrl+C 取消。返回是否应立即发送输入行。
    /// </summary>
    private async Task<bool> RunVoiceDictationAsync(InputEditor editor)
    {
        if (this.voice is null)
        {
            this.WriteTranscript($"{Yellow}语音输入不可用（Freehand:Voice:Enabled 已关闭，或系统不支持）。{Reset}");
            return false;
        }

        if (!this.voice.IsCurrentModelAvailable && !await this.EnsureVoiceModelAsync(this.voice.CurrentModel))
        {
            return false;
        }

        var prefix = editor.BeforeCursor;
        var suffix = editor.AfterCursor;
        var latestPreview = string.Empty;
        void OnPreview(string text) => Volatile.Write(ref latestPreview, text);

        this.voice.PreviewChanged += OnPreview;
        try
        {
            this.voice.StartDictation();
        }
        catch (Exception ex)
        {
            this.voice.PreviewChanged -= OnPreview;
            this.activity = "就绪";
            this.WriteTranscript($"{Red}无法启动麦克风录音：{ex.Message}{Reset}");
            return false;
        }

        var clock = Stopwatch.StartNew();
        var stopAndSend = false;
        var cancelled = false;
        try
        {
            while (true)
            {
                this.RefreshDimensions();
                var elapsed = clock.Elapsed;
                this.activity = $"● 录音 {elapsed:mm\\:ss}（Alt+D 停止，Enter 发送，Esc 取消）";
                var preview = Volatile.Read(ref latestPreview);
                var (previewText, previewCursor) = InsertVoiceText(prefix, suffix, preview);
                this.RenderFooter(PreviewLine(previewText, previewCursor));
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Modifiers.HasFlag(ConsoleModifiers.Alt)
                        && !key.Modifiers.HasFlag(ConsoleModifiers.Control)
                        && key.Key == ConsoleKey.D)
                    {
                        break;
                    }

                    if (key.Key == ConsoleKey.Enter)
                    {
                        stopAndSend = true;
                        break;
                    }

                    if (key.Key == ConsoleKey.Escape
                        || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C))
                    {
                        cancelled = true;
                        break;
                    }
                }

                await Task.Delay(50);
            }

            if (cancelled)
            {
                this.activity = "取消录音…";
                this.RenderStatusOnly();
                await this.voice.CancelDictationAsync();
                editor.Load(prefix + suffix);
                editor.MoveTo(prefix.Length);
                return false;
            }

            this.activity = "识别中…";
            this.RenderStatusOnly();
            var finalText = await this.voice.StopDictationAsync();
            var (combined, nextCursor) = InsertVoiceText(prefix, suffix, finalText);
            editor.Load(combined);
            editor.MoveTo(nextCursor);
            return stopAndSend;
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}语音输入错误：{ex.Message}{Reset}");
            editor.Load(prefix + suffix);
            editor.MoveTo(prefix.Length);
            return false;
        }
        finally
        {
            this.voice.PreviewChanged -= OnPreview;
            this.activity = "就绪";
            this.RenderStatusOnly();
        }
    }

    private async Task<bool> EnsureVoiceModelAsync(ModelDescriptor model)
    {
        if (this.voice is null)
        {
            return false;
        }

        this.WriteTranscript($"{Cyan}正在下载 ASR 模型 {model.Id} 到 {this.voice.ModelsRoot}…{Reset} {Dim}（Esc 取消）{Reset}");
        using var cts = new CancellationTokenSource();
        var progress = new Progress<DownloadProgress>(p =>
        {
            var pct = p.TotalBytes > 0 ? Math.Min(100, (int)(p.BytesDownloaded * 100 / p.TotalBytes)) : 0;
            this.activity = $"下载 ASR（{p.FileIndex + 1}/{p.FileCount}）：{pct}%";
        });

        var downloadTask = this.voice.EnsureModelAvailableAsync(progress, cts.Token);
        try
        {
            while (!downloadTask.IsCompleted)
            {
                this.RenderStatusOnly();
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Escape || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C))
                    {
                        cts.Cancel();
                        break;
                    }
                }

                await Task.Delay(100);
            }

            await downloadTask;
            this.WriteTranscript($"{Green}✓ ASR 模型 {model.Id} 已就绪。{Reset}");
            return true;
        }
        catch (OperationCanceledException)
        {
            this.WriteTranscript($"{Yellow}已取消下载 ASR 模型。{Reset}");
            return false;
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}无法下载 ASR 模型：{ex.Message}{Reset}");
            return false;
        }
        finally
        {
            this.activity = "就绪";
            this.RenderStatusOnly();
        }
    }

    private async Task HandleVoiceCommandAsync(string arg)
    {
        if (this.voice is null)
        {
            this.WriteTranscript($"{Yellow}语音输入已关闭，或此平台不支持。{Reset}");
            return;
        }

        var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sub = parts.Length > 0 ? parts[0].ToLowerInvariant() : "status";
        var rest = parts.Length > 1 ? parts[1] : string.Empty;

        switch (sub)
        {
            case "status":
                var installedLabel = this.voice.IsCurrentModelAvailable ? $"{Green}已安装{Reset}" : $"{Yellow}未下载{Reset}";
                var micName = this.voice.CurrentMic?.FriendlyName ?? "（未找到）";
                this.WriteTranscript($"{Bold}语音输入（Alt+D）：{Reset}");
                this.WriteTranscript($"  模型目录：{this.voice.ModelsRoot}");
                this.WriteTranscript($"  ASR 模型：       {Bold}{this.voice.CurrentModel.Id}{Reset}（{installedLabel}）");
                this.WriteTranscript($"  麦克风：         {micName}");
                this.WriteTranscript($"  {Dim}子命令：/voice devices | /voice mic <编号|名称> | /voice models | /voice model <id>{Reset}");
                return;

            case "devices":
                var devices = this.voice.EnumerateMicrophones();
                if (devices.Count == 0)
                {
                    this.WriteTranscript($"{Yellow}未找到可用的麦克风。{Reset}");
                    return;
                }

                this.WriteTranscript($"{Bold}可用麦克风（{devices.Count}）：{Reset}");
                for (var i = 0; i < devices.Count; i++)
                {
                    var d = devices[i];
                    var marker = this.voice.CurrentMic?.Id == d.Id ? $"{Green}●{Reset}" : " ";
                    this.WriteTranscript($"  {marker} {i + 1}. {d.FriendlyName}");
                }

                return;

            case "mic":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    this.WriteTranscript($"{Yellow}请指定麦克风的编号或名称的一部分：/voice mic <编号|名称>{Reset}");
                    return;
                }

                var selectedMic = this.voice.SelectMicrophone(rest);
                if (selectedMic is null)
                {
                    this.WriteTranscript($"{Yellow}未找到麦克风「{rest}」。列表：/voice devices{Reset}");
                    return;
                }

                this.WriteTranscript($"{Green}✓ 已选择麦克风：{Reset} {selectedMic.FriendlyName}");
                return;

            case "models":
                this.WriteTranscript($"{Bold}ASR 模型（{this.voice.ModelsRoot}）：{Reset}");
                foreach (var m in ModelCatalog.All)
                {
                    var marker = m.Id == this.voice.CurrentModel.Id ? $"{Green}●{Reset}" : " ";
                    var state = this.voice.IsModelInstalled(m) ? $"{Green}[已安装]{Reset}" : $"{Dim}[未下载]{Reset}";
                    this.WriteTranscript($"  {marker} {Cyan}{m.Id}{Reset} — {m.DisplayName} {state}");
                }

                return;

            case "model":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    this.WriteTranscript($"{Yellow}请指定模型 id：/voice model <id>。列表：/voice models{Reset}");
                    return;
                }

                var targetModel = ModelCatalog.TryFind(rest);
                if (targetModel is null)
                {
                    this.WriteTranscript($"{Yellow}未知的 ASR 模型「{rest}」。列表：/voice models{Reset}");
                    return;
                }

                try
                {
                    if (!this.voice.IsModelInstalled(targetModel))
                    {
                        this.WriteTranscript($"{Cyan}正在下载 {targetModel.Id} 到 {this.voice.ModelsRoot}…{Reset}");
                    }

                    this.activity = $"下载 ASR {targetModel.Id}…";
                    this.RenderStatusOnly();
                    var progress = new Progress<DownloadProgress>(p =>
                    {
                        var pct = p.TotalBytes > 0 ? Math.Min(100, (int)(p.BytesDownloaded * 100 / p.TotalBytes)) : 0;
                        this.activity = $"下载 ASR（{p.FileIndex + 1}/{p.FileCount}）：{pct}%";
                        this.RenderStatusOnly();
                    });
                    await this.voice.SwitchModelAsync(targetModel, progress, CancellationToken.None);
                    this.WriteTranscript($"{Green}✓ 当前 ASR 模型：{Reset} {Bold}{targetModel.Id}{Reset}");
                }
                catch (Exception ex)
                {
                    this.journal.Error(ex);
                    this.WriteTranscript($"{Red}无法切换 ASR 模型：{ex.Message}{Reset}");
                }
                finally
                {
                    this.activity = "就绪";
                    this.RenderStatusOnly();
                }

                return;

            default:
                this.WriteTranscript($"{Yellow}未知的 /voice 子命令「{sub}」。可用：status、devices、mic、models、model。{Reset}");
                return;
        }
    }
}
