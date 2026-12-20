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
            this.WriteTranscript($"{Yellow}Голосовой ввод недоступен (отключён в Freehand:Voice:Enabled или неподдерживаемая ОС).{Reset}");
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
            this.activity = "Готов";
            this.WriteTranscript($"{Red}Не удалось запустить запись с микрофона: {ex.Message}{Reset}");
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
                this.activity = $"● Запись {elapsed:mm\\:ss} (Alt+D стоп, Enter отправка, Esc отмена)";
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
                this.activity = "Отмена записи…";
                this.RenderStatusOnly();
                await this.voice.CancelDictationAsync();
                editor.Load(prefix + suffix);
                editor.MoveTo(prefix.Length);
                return false;
            }

            this.activity = "Распознавание…";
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
            this.WriteTranscript($"{Red}Ошибка голосового ввода: {ex.Message}{Reset}");
            editor.Load(prefix + suffix);
            editor.MoveTo(prefix.Length);
            return false;
        }
        finally
        {
            this.voice.PreviewChanged -= OnPreview;
            this.activity = "Готов";
            this.RenderStatusOnly();
        }
    }

    private async Task<bool> EnsureVoiceModelAsync(ModelDescriptor model)
    {
        if (this.voice is null)
        {
            return false;
        }

        this.WriteTranscript($"{Cyan}Скачивание ASR-модели {model.Id} в {this.voice.ModelsRoot}…{Reset} {Dim}(Esc — отмена){Reset}");
        using var cts = new CancellationTokenSource();
        var progress = new Progress<DownloadProgress>(p =>
        {
            var pct = p.TotalBytes > 0 ? Math.Min(100, (int)(p.BytesDownloaded * 100 / p.TotalBytes)) : 0;
            this.activity = $"Загрузка ASR ({p.FileIndex + 1}/{p.FileCount}): {pct}%";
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
            this.WriteTranscript($"{Green}✓ ASR-модель {model.Id} готова.{Reset}");
            return true;
        }
        catch (OperationCanceledException)
        {
            this.WriteTranscript($"{Yellow}Загрузка ASR-модели отменена.{Reset}");
            return false;
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}Не удалось скачать ASR-модель: {ex.Message}{Reset}");
            return false;
        }
        finally
        {
            this.activity = "Готов";
            this.RenderStatusOnly();
        }
    }

    private async Task HandleVoiceCommandAsync(string arg)
    {
        if (this.voice is null)
        {
            this.WriteTranscript($"{Yellow}Голосовой ввод отключён или не поддерживается на этой платформе.{Reset}");
            return;
        }

        var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sub = parts.Length > 0 ? parts[0].ToLowerInvariant() : "status";
        var rest = parts.Length > 1 ? parts[1] : string.Empty;

        switch (sub)
        {
            case "status":
                var installedLabel = this.voice.IsCurrentModelAvailable ? $"{Green}установлена{Reset}" : $"{Yellow}не скачана{Reset}";
                var micName = this.voice.CurrentMic?.FriendlyName ?? "(не найден)";
                this.WriteTranscript($"{Bold}Голосовой ввод (Alt+D):{Reset}");
                this.WriteTranscript($"  Каталог моделей: {this.voice.ModelsRoot}");
                this.WriteTranscript($"  ASR-модель:      {Bold}{this.voice.CurrentModel.Id}{Reset} ({installedLabel})");
                this.WriteTranscript($"  Микрофон:        {micName}");
                this.WriteTranscript($"  {Dim}Подкоманды: /voice devices | /voice mic <номер|имя> | /voice models | /voice model <id>{Reset}");
                return;

            case "devices":
                var devices = this.voice.EnumerateMicrophones();
                if (devices.Count == 0)
                {
                    this.WriteTranscript($"{Yellow}Активные микрофоны не найдены.{Reset}");
                    return;
                }

                this.WriteTranscript($"{Bold}Доступные микрофоны ({devices.Count}):{Reset}");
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
                    this.WriteTranscript($"{Yellow}Укажите номер или часть имени микрофона: /voice mic <номер|имя>{Reset}");
                    return;
                }

                var selectedMic = this.voice.SelectMicrophone(rest);
                if (selectedMic is null)
                {
                    this.WriteTranscript($"{Yellow}Микрофон «{rest}» не найден. Список: /voice devices{Reset}");
                    return;
                }

                this.WriteTranscript($"{Green}✓ Выбран микрофон:{Reset} {selectedMic.FriendlyName}");
                return;

            case "models":
                this.WriteTranscript($"{Bold}ASR-модели ({this.voice.ModelsRoot}):{Reset}");
                foreach (var m in ModelCatalog.All)
                {
                    var marker = m.Id == this.voice.CurrentModel.Id ? $"{Green}●{Reset}" : " ";
                    var state = this.voice.IsModelInstalled(m) ? $"{Green}[установлена]{Reset}" : $"{Dim}[не скачана]{Reset}";
                    this.WriteTranscript($"  {marker} {Cyan}{m.Id}{Reset} — {m.DisplayName} {state}");
                }

                return;

            case "model":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    this.WriteTranscript($"{Yellow}Укажите id модели: /voice model <id>. Список: /voice models{Reset}");
                    return;
                }

                var targetModel = ModelCatalog.TryFind(rest);
                if (targetModel is null)
                {
                    this.WriteTranscript($"{Yellow}Неизвестная ASR-модель «{rest}». Список: /voice models{Reset}");
                    return;
                }

                try
                {
                    if (!this.voice.IsModelInstalled(targetModel))
                    {
                        this.WriteTranscript($"{Cyan}Скачивание {targetModel.Id} в {this.voice.ModelsRoot}…{Reset}");
                    }

                    this.activity = $"Загрузка ASR {targetModel.Id}…";
                    this.RenderStatusOnly();
                    var progress = new Progress<DownloadProgress>(p =>
                    {
                        var pct = p.TotalBytes > 0 ? Math.Min(100, (int)(p.BytesDownloaded * 100 / p.TotalBytes)) : 0;
                        this.activity = $"Загрузка ASR ({p.FileIndex + 1}/{p.FileCount}): {pct}%";
                        this.RenderStatusOnly();
                    });
                    await this.voice.SwitchModelAsync(targetModel, progress, CancellationToken.None);
                    this.WriteTranscript($"{Green}✓ Активная ASR-модель:{Reset} {Bold}{targetModel.Id}{Reset}");
                }
                catch (Exception ex)
                {
                    this.journal.Error(ex);
                    this.WriteTranscript($"{Red}Не удалось переключить ASR-модель: {ex.Message}{Reset}");
                }
                finally
                {
                    this.activity = "Готов";
                    this.RenderStatusOnly();
                }

                return;

            default:
                this.WriteTranscript($"{Yellow}Неизвестная подкоманда /voice «{sub}». Доступно: status, devices, mic, models, model.{Reset}");
                return;
        }
    }
}
