using System.Globalization;
using Freehand.Agents;
using Freehand.Core;

namespace Freehand.Agents.Host;

// `!command`：用户自己的 shell 命令，输出进入记录带并（`!!` 除外）随下一条消息交给模型。
public sealed partial class OpenCodeConsole
{
    // `!command`——在 shell 中执行自己的命令；其输出会随下一条消息发送给模型，`!!command`——不发送。
    private async Task RunUserShellAsync(string text)
    {
        var share = !text.StartsWith("!!", StringComparison.Ordinal);
        var command = (share ? text[1..] : text[2..]).Trim();
        if (command.Length == 0)
        {
            return;
        }

        this.activity = $"Команда: {command.Split('\n')[0]}";
        this.RenderStatusOnly();
        this.WriteTranscript($"{Yellow}$ {command.ReplaceLineEndings(" ↵ ")}{Reset}");
        int exitCode;
        string output;
        try
        {
            using var cts = new CancellationTokenSource();
            lock (this.cancelGate)
            {
                this.shellCts = cts;
            }

            (exitCode, output) = await Inputs.RunShellAsync(command, this.workingDirectory, 40_000, cts.Token);
        }
        catch (OperationCanceledException)
        {
            this.WriteTranscript($"{Yellow}[прервано пользователем]{Reset}");
            return;
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}Ошибка: {ex.Message}{Reset}");
            return;
        }
        finally
        {
            lock (this.cancelGate)
            {
                this.shellCts = null;
            }

            if (!this.busy)
            {
                this.activity = "Готов";
            }

            this.RenderStatusOnly();
        }

        foreach (var line in output.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
        {
            this.WriteTranscript(line);
        }

        var color = exitCode == 0 ? Green : Red;
        this.WriteTranscript(string.Create(CultureInfo.InvariantCulture, $"  {color}[exit {exitCode}]{Reset}"));
        if (!share)
        {
            return;
        }

        var shared = $"I ran this command myself:\n$ {command}\n{output.TrimEnd()}\n[exit {exitCode}]";
        if (this.agent is FreehandAgent fa && this.session is FreehandSession fs)
        {
            // 与原版一致：回合中——加入核心队列（下一步），回合间——作为无回合的上下文。
            if (this.busy)
            {
                try
                {
                    if (fa.QueueMessage(fs, shared))
                    {
                        this.WriteTranscript($"{Dim}Модель увидит этот вывод на следующем шаге хода (!! — без передачи).{Reset}");
                        return;
                    }
                }
                catch (InvalidOperationException ex)
                {
                    this.WriteTranscript($"{Yellow}Вывод не передан: {ex.Message}{Reset}");
                    return;
                }
            }
            else
            {
                try
                {
                    fa.AddUserContext(fs, shared);
                    this.WriteTranscript($"{Dim}Модель увидит этот вывод со следующим сообщением (!! — без передачи).{Reset}");
                    return;
                }
                catch (SessionBusyException)
                {
                    this.WriteTranscript(
                        $"{Yellow}Модель работает с этой сессией в другом окне или терминале; вывод не передан.{Reset}");
                    return;
                }
            }
        }

        this.pendingContext = this.pendingContext.Length == 0 ? shared : this.pendingContext + "\n\n" + shared;
        this.WriteTranscript($"{Dim}Модель увидит этот вывод со следующим сообщением (!! — без передачи).{Reset}");
    }
}
