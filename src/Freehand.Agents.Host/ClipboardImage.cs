using System.Diagnostics;

namespace Freehand.Agents.Host;

/// <summary>
/// Картинка из буфера обмена как PNG (порт <c>freehand/inputs.py: clipboard_image</c>): macOS — через <c>osascript</c>
/// (PNG или TIFF с переводом через <c>sips</c>), Linux — <c>wl-paste</c> на Wayland или <c>xclip</c> на X11.
/// На Windows картинка буфера снимается через Windows PowerShell; нет картинки или инструмента — <see langword="null"/>.
/// </summary>
public static class ClipboardImage
{
    /// <summary>Читает картинку из буфера обмена; <see langword="null"/>, если картинки нет или прочитать не удалось.</summary>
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
                        // временный каталог уберёт система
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
                        // файл остался во временном каталоге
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

    /// <summary>Запуск внешней программы с таймаутом; вывод — текст UTF-8, обрезанный по первому NUL не нужен.</summary>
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
                // процесс уже завершился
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
