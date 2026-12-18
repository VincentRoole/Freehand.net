using System.Diagnostics;

namespace Freehand.Agents.Host;

/// <summary>
/// 将剪贴板中的图片转换为 PNG（移植自 <c>freehand/inputs.py: clipboard_image</c>）：macOS 通过 <c>osascript</c>
/// （PNG 或 TIFF 并借助 <c>sips</c> 转换），Linux 上 Wayland 使用 <c>wl-paste</c>，X11 使用 <c>xclip</c>。
/// 在 Windows 上通过 Windows PowerShell 获取剪贴板图片；若无图片或缺少工具则返回 <see langword="null"/>。
/// </summary>
public static class ClipboardImage
{
    /// <summary>读取剪贴板中的图片；若无图片或读取失败则返回 <see langword="null"/>。</summary>
    public static byte[]? TryReadPng()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var temp = Directory.CreateTempSubdirectory("freehand-clip-").FullName;
                try
                {
                    foreach (var (kind, name) in new[] { ("PNGf", "clip.png"), ("TIFF", "clip.tiff") })
                    {
                        var path = Path.Combine(temp, name);
                        var script = $"set f to (open for access POSIX file \"{path}\" with write permission)\n"
                                     + $"try\nwrite (the clipboard as «class {kind}») to f\nend try\nclose access f";
                        Run("osascript", ["-e", script], 5000);
                        if (File.Exists(path) && new FileInfo(path).Length > 0)
                        {
                            var result = path;
                            if (kind == "TIFF")
                            {
                                var png = Path.Combine(temp, "clip.png");
                                Run("sips", ["-s", "format", "png", path, "--out", png], 10_000);
                                result = png;
                            }

                            var data = File.ReadAllBytes(result);
                            return data.Length > 0 ? data : null;
                        }
                    }
                }
                finally
                {
                    try
                    {
                        Directory.Delete(temp, recursive: true);
                    }
                    catch (IOException)
                    {
                        // 临时目录会由系统清理
                    }
                }

                return null;
            }

            if (OperatingSystem.IsLinux())
            {
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                {
                    var types = Run("wl-paste", ["--list-types"], 5000).Output;
                    if (types.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("image/png"))
                    {
                        return RunBytes("wl-paste", ["--type", "image/png"], 5000);
                    }
                }

                var targets = Run("xclip", ["-selection", "clipboard", "-t", "TARGETS", "-o"], 5000).Output;
                if (targets.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("image/png"))
                {
                    return RunBytes("xclip", ["-selection", "clipboard", "-t", "image/png", "-o"], 5000);
                }

                return null;
            }

            if (OperatingSystem.IsWindows())
            {
                var file = Path.Combine(Path.GetTempPath(), $"freehand-clip-{Guid.NewGuid():N}.png");
                try
                {
                    var escaped = file.Replace("'", "''", StringComparison.Ordinal);
                    var script = "Add-Type -AssemblyName System.Windows.Forms; Add-Type -AssemblyName System.Drawing; "
                                 + "$img = [System.Windows.Forms.Clipboard]::GetImage(); "
                                 + $"if ($img -ne $null) {{ $img.Save('{escaped}', [System.Drawing.Imaging.ImageFormat]::Png); 'ok' }}";
                    var run = Run("powershell", ["-NoProfile", "-NonInteractive", "-Command", script], 10_000);
                    if (run.Output.Contains("ok", StringComparison.Ordinal) && File.Exists(file))
                    {
                        var data = File.ReadAllBytes(file);
                        return data.Length > 0 ? data : null;
                    }
                }
                finally
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException)
                    {
                        // 文件留在了临时目录中
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }

        return null;
    }

    /// <summary>运行外部程序并设置超时；输出为 UTF-8 文本，按第一个 NUL 截断即可，无需多余处理。</summary>
    internal static (int ExitCode, string Output) Run(string file, IReadOnlyList<string> args, int timeoutMs)
    {
        var result = RunRaw(file, args, timeoutMs, text: true);
        return (result.ExitCode, result.Output is null ? string.Empty : System.Text.Encoding.UTF8.GetString(result.Output));
    }

    private static byte[]? RunBytes(string file, IReadOnlyList<string> args, int timeoutMs)
    {
        var result = RunRaw(file, args, timeoutMs, text: false);
        return result.ExitCode == 0 && result.Output is { Length: > 0 } ? result.Output : null;
    }

    private static (int ExitCode, byte[]? Output) RunRaw(string file, IReadOnlyList<string> args, int timeoutMs, bool text)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info);
        if (process is null)
        {
            return (-1, null);
        }

        process.StandardInput.Close();
        using var buffer = new MemoryStream();
        var reading = Task.Run(() =>
        {
            using var output = process.StandardOutput.BaseStream;
            output.CopyTo(buffer);
        });
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 进程已结束
            }

            return (-1, null);
        }

        reading.Wait(1000);
        lock (buffer)
        {
            return (process.ExitCode, buffer.ToArray());
        }
    }
}
