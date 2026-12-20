using System.Security.Cryptography;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>图片的类型识别、本地读取的限制（路径、URL、~、NUL、大小、范围）与冻结到 image-blobs 的去重。</summary>
public sealed class ImageFreezeTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0];
    private static readonly byte[] Gif87 = "GIF87a"u8.ToArray();
    private static readonly byte[] Gif89 = "GIF89a"u8.ToArray();
    private static readonly byte[] WebP = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, 0];

    private readonly string root = Directory.CreateTempSubdirectory("freehand-images-").FullName;

    public void Dispose()
    {
        Directory.Delete(this.root, recursive: true);
        if (Directory.Exists(this.outsideRoot))
        {
            Directory.Delete(this.outsideRoot, recursive: true);
        }
    }

    private string Work => Path.Combine(this.root, "work");

    private string Session => Path.Combine(this.root, "session");

    /// <summary>临时目录本身也是允许的图片来源，所以“范围之外”的文件要放到 LocalApplicationData 下。</summary>
    private readonly string outsideRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "freehand-image-outside-" + Guid.NewGuid().ToString("N"));

    private string Write(string relativePath, byte[] data)
    {
        var path = Path.Combine(this.root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private string WriteOutside(byte[] data)
    {
        Directory.CreateDirectory(this.outsideRoot);
        var path = Path.Combine(this.outsideRoot, "x.png");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static string Error(Func<object?> action) =>
        Assert.Throws<InvalidOperationException>(action).Message;

    [Fact]
    public void MimeOf_RecognizesTheFourSupportedSignatures_AndNothingElse()
    {
        Assert.Equal("image/png", AgentImage.MimeOf(Png));
        Assert.Equal("image/jpeg", AgentImage.MimeOf(Jpeg));
        Assert.Equal("image/gif", AgentImage.MimeOf(Gif87));
        Assert.Equal("image/gif", AgentImage.MimeOf(Gif89));
        Assert.Equal("image/webp", AgentImage.MimeOf(WebP));
        Assert.Equal("", AgentImage.MimeOf([]));
        Assert.Equal("", AgentImage.MimeOf("not an image at all"u8));
        Assert.Equal("", AgentImage.MimeOf(Png.AsSpan(1)));
        Assert.Equal("", AgentImage.MimeOf(Jpeg.AsSpan(0, 2)));
        Assert.Equal("", AgentImage.MimeOf(WebP.AsSpan(0, 11)));
    }

    [Fact]
    public void Freeze_RejectsUnsupportedAndOversizedImages_WithSpecificMessages()
    {
        Directory.CreateDirectory(this.Work);
        var frozen = AgentImage.FromBytes(Png, "image/ignored").Freeze(this.Work, this.Session, 0);
        Assert.Equal("image/png", frozen.MediaType);
        Assert.Null(frozen.Name);

        Assert.Equal("not a supported PNG, JPEG, GIF or WEBP image.", Error(() => AgentImage.FromBytes("text"u8.ToArray()).Freeze(this.Work, this.Session, 0)));
        Assert.Equal("image is too large.", Error(() => AgentImage.FromBytes(Png).Freeze(this.Work, this.Session, 8)));
        Assert.Equal("image is too large.", Error(() => AgentImage.FromBytes(Png).Freeze(this.Work, this.Session, Png.Length - 1)));
        Assert.Equal(Png, AgentImage.FromBytes(Png).Freeze(this.Work, this.Session, Png.Length).Data.ToArray());

        var huge = new byte[AgentImage.MaxInputBytes + 1];
        Png.CopyTo(huge, 0);
        Assert.Equal("too large · limit 20 MB", Error(() => AgentImage.FromBytes(huge).Freeze(this.Work, this.Session, 0)));
    }

    [Fact]
    public void Freeze_RejectsIncompleteLocalImageFrames()
    {
        Assert.Equal("not a supported PNG, JPEG, GIF or WEBP image.", Error(() =>
            AgentImage.FromBytes(Png[..8]).Freeze(this.Work, this.Session, 0)));

        var damaged = Png.ToArray();
        damaged[^13] ^= 1;
        Assert.Equal("not a supported PNG, JPEG, GIF or WEBP image.", Error(() =>
            AgentImage.FromBytes(damaged).Freeze(this.Work, this.Session, 0)));
    }

    [Fact]
    public void Freeze_DeduplicatesBySha256_AndLeavesExistingBlobsAlone()
    {
        var first = AgentImage.FromBytes(Png, "image/png").Freeze(this.Work, this.Session, 0);
        var digest = Convert.ToHexString(SHA256.HashData(Png)).ToLowerInvariant();
        var blob = Path.Combine(this.Session, "image-blobs", digest);
        Assert.Equal(blob, Path.Combine(Path.Combine(this.Session, "image-blobs"), digest));
        Assert.Equal(Png, File.ReadAllBytes(blob));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(blob)!));
        Assert.Equal(first.Data.ToArray(), AgentImage.FromBytes(Png).Freeze(this.Work, this.Session, 0).Data.ToArray());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(blob)!));

        // 已存在的快照不会被覆盖（另一个进程可能已经写入）。
        File.WriteAllBytes(blob, "stale"u8.ToArray());
        var again = AgentImage.FromBytes(Png).Freeze(this.Work, this.Session, 0);
        Assert.Equal(Png, again.Data.ToArray());
        Assert.Equal("stale"u8.ToArray(), File.ReadAllBytes(blob));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(blob)!));
    }

    [Fact]
    public void Constructors_ValidateTheirArguments()
    {
        Assert.Throws<ArgumentException>(() => AgentImage.FromPath(" "));
        Assert.Throws<ArgumentException>(() => AgentImage.FromBase64("", "image/png"));
        Assert.Throws<ArgumentException>(() => AgentImage.FromBase64(Convert.ToBase64String(Png), " "));
        Assert.Throws<ArgumentNullException>(() => AgentImage.FromDataContent(null!));
        var completeJpeg = Jpeg.Concat(new byte[] { 0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0x3F, 0, 0xFF, 0xD9 }).ToArray();
        Assert.Equal("image/jpeg", AgentImage.FromBase64(Convert.ToBase64String(completeJpeg), "image/jpeg").Freeze(this.Work, this.Session, 0).MediaType);

        var existingBytes = Gif89.Concat(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x2C, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x00, 0x3B }).ToArray();
        var existing = new DataContent(existingBytes, "image/gif") { Name = "old.gif" };
        var frozen = AgentImage.FromDataContent(existing).Freeze(this.Work, this.Session, 0);
        Assert.Equal("image/gif", frozen.MediaType);
        Assert.Equal("old.gif", frozen.Name);
        Assert.Equal(existing.Data.ToArray(), frozen.Data.ToArray());
    }

    [Fact]
    public void LocalImages_ResolveRelativePathsAndFileUrls()
    {
        var path = this.Write("work/sub/dot.png", Png);
        var frozen = AgentImage.FromPath("sub/dot.png").Freeze(this.Work, this.Session, 0);
        Assert.Equal("dot.png", frozen.Name);
        Assert.Equal(Png, frozen.Data.ToArray());
        Assert.Equal("dot.png", AgentImage.FromPath(path).Freeze(this.Work, this.Session, 0).Name);

        var url = new Uri(path).AbsoluteUri;
        Assert.Equal(Png, AgentImage.FromPath(url).Freeze(this.Work, this.Session, 0).Data.ToArray());
        var localHost = url.Replace("file:///", "file://localhost/");
        Assert.Equal(Png, AgentImage.FromPath(localHost).Freeze(this.Work, this.Session, 0).Data.ToArray());
        Assert.Equal("not a local file URL.", Error(() => AgentImage.FromPath("file://example.com/x.png").Freeze(this.Work, this.Session, 0)));
        Assert.Equal("not a local file URL.", Error(() => AgentImage.FromPath("file:x.png").Freeze(this.Work, this.Session, 0)));
    }

    [Fact]
    public void LocalImages_AreRefusedOutsideTheWorkingSessionAndTempDirectories()
    {
        var outside = this.WriteOutside(Png);
        Assert.Equal("image is outside the working, attachment and temporary directories.", Error(() => AgentImage.FromPath(outside).Freeze(this.Work, this.Session, 0)));
        Assert.Equal("image is outside the working, attachment and temporary directories.", Error(() => AgentImage.FromPath(new Uri(outside).AbsoluteUri).Freeze(this.Work, this.Session, 0)));

        // ~ 展开到用户主目录：同样受范围限制。
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tilde = OperatingSystem.IsWindows() ? "x.png" : "/x.png";
        if (!string.Equals(Path.GetFullPath(this.Work), home, StringComparison.OrdinalIgnoreCase) && !this.Work.StartsWith(home, StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal("image is outside the working, attachment and temporary directories.", Error(() => AgentImage.FromPath("~" + tilde).Freeze(this.Work, this.Session, 0)));
            Assert.Equal("image is outside the working, attachment and temporary directories.", Error(() => AgentImage.FromPath("~").Freeze(this.Work, this.Session, 0)));
        }

        // 会话目录与临时目录里的文件是允许的。
        var inSession = this.Write("session/attachments/pic.png", Png);
        Assert.Equal(Png, AgentImage.FromPath(inSession).Freeze(this.Work, this.Session, 0).Data.ToArray());
        var temp = Path.Combine(Path.GetTempPath(), "freehand-image-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(temp, Png);
        try
        {
            Assert.Equal(Png, AgentImage.FromPath(temp).Freeze(this.Work, this.Session, 0).Data.ToArray());
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public void LocalImages_ReportMissingFilesDirectoriesNulBytesAndOversize()
    {
        var message = Error(() => AgentImage.FromPath("nope.png").Freeze(this.Work, this.Session, 0));
        Assert.Equal("image does not exist or is not a regular file.", message);
        Assert.Equal(message, Error(() => AgentImage.FromPath("sub").Freeze(this.Work, this.Session, 0)));
        Assert.Equal("local image path contains a NUL byte.", Error(() => AgentImage.FromPath("a\0b.png").Freeze(this.Work, this.Session, 0)));
        var path = this.Write("work/sub/big.png", Png);
        Assert.Equal("image is too large.", Error(() => AgentImage.FromPath(path).Freeze(this.Work, this.Session, Png.Length - 1)));
    }
}
