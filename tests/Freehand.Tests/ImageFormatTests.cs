using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>按文件头识别图片格式（会话图片保存与发送）。</summary>
public sealed class ImageFormatTests
{
    [Theory]
    [InlineData("image/png", ".png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })]
    [InlineData("image/jpeg", ".jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 })]
    [InlineData("image/gif", ".gif", new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 })]
    [InlineData("image/webp", ".webp", new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50 })]
    public void SupportedImages_AreRecognizedByTheirMagicBytes(string mime, string extension, byte[] data)
    {
        Assert.Equal(mime, SessionStore.ImageMime(data));
        Assert.Equal(extension, SessionStore.ImageExtension(mime));
    }

    [Fact]
    public void TruncatedOrOtherFiles_AreNotImages()
    {
        Assert.Null(SessionStore.ImageMime([]));
        Assert.Null(SessionStore.ImageMime([0x89, 0x50]));
        Assert.Null(SessionStore.ImageMime([0xFF, 0xD8]));
        // RIFF 容器但不是 WEBP（例如 WAV）。
        Assert.Null(SessionStore.ImageMime([0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x41, 0x56, 0x45]));
        Assert.Null(SessionStore.ImageMime([0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42]));
        Assert.Null(SessionStore.ImageMime("plain text"u8.ToArray()));
        Assert.Equal(".bin", SessionStore.ImageExtension(null));
        Assert.Equal(".bin", SessionStore.ImageExtension("image/bmp"));
    }
}
