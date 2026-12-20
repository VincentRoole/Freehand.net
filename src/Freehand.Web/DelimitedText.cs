using System.Text;

namespace Freehand.Web;

/// <summary>CSV/TSV 预览：RFC 4180 风格的引号与转义，最多 1000 行、每行 100 列。</summary>
internal static class DelimitedText
{
    /// <summary>已解析的表格：<c>Rows</c> 最多 1000 行、每行最多 100 列；<c>Cut</c> 表示输入超出限制被截断。</summary>
    internal readonly record struct Table(List<string[]> Rows, bool Cut);

    /// <summary>
    /// 解析分隔文本：双引号包裹的字段可含分隔符和换行，<c>""</c> 是一个引号；行以 LF 或 CRLF 结束，
    /// 未以换行结束的最后一行也算一行。
    /// </summary>
    public static Table Parse(string text, char delimiter)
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

        return new Table(rows.Count > 1000 ? rows.Take(1000).ToList() : rows, cut);
    }
}
