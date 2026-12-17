using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>Файлы из ответа модели и предпросмотр: допустимые корни, виды файлов, действия (аналог server.py).</summary>
public sealed partial class WebServer
{
    /// <summary>Типы, которые можно показать встроенно.</summary>
    public static readonly HashSet<string> PreviewFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".tif", ".tiff", ".bmp", ".heic",
    };

    /// <summary>Типы, которые открываются системным приложением.</summary>
    public static readonly HashSet<string> OpenFiles = new(PreviewFiles, StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".tsv", ".json", ".log", ".rtf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".svg",
    };

    /// <summary>Типы, которые можно открыть в редакторе кода.</summary>
    public static readonly HashSet<string> EditorFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".jsonl", ".log", ".csv", ".tsv", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".xml", ".svg", ".css", ".scss", ".less", ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".py", ".pyi", ".rb", ".go",
        ".rs", ".java", ".c", ".h", ".cpp", ".hpp", ".cs", ".swift", ".kt", ".sh", ".bash", ".zsh", ".sql", ".r", ".vue",
        ".svelte", ".html", ".htm",
    };

    /// <summary>Типы HTML-страниц.</summary>
    public static readonly HashSet<string> HtmlFiles = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm" };

    private static readonly Regex SchemePattern = new("^[a-zA-Z][a-zA-Z0-9+.-]*:", RegexOptions.Compiled);

    private static readonly Regex WindowsDrivePattern = new("^[a-zA-Z]:[/\\\\]", RegexOptions.Compiled);

    private static readonly Regex WindowsFileUrl = new("^/[a-zA-Z]:/", RegexOptions.Compiled);

    /// <summary>Путь из ссылки в ответе модели: только рабочий каталог, его рабочие деревья, сессия и temp.</summary>
    public string LinkedFile(SessionController controller, string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Any(ch => ch < 32))
        {
            throw new WebException(400, "That is not a local file path.");
        }

        if (raw.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || !url.IsFile
                || (url.Host.Length > 0 && !string.Equals(url.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                || !url.AbsolutePath.StartsWith('/'))
            {
                throw new WebException(400, "That is not a local file path.");
            }

            raw = Uri.UnescapeDataString(url.AbsolutePath);
            if (OperatingSystem.IsWindows() && WindowsFileUrl.IsMatch(raw))
            {
                raw = raw[1..];
            }
        }
        else if (SchemePattern.IsMatch(raw) && !(OperatingSystem.IsWindows() && WindowsDrivePattern.IsMatch(raw)))
        {
            throw new WebException(400, "That is not a local file path.");
        }

        try
        {
            raw = Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException)
        {
            throw new WebException(400, "That is not a local file path.");
        }

        if (raw.StartsWith("//", StringComparison.Ordinal) || raw.StartsWith('\\') || raw.Any(ch => ch < 32))
        {
            throw new WebException(400, "That is not a local file path.");
        }

        var workdirRaw = WebJson.GetString(controller.Config, "workdir");
        var workdir = Path.GetFullPath(ExpandHome(workdirRaw.Length > 0 ? workdirRaw : controller.Cwd));
        var roots = new List<string>
        {
            workdir, Path.GetFullPath(controller.Dir), Path.GetFullPath(Path.GetTempPath()),
        };
        if (!OperatingSystem.IsWindows())
        {
            roots.Add(Path.GetFullPath("/tmp"));
        }

        try
        {
            var expanded = ExpandHome(raw);
            var path = Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(workdir, expanded));
            var allowed = roots.Any(r => string.Equals(path, r, StringComparison.OrdinalIgnoreCase)
                                         || path.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                          || GitTools.InRelatedWorktree(workdir, path);
            if (!allowed)
            {
                throw new WebException(404, "This file is outside the session's working directory, its Git worktrees, "
                                           + "and the session or temporary directories.");
            }

            if (!File.Exists(path))
            {
                throw new WebException(404, "This file no longer exists, or is not a regular file.");
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new WebException(404, "This file could not be found or read.");
        }
    }

    private static string ExpandHome(string raw) =>
        raw == "~" || raw.StartsWith("~/") || raw.StartsWith("~\\")
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.TrimStart('~', '/', '\\'))
            : raw;

    /// <summary>Сведения о файле для интерфейса (аналог linked_file_info).</summary>
    public static JsonObject LinkedFileInfo(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var name = Path.GetFileName(path);
        var canOpen = OpenFiles.Contains(ext);
        return WebJson.Obj(
            ("path", path), ("name", name), ("can_open", canOpen), ("can_browse", HtmlFiles.Contains(ext)),
            ("can_edit", EditorFiles.Contains(ext) || name is "Makefile" or "Dockerfile"),
            ("can_preview", canOpen && OperatingSystem.IsMacOS() && PreviewFiles.Contains(ext)),
            ("reveal_label", OperatingSystem.IsMacOS() ? "Show in Finder" : "Show in folder"));
    }

    /// <summary>Предпросмотр файла: pdf, картинка, csv, html или текст (аналог file_preview).</summary>
    public static JsonObject FilePreview(string path)
    {
        var info = LinkedFileInfo(path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        JsonObject WithInfo(params (string Key, object? Value)[] extra)
        {
            var result = (JsonObject)info.DeepClone();
            foreach (var (key, value) in extra)
            {
                result[key] = WebJson.Node(value);
            }

            return result;
        }

        var image = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";
        if (ext is ".docx" or ".xlsx" or ".pptx" or ".odt" or ".ods" or ".odp" or ".zip")
        {
            throw new WebException(415, "This document type has no inline preview. "
                                        + "Download it or open it with an app instead.", "error", ("file", info));
        }

        var size = new FileInfo(path).Length;
        if (ext == ".pdf")
        {
            if (size > 30_000_000)
            {
                throw new WebException(413, "PDF preview is limited to 30 MB. Use Download or Open in app.", "error", ("file", info));
            }

            var head = new byte[5];
            using (var stream = File.OpenRead(path))
            {
                stream.ReadExactly(head, 0, 5);
            }

            if (!Encoding.ASCII.GetString(head).StartsWith("%PDF-", StringComparison.Ordinal))
            {
                throw new WebException(415, "This file does not look like a PDF.", "error", ("file", info));
            }

            return WithInfo(("kind", "pdf"), ("size", size));
        }

        var limit = image ? SessionStore.ImageOutputMax : 2_000_000;
        try
        {
            if (size > limit)
            {
                throw new WebException(413, $"This file is too large to preview (limit {limit / 1_000_000} MB). "
                                            + "Download it or open it with an app instead.", "error", ("file", info));
            }

            if (image)
            {
                return WithInfo(("kind", "image"), ("size", size));
            }

            byte[] data;
            using (var stream = File.OpenRead(path))
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > limit)
                    {
                        throw new WebException(413, "This file grew beyond the preview limit. Download it instead.",
                            "error", ("file", info));
                    }
                }

                data = buffer.ToArray();
            }

            string text;
            try
            {
                var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
                var offset = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
                text = strict.GetString(data, offset, data.Length - offset);
            }
            catch (DecoderFallbackException)
            {
                throw new WebException(415, "This is a binary file or not UTF-8 text. "
                                            + "Download it or open it with an app instead.", "error", ("file", info));
            }

            if (text.Any(c => c < 32 && c is not ('\n' or '\r' or '\t' or '\f')))
            {
                throw new WebException(415, "This is a binary file or not UTF-8 text. "
                                            + "Download it or open it with an app instead.", "error", ("file", info));
            }

            if (ext is ".csv" or ".tsv")
            {
                var (rows, cut) = ParseDelimited(text, ext == ".tsv" ? '\t' : ',');
                return WithInfo(("kind", "csv"), ("size", data.Length), ("rows", rows), ("cut", cut));
            }

            return WithInfo(("kind", HtmlFiles.Contains(ext) ? "html" : "text"), ("size", data.Length), ("text", text));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WebException(404, "This file could not be found or read.");
        }
    }

    /// <summary>Разбор CSV/TSV: до 1001 строки, по 100 столбцов (аналог file_preview).</summary>
    public static (List<string[]> Rows, bool Cut) ParseDelimited(string text, char delimiter)
    {
        var rows = new List<string[]>();
        var current = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var cut = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                quoted = true;
            }
            else if (ch == delimiter)
            {
                current.Add(field.ToString());
                field.Clear();
            }
            else if (ch == '\n' || ch == '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                current.Add(field.ToString());
                field.Clear();
                rows.Add(current.Take(100).ToArray());
                current = [];
                if (rows.Count > 1000)
                {
                    cut = true;
                    break;
                }
            }
            else
            {
                field.Append(ch);
            }
        }

        if (!cut && (field.Length > 0 || current.Count > 0))
        {
            current.Add(field.ToString());
            rows.Add(current.Take(100).ToArray());
            if (rows.Count > 1000)
            {
                cut = true;
            }
        }

        if (rows.Count > 1000)
        {
            rows = rows.Take(1000).ToList();
        }

        return (rows, cut);
    }

    /// <summary>Открывает, показывает или запускает файл системной программой (аналог linked_file_action).</summary>
    public static void LinkedFileAction(string path, string action, string browserUrl, string editor)
    {
        var info = LinkedFileInfo(path);
        if (action is not ("open" or "reveal" or "preview" or "browser" or "editor"))
        {
            throw new WebException(400, "Unknown file action.");
        }

        if (action == "open" && !WebJson.IsTrue(info, "can_open"))
        {
            throw new WebException(415, "This type of file is not opened automatically. Use Show in folder or Download instead.");
        }

        if (action == "preview" && !WebJson.IsTrue(info, "can_preview"))
        {
            throw new WebException(415, "Preview is available for PDFs and images on macOS.");
        }

        if (action == "browser" && (!WebJson.IsTrue(info, "can_browse") || browserUrl.Length == 0))
        {
            throw new WebException(415, "Open in browser is available for HTML pages.");
        }

        if (action == "editor" && (!WebJson.IsTrue(info, "can_edit") || editor is not ("code" or "cursor" or "windsurf" or "zed")))
        {
            throw new WebException(415, "Choose a supported editor and a text or code file.");
        }

        var target = action == "browser" ? browserUrl : path;
        List<string> args;
        if (action == "editor")
        {
            var apps = new Dictionary<string, string>
            {
                ["code"] = "Visual Studio Code", ["cursor"] = "Cursor", ["windsurf"] = "Windsurf", ["zed"] = "Zed",
            };
            args = OperatingSystem.IsMacOS()
                ? ["/usr/bin/open", "-a", apps[editor], path]
                : [editor, path];
        }
        else if (OperatingSystem.IsMacOS())
        {
            args = ["/usr/bin/open"];
            if (action == "reveal")
            {
                args.Add("-R");
            }
            else if (action == "preview")
            {
                args.Add("-a");
                args.Add("Preview");
            }

            args.Add(target);
        }
        else if (OperatingSystem.IsWindows())
        {
            args = ["explorer.exe", "/select,", path];
        }
        else
        {
            args = ["xdg-open", action == "reveal" ? Path.GetDirectoryName(path) ?? path : target];
        }

        try
        {
            if (OperatingSystem.IsWindows() && action is "open" or "browser")
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return;
            }

            var workingDirectory = Directory.Exists(Path.GetDirectoryName(path)) ? Path.GetDirectoryName(path)! : Path.GetTempPath();
            var (code, _, _) = GitTools.Exec(workingDirectory, args, 10, stripGitEnv: false);
            if (code != 0)
            {
                throw new WebException(409, "The system could not open this file. Check that a suitable application is installed.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or WorkbenchException)
        {
            throw new WebException(409, "The system could not open this file. Use Download or Copy path instead.");
        }
    }
}
