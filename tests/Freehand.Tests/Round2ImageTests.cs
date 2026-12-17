using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Картинки пользователя: путь/байты/DataContent, заморозка в каталог сессии, context.json и бюджеты.</summary>
public sealed class Round2ImageTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-images-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Work => Path.Combine(this.root, "work");

    private string Session => Path.Combine(this.root, "session");

    private Agent NewAgent(int? imageMaxBytes = null) => new(this.model, new AgentOptions
    {
        WorkingDirectory = this.Work,
        SessionDirectory = this.Session,
        ImageMaxBytes = imageMaxBytes ?? 4_000_000,
    });

    [Fact]
    public async Task RunAsync_WithImageBytes_FreezesBlobAndKeepsImageInContext()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("вижу"));

        var reply = await agent.RunAsync("смотри", [AgentImage.FromBytes(Png, "image/png")], TestContext.Current.CancellationToken);

        Assert.Equal("вижу", reply);
        var user = this.model.Requests[0].Messages[1];
        Assert.Equal(ChatRole.User, user.Role);
        Assert.Equal("смотри", Assert.Single(user.Contents.OfType<TextContent>()).Text);
        var image = Assert.Single(user.Contents.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(Png, image.Data.ToArray());

        var digest = Convert.ToHexString(SHA256.HashData(Png)).ToLowerInvariant();
        var blob = Path.Combine(this.Session, "image-blobs", digest);
        Assert.True(File.Exists(blob));
        Assert.Equal(Png, await File.ReadAllBytesAsync(blob, TestContext.Current.CancellationToken));

        var context = File.ReadAllText(agent.ContextPath);
        Assert.Contains("data:image/png;base64,", context, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(Png), context, StringComparison.Ordinal);

        var journal = File.ReadAllLines(Path.Combine(this.Session, "log", "journal.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .ToList();
        var userEvent = journal.First(e => e["kind"]!.GetValue<string>() == "user");
        Assert.Equal(1, userEvent["images"]!.GetValue<int>());
        Assert.Equal("смотри", userEvent["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task RunAsync_WithImagePath_ReadsWorkingDirectoryAndKeepsBytes()
    {
        Directory.CreateDirectory(this.Work);
        File.WriteAllBytes(Path.Combine(this.Work, "dot.png"), Png);
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("картинка", AgentImage.FromPath("dot.png"), TestContext.Current.CancellationToken);

        var image = Assert.Single(this.model.Requests[0].Messages[1].Contents.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(Png, image.Data.ToArray());
        Assert.Equal("dot.png", image.Name);
    }

    [Fact]
    public async Task RunAsync_WithDataContent_AndQueueMessage_FreezesAndSends()
    {
        var agent = this.NewAgent();
        agent.QueueMessage("из очереди", [AgentImage.FromDataContent(new DataContent(Png, "image/png"))]);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("первое", TestContext.Current.CancellationToken);

        var second = this.model.Requests[0].Messages[2];
        Assert.Equal("из очереди", Assert.Single(second.Contents.OfType<TextContent>()).Text);
        Assert.Single(second.Contents.OfType<DataContent>());
    }

    [Fact]
    public async Task RunAsync_RejectsBadImages_WithoutCallingModel()
    {
        Directory.CreateDirectory(this.Work);
        File.WriteAllText(Path.Combine(this.Work, "fake.png"), "<html>not an image</html>");
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("не должно быть"));

        var notImage = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.RunAsync("x", AgentImage.FromPath("fake.png"), TestContext.Current.CancellationToken));
        Assert.Contains("not a supported PNG, JPEG, GIF or WEBP image", notImage.Message);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.RunAsync("x", AgentImage.FromPath("missing.png"), TestContext.Current.CancellationToken));
        Assert.Contains("does not exist", missing.Message);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var tooLarge = await Assert.ThrowsAsync<InvalidOperationException>(
            () => this.NewAgent(imageMaxBytes: 8).RunAsync("x", AgentImage.FromBytes(Png), cts.Token));
        Assert.Contains("image is too large", tooLarge.Message);

        var tooMany = await Assert.ThrowsAsync<InvalidOperationException>(() => agent.RunAsync(
            "x", Enumerable.Repeat(AgentImage.FromBytes(Png), AgentImage.MaxImages + 1).ToList(),
            TestContext.Current.CancellationToken));
        Assert.Contains("at most 8 images", tooMany.Message);
        Assert.Empty(this.model.Requests);
    }

    [Fact]
    public async Task RunAsync_RejectsPathOutsideWorkingAndTempDirectories()
    {
        Directory.CreateDirectory(this.Work);
        var outside = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "freehand-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var path = Path.Combine(outside, "secret.png");
            File.WriteAllBytes(path, Png);
            var agent = this.NewAgent();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => agent.RunAsync("x", AgentImage.FromPath(path), TestContext.Current.CancellationToken));
            Assert.Contains("outside the working", error.Message);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }
}
