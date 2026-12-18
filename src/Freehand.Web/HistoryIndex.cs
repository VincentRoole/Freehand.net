using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>
/// 会话日志的轮次索引（相当于 control.HistoryIndex）：只保留每轮的边界和少量已解析的尾部，而不是（大得多的）命令输出。
/// 日志只追加，回退（rewind）也是追加；已撤回消息的图片仍占原来的位置。较早的页以下一个可见的问题为界，
/// 因此一条排队消息和它的工作总是一起走。
/// </summary>
public sealed class HistoryIndex
{
    /// <summary>一页最多包含的日志行数。</summary>
    public const int MaxLines = 420;

    /// <summary>一页最多包含的字节数。</summary>
    public const int MaxBytes = 512 * 1024;

    /// <summary>一页最多包含的轮次数。</summary>
    public const int MaxTurns = 32;

    /// <summary>预览文本的字符数上限。</summary>
    private const int PreviewChars = 240;

    /// <summary>已解析前缀末尾保留的字节数：下次打开时它们原样还在，就说明是同一个文件又长了。</summary>
    private const int ProofBytes = 1024;

    private readonly object gate = new();

    private readonly List<TurnStart> turns = [];

    private readonly Queue<(long Offset, JsonObject Event)> tail = new();

    private Stamp? stamp;

    private int lines;

    private int images;

    /// <summary>诊断：累计解析过的日志行数，用来确认追加之后只解析了新写的部分。</summary>
    internal int ParsedLines { get; private set; }

    /// <summary>一轮对话在日志中的起点：位置、行号、之前的图片数、预览文本和时间。</summary>
    private readonly record struct TurnStart(long Offset, int Line, int Images, string Preview = "", double At = 0);

    /// <summary>
    /// 上次解析到的文件状态：长度和最后写入时间说明"没有变化"；已解析前缀末尾的字节说明"还是同一个文件"
    /// （C# 没有 os.path.samestat）。
    /// </summary>
    private readonly record struct Stamp(long Length, DateTime Written, byte[]? Proof);

    /// <summary>
    /// 按索引推进到文件当前的状态。同一文件只是变长时从上次停下的位置继续；变短、换了一个文件或者
    /// 上次最后一行还没写完时从头解析。最后一行没有换行符就绝不缓存这个边界：写入方可能还没写完。
    /// </summary>
    private void Extend(Stream stream, Stamp current)
    {
        if (this.stamp is { } previous)
        {
            if (previous.Length == current.Length && previous.Written == current.Written)
            {
                return;
            }

            if (previous.Length < current.Length && previous.Proof is { } proof
                && ReadEnd(stream, previous.Length).AsSpan().SequenceEqual(proof))
            {
                stream.Seek(previous.Length, SeekOrigin.Begin);      // 同一个文件又长了：只解析新写的部分
            }
            else
            {
                stream.Seek(0, SeekOrigin.Begin);                   // 另一个文件，或者被重写：从头开始
            }
        }

        if (stream.Position == 0)
        {
            this.turns.Clear();
            this.tail.Clear();
            this.lines = this.images = 0;
        }

        this.stamp = null;
        var complete = true;
        var reader = new LineReader(stream);
        while (reader.Position < current.Length)
        {
            var offset = reader.Position;
            var raw = reader.Read(current.Length - offset);
            if (raw is null)
            {
                return;
            }

            if (raw[^1] != (byte)'\n')
            {
                complete = false;
            }

            this.ParsedLines++;
            if (Parse(Encoding.UTF8.GetString(raw)) is not { } ev)
            {
                continue;
            }

            var kind = WebJson.GetString(ev, "kind");
            if (kind == "user")
            {
                if (!WebJson.IsTrue(ev, "queued") && !WebJson.IsTrue(ev, "context_only"))
                {
                    this.turns.Add(new TurnStart(offset, this.lines, this.images,
                        Preview(SessionJournal.UserText(WebJson.GetString(ev, "text"))),
                        SessionStore.GetNumber(ev, "ts")));
                }

                this.images += WebJson.GetInt(ev, "images");
            }
            else if (kind == "rewind")
            {
                var users = Math.Max(0, WebJson.GetInt(ev, "users"));
                if (users < this.turns.Count)
                {
                    this.turns.RemoveRange(users, this.turns.Count - users);
                }
            }

            this.lines++;
            this.tail.Enqueue((offset, ev));
            while (this.tail.Count > MaxLines)
            {
                this.tail.Dequeue();
            }

            while (this.tail.Count > 0 && reader.Position - this.tail.Peek().Offset > MaxBytes)
            {
                this.tail.Dequeue();
            }
        }

        if (complete)
        {
            this.stamp = current with { Proof = ReadEnd(stream, current.Length) };
        }
    }

    /// <summary>
    /// 日志中的一页。<paramref name="before"/> 是上一页给出的游标 "&lt;end&gt;:&lt;offset&gt;"，它必须与当前索引
    /// 完全一致，否则返回 <see langword="null"/>：所选轮次已被回退，而不只是后面又多了几轮。没有 before 时是最近的
    /// 一页，带 <c>previews</c>（它之前每一轮的 <c>{text, at}</c>）。sentOnly 时只返回 <c>{sent, older}</c>：输入框需要
    /// 完整的消息（包括排队中的），但不需要它们之间的工作。
    /// </summary>
    public JsonObject? Page(string dir, string before = "", bool sentOnly = false)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                Path.Combine(dir, "log", "journal.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return before.Length > 0 ? null : WebJson.Obj(("history", new JsonArray()), ("older", null));
        }

        List<JsonObject> records;
        JsonArray previews;
        int first;
        int imageOffset;
        long startOffset;
        using (stream)
        {
            lock (this.gate)
            {
                var stamp = new Stamp(stream.Length, File.GetLastWriteTimeUtc(stream.Name), null);
                this.Extend(stream, stamp);
                var end = this.turns.Count;
                var stop = new TurnStart(stamp.Length, this.lines, this.images);
                if (before.Length > 0)
                {
                    var split = before.IndexOf(':');
                    if (split <= 0
                        || !int.TryParse(before.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                        || at <= 0 || at >= this.turns.Count || before != $"{at}:{this.turns[at].Offset}")
                    {
                        return null;
                    }

                    end = at;
                    stop = this.turns[at];
                }

                // 窗口从 end 往前最多 32 轮，且不超过 420 行 / 512 KB（从 stop 往前算）；end 前的那一轮总在，哪怕它自己就超出了
                first = Math.Max(0, end - 1);
                while (first > Math.Max(0, end - MaxTurns))
                {
                    var previous = this.turns[first - 1];
                    if (stop.Line - previous.Line > MaxLines || stop.Offset - previous.Offset > MaxBytes)
                    {
                        break;
                    }

                    first--;
                }

                var start = first > 0 ? this.turns[first] : new TurnStart(0, 0, 0);
                startOffset = start.Offset;
                imageOffset = start.Images;
                previews = new JsonArray();
                if (before.Length == 0)
                {
                    foreach (var turn in this.turns.Take(first))
                    {
                        previews.Add(WebJson.Obj(("text", turn.Preview), ("at", turn.At)));
                    }
                }

                if (this.tail.Count > 0 && start.Offset >= this.tail.Peek().Offset)
                {
                    records = this.tail.Where(item => start.Offset <= item.Offset && item.Offset < stop.Offset)
                        .Select(item => item.Event).ToList();
                }
                else
                {
                    stream.Seek(start.Offset, SeekOrigin.Begin);
                    var span = new byte[stop.Offset - start.Offset];
                    int got;
                    var total = 0;
                    while (total < span.Length && (got = stream.Read(span, total, span.Length - total)) > 0)
                    {
                        total += got;
                    }

                    records = [];
                    foreach (var line in Encoding.UTF8.GetString(span, 0, total).Split('\n'))
                    {
                        if (Parse(line) is { } ev)
                        {
                            records.Add(ev);
                        }
                    }
                }
            }
        }

        var older = first > 0 ? $"{first}:{startOffset}" : null;
        if (sentOnly)
        {
            var inputs = records.Where(ev => WebJson.GetString(ev, "kind") is "user" or "rewind").ToList();
            var sent = new JsonArray();
            foreach (var e in SessionJournal.Timeline(dir, inputs, first))
            {
                if (WebJson.GetString(e, "kind") == "user")
                {
                    sent.Add(WebJson.GetString(e, "text"));
                }
            }

            return WebJson.Obj(("sent", sent), ("older", older));
        }

        return WebJson.Obj(
            ("history", SessionJournal.History(dir, records, first, imageOffset)),
            ("previews", previews),
            ("older", older));
    }

    /// <summary>一行日志；坏行（不是 JSON 对象）返回 null。</summary>
    private static JsonObject? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>时间线预览用的前 240 个字符；不在代理对中间截断。</summary>
    private static string Preview(string text)
    {
        if (text.Length <= PreviewChars)
        {
            return text;
        }

        return text[..(char.IsHighSurrogate(text[PreviewChars - 1]) ? PreviewChars - 1 : PreviewChars)];
    }

    /// <summary>文件在 <paramref name="length"/> 处结束的末尾 ProofBytes 字节（不足时有多少读多少）。</summary>
    private static byte[] ReadEnd(Stream stream, long length)
    {
        var count = (int)Math.Min(length, ProofBytes);
        var proof = new byte[count];
        stream.Seek(length - count, SeekOrigin.Begin);
        int got;
        var total = 0;
        while (total < count && (got = stream.Read(proof, total, count - total)) > 0)
        {
            total += got;
        }

        return total == count ? proof : proof[..total];
    }

    /// <summary>
    /// 逐行读原始字节（不解码）：每行最多 limit 字节，相当于 Python 的 stream.readline(limit)；
    /// 带着结尾的换行符一起返回，文件读完时返回 null。
    /// </summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] chunk = new byte[64 * 1024];

        private byte[] line = new byte[1024];

        private int start;

        private int end;

        /// <summary>已经交给调用方的字节数，也就是下一行在文件中的位置。</summary>
        public long Position { get; private set; } = stream.Position;

        public byte[]? Read(long limit)
        {
            var count = 0;
            while (count < limit)
            {
                if (this.start == this.end)
                {
                    this.end = stream.Read(this.chunk, 0, this.chunk.Length);
                    this.start = 0;
                    if (this.end == 0)
                    {
                        break;
                    }
                }

                var newline = Array.IndexOf(this.chunk, (byte)'\n', this.start, this.end - this.start);
                var available = (newline < 0 ? this.end : newline + 1) - this.start;
                var taken = (int)Math.Min(available, limit - count);
                if (count + taken > this.line.Length)
                {
                    Array.Resize(ref this.line, Math.Max(count + taken, this.line.Length * 2));
                }

                Buffer.BlockCopy(this.chunk, this.start, this.line, count, taken);
                count += taken;
                this.start += taken;
                if (newline >= 0 && taken == available)
                {
                    break;
                }
            }

            this.Position += count;
            return count == 0 ? null : this.line[..count];
        }
    }
}
