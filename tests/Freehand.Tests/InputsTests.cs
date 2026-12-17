using System.Text;
using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>Ввод: картинки, бюджет вложений, @file и дополнение, !command (порт inputs.py и attachments.py).</summary>
public sealed class InputsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-inputs-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private static byte[] Png(int size)
    {
        var data = new byte[Math.Max(size, 8)];
        data[0] = 0x89; data[1] = 0x50; data[2] = 0x4E; data[3] = 0x47;
        data[4] = 0x0D; data[5] = 0x0A; data[6] = 0x1A; data[7] = 0x0A;
        return data;
    }

    [Fact]
    public void Mime_DetectsSignatures()
    {
        Assert.Equal("image/png", ImageAttachments.Mime(Png(8)));
        Assert.Equal("image/jpeg", ImageAttachments.Mime([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/gif", ImageAttachments.Mime(Encoding.ASCII.GetBytes("GIF89a")));
        Assert.Equal("image/webp", ImageAttachments.Mime([.. Encoding.ASCII.GetBytes("RIFF"), 0, 0, 0, 0, .. Encoding.ASCII.GetBytes("WEBP")]));
        Assert.Null(ImageAttachments.Mime(Encoding.ASCII.GetBytes("not an image")));
    }

    [Fact]
    public void Prepare_ChecksLimitsLikeOriginal()
    {
        var fitting = Png(100);
        Assert.Same(fitting, ImageAttachments.Prepare(fitting, 1024));

        var invalid = Assert.Throws<ArgumentException>(() => ImageAttachments.Prepare(Encoding.ASCII.GetBytes("hello"), 1024));
        Assert.Equal("not a valid image", invalid.Message);

        var tooBigInput = new byte[ImageAttachments.InputMax + 1];
        Png(8).CopyTo(tooBigInput, 0);
        Assert.Equal("too large · limit 20 MB", Assert.Throws<ArgumentException>(() => ImageAttachments.Prepare(tooBigInput, 1024)).Message);

        var oversized = Png(2048);
        Assert.Equal("too large", Assert.Throws<ArgumentException>(() => ImageAttachments.Prepare(oversized, 512)).Message);
        Assert.Contains("too large after resizing", Assert.Throws<ArgumentException>(() => ImageAttachments.Prepare(oversized, 1024)).Message);

        Assert.Equal(ImageAttachments.OutputMax, ImageAttachments.Budget(null));
        Assert.Equal(ImageAttachments.OutputMax, ImageAttachments.Budget(-1));
        Assert.Equal(2_000_000, ImageAttachments.Budget(2_000_000));
        Assert.Equal(ImageAttachments.OutputMax, ImageAttachments.Budget(10_000_000));
    }

    [Fact]
    public void Existing_FindsScreenshotWithNarrowNoBreakSpace()
    {
        var shot = "Screenshot 2026-11-03 at 11.27.37\u202fAM.png";
        File.WriteAllBytes(Path.Combine(this.root, shot), Png(16));
        var found = Inputs.Existing("Screenshot 2026-11-03 at 11.27.37 AM.png", this.root);
        Assert.Equal(Path.Combine(this.root, shot), found);
        Assert.Null(Inputs.Existing("missing.png", this.root));
    }

    [Fact]
    public void FindImages_ReturnsPreparedBytesAndProblems()
    {
        var cwd = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        File.WriteAllBytes(Path.Combine(cwd, "one.png"), Png(100));
        File.WriteAllBytes(Path.Combine(cwd, "my shot.png"), Png(120));
        File.WriteAllBytes(Path.Combine(cwd, "bad.png"), Encoding.ASCII.GetBytes("broken"));
        File.WriteAllBytes(Path.Combine(cwd, "big.png"), Png(5000));

        var text = "look at one.png, 'my shot.png', bad.png, big.png and again one.png";
        var (images, problems) = Inputs.FindImages(text, cwd, maxBytes: 1024);

        Assert.Equal(["one.png", "my shot.png"], images.Select(i => Path.GetFileName(i.Path)));
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.EndsWith("bad.png was not attached (not a valid image)", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("big.png was not attached (too large after resizing", StringComparison.Ordinal));

        var (limited, limitedProblems) = Inputs.FindImages("one.png 'my shot.png'", cwd, maxBytes: 1024, remaining: 1);
        Assert.Single(limited);
        Assert.Contains("Only 8 images can be attached per message.", limitedProblems);
    }

    [Fact]
    public void ImagePath_AcceptsWholePathWithQuotes()
    {
        File.WriteAllBytes(Path.Combine(this.root, "pic.png"), Png(20));
        Assert.Equal(Path.Combine(this.root, "pic.png"), Inputs.ImagePath("pic.png", this.root));
        Assert.Equal(Path.Combine(this.root, "pic.png"), Inputs.ImagePath("  \"pic.png\"  ", this.root));
        Assert.Null(Inputs.ImagePath("pic.png and more", this.root));
        Assert.Null(Inputs.ImagePath("note.txt", this.root));
    }

    [Fact]
    public void FileIndex_WalksWithoutGit_SkipsHiddenAndDependencies_AndRanksMatches()
    {
        var cwd = Path.Combine(this.root, "proj");
        Directory.CreateDirectory(Path.Combine(cwd, "src"));
        Directory.CreateDirectory(Path.Combine(cwd, "node_modules", "pkg"));
        Directory.CreateDirectory(Path.Combine(cwd, ".hidden"));
        File.WriteAllText(Path.Combine(cwd, "README.md"), "readme");
        File.WriteAllText(Path.Combine(cwd, "foo.cs"), "code");
        File.WriteAllText(Path.Combine(cwd, "src", "foo.cs"), "code");
        File.WriteAllText(Path.Combine(cwd, "src", "app.cs"), "code");
        File.WriteAllText(Path.Combine(cwd, "node_modules", "pkg", "index.js"), "js");
        File.WriteAllText(Path.Combine(cwd, ".hidden", "secret.txt"), "x");

        var index = new FileIndex(cwd);
        var files = index.List();
        Assert.Contains("src/app.cs", files);
        Assert.Contains("README.md", files);
        Assert.DoesNotContain("node_modules/pkg/index.js", files);
        Assert.DoesNotContain(".hidden/secret.txt", files);

        var ranked = index.Matches("foo");
        Assert.Equal(["foo.cs", "src/foo.cs"], ranked.Take(2));
        Assert.Contains("src/", index.Matches("src"));
        Assert.Contains("README.md", index.Matches("READ"));
    }

    [Fact]
    public void Complete_OffersSlashCommandsAndAtFiles()
    {
        var cwd = Path.Combine(this.root, "proj");
        Directory.CreateDirectory(Path.Combine(cwd, "src"));
        File.WriteAllText(Path.Combine(cwd, "src", "app.cs"), "x");
        File.WriteAllText(Path.Combine(cwd, "README.md"), "x");
        var files = new FileIndex(cwd);
        var commands = new Dictionary<string, string> { ["/help"] = "h", ["/export"] = "e", ["/undo"] = "u" };

        var slash = Inputs.Complete("/ex", commands, files);
        var one = Assert.Single(slash);
        Assert.Equal("/export", one.Insert);
        Assert.Equal("e", one.Description);

        var at = Inputs.Complete("look at @READ", commands, files);
        var file = Assert.Single(at);
        Assert.Equal("@README.md ", file.Insert);
        Assert.Equal("README.md", file.Display);

        var folder = Inputs.Complete("see @sr", commands, files);
        Assert.Contains(folder, c => c.Insert == "@src/" && c.Description == "папка");

        Assert.Empty(Inputs.Complete("plain text", commands, files));
    }

    [Fact]
    public async Task RunShellAsync_RunsCommandAndReturnsExitCode()
    {
        var (exitCode, output) = await Inputs.RunShellAsync("echo freehand-inputs", this.root, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, exitCode);
        Assert.Contains("freehand-inputs", output);
    }
}
