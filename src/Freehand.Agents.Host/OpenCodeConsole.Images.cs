using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json;
using Freehand.Agents;

namespace Freehand.Agents.Host;

// 消息中的图片：粘贴的 [Image #n] 与文本中的图片路径，预算与数量限制。
public sealed partial class OpenCodeConsole
{
    private readonly Dictionary<int, (string Label, byte[] Data)> attachedImages = new();

    private int ImageBudget()
    {
        int? configured = null;
        if (this.session is FreehandSession fs)
        {
            try
            {
                var path = Path.Combine(fs.Directory, "config.json");
                if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject config
                    && config["image_max_bytes"] is JsonValue value && value.TryGetValue<int>(out var bytes))
                {
                    configured = bytes;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // 会话配置未读取——使用默认预算
            }
        }

        return ImageAttachments.Budget(configured);
    }

    // 消息中的图片：来自粘贴（Ctrl+V）的 [Image #n]，然后是文本中的图片路径。当 consume=true 时
    // 已使用的 [Image #n] 会从集合中移除；否则集合保留（消息返回输入框）。
    private (List<(string Label, byte[] Data)> Images, List<string> Labels, List<string> Problems) ComposeImages(
        string text, bool consume)
    {
        var budget = this.ImageBudget();
        var images = new List<(string Label, byte[] Data)>();
        var labels = new List<string>();
        var problems = new List<string>();
        var seenNumbers = new HashSet<int>();
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(text, @"\[Image #(\d+)\]"))
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                || !seenNumbers.Add(n) || !this.attachedImages.TryGetValue(n, out var stored))
            {
                continue;
            }

            if (images.Count >= ImageAttachments.ImagesMax)
            {
                problems.Add($"Only {ImageAttachments.ImagesMax} images can be attached per message.");
                break;
            }

            byte[] prepared;
            try
            {
                prepared = ImageAttachments.Prepare(stored.Data, budget);
            }
            catch (ArgumentException ex)
            {
                problems.Add($"{stored.Label} was not attached ({ex.Message})");
                continue;
            }

            images.Add((stored.Label, prepared));
            labels.Add($"[Image #{n}] {stored.Label} · {prepared.Length / 1024} КБ");
            if (consume)
            {
                this.attachedImages.Remove(n);
            }
        }

        var (found, notes) = Inputs.FindImages(
            text, this.workingDirectory, budget, ImageAttachments.ImagesMax - images.Count);
        problems.AddRange(notes);
        foreach (var (path, data) in found)
        {
            images.Add((Path.GetFileName(path), data));
            var shown = Path.GetRelativePath(this.workingDirectory, path);
            labels.Add($"{shown} · {data.Length / 1024} КБ");
        }

        return (images, labels, problems);
    }

    // 来自剪贴板的图片（Ctrl+V）：行中插入 [Image #n]，字节随消息发送给模型。
    private string? PasteClipboardImage()
    {
        var data = ClipboardImage.TryReadPng();
        if (data is null)
        {
            this.WriteTranscript($"{Dim}В буфере обмена нет картинки (Ctrl+V вставляет текст).{Reset}");
            return null;
        }

        byte[] prepared;
        try
        {
            prepared = ImageAttachments.Prepare(data, this.ImageBudget());
        }
        catch (ArgumentException ex)
        {
            this.WriteTranscript($"{Yellow}clipboard не приложен ({ex.Message}){Reset}");
            return null;
        }

        var number = 1;
        while (this.attachedImages.ContainsKey(number))
        {
            number++;
        }

        if (this.attachedImages.Count >= ImageAttachments.ImagesMax)
        {
            this.WriteTranscript($"{Yellow}Only {ImageAttachments.ImagesMax} images can be attached per message.{Reset}");
            return null;
        }

        this.attachedImages[number] = ("clipboard", prepared);
        return $"[Image #{number}] ";
    }
}
