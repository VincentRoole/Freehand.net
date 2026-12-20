using System.Text;

namespace Freehand.Cli;

/// <summary>从终端读取密钥：交互式控制台逐键读取且不回显（退格可改），否则从输入流读一行。</summary>
public static class SecretPrompt
{
    /// <param name="input">输入流。</param>
    /// <param name="output">提示的写入位置。</param>
    /// <param name="interactive">是否为交互式运行（允许逐键读取）。</param>
    /// <param name="prompt">提示文字。</param>
    public static string Read(TextReader input, TextWriter output, bool interactive, string prompt)
    {
        if (interactive && ReferenceEquals(input, Console.In))
        {
            output.Write(prompt);
            var password = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    break;
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (password.Length > 0)
                    {
                        password.Length--;
                    }

                    continue;
                }

                if (key.KeyChar >= ' ')
                {
                    password.Append(key.KeyChar);
                }
            }

            output.WriteLine();
            return password.ToString().Trim();
        }

        return input.ReadLine()?.Trim() ?? string.Empty;
    }
}
