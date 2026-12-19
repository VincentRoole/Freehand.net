using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>CSV/TSV 预览解析（文件面板与工作面板共用）。</summary>
public sealed class DelimitedTextTests
{
    [Fact]
    public void Quotes_EscapedQuotes_AndLineEndings_AreHandled()
    {
        var table = DelimitedText.Parse("a,b\r\n\"x,y\",\"say \"\"hi\"\"\"\nlast,\"line\nbreak\",z", ',');
        Assert.False(table.Cut);
        Assert.Equal(3, table.Rows.Count);
        Assert.Equal(["a", "b"], table.Rows[0]);
        Assert.Equal(["x,y", "say \"hi\""], table.Rows[1]);
        Assert.Equal(["last", "line\nbreak", "z"], table.Rows[2]);
        Assert.Empty(DelimitedText.Parse(string.Empty, ',').Rows);
        Assert.Equal(["", ""], DelimitedText.Parse(",", ',').Rows[0]);
        Assert.Equal(["1", "2"], DelimitedText.Parse("1\t2", '\t').Rows[0]);
    }

    [Fact]
    public void RowsAndColumns_AreCapped_AndCutIsReported()
    {
        var wide = DelimitedText.Parse(string.Join(',', Enumerable.Repeat("v", 150)), ',');
        Assert.Equal(100, wide.Rows[0].Length);
        Assert.False(wide.Cut);

        var many = DelimitedText.Parse(string.Join('\n', Enumerable.Range(0, 1005).Select(i => $"r{i}")), ',');
        Assert.Equal(1000, many.Rows.Count);
        Assert.True(many.Cut);
        Assert.Equal("r999", many.Rows[^1][0]);

        var exact = DelimitedText.Parse(string.Join('\n', Enumerable.Range(0, 1000).Select(i => $"r{i}")), ',');
        Assert.Equal(1000, exact.Rows.Count);
        Assert.False(exact.Cut);
    }
}
