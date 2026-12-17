using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>Состояние Copilot и честная заглушка моста: без официального SDK с импортом истории.</summary>
public sealed class CopilotTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-copilot-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public void CachedStatus_ReadsEmptyAndRememberedStatus()
    {
        var store = new AuthStore(this.root);
        Assert.Equal(new CopilotStatus(false, string.Empty), Copilot.CachedStatus(store));

        Copilot.Remember(store, true, "octocat");

        Assert.Equal(new CopilotStatus(true, "octocat"), Copilot.CachedStatus(store));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(this.root, "copilot-status.json")))!.AsObject();
        Assert.True(saved["authenticated"]!.GetValue<bool>());
        Assert.Equal("octocat", saved["login"]!.GetValue<string>());
        Assert.Equal(2, saved.Count);
        Assert.Empty(Directory.GetFiles(this.root, "*.tmp"));

        File.WriteAllText(Path.Combine(this.root, "copilot-status.json"), "{not json");
        Assert.Equal(new CopilotStatus(false, string.Empty), Copilot.CachedStatus(store));
    }

    [Fact]
    public void Storage_NoticeAndReady_DoNotPretend()
    {
        var store = new AuthStore(this.root);
        var storage = Copilot.Storage(store);
        Assert.Equal(Path.Combine(this.root, "copilot-sdk"), storage);
        Assert.Contains(storage, Copilot.StorageNotice(store));
        Assert.Contains("keychain turned off", Copilot.StorageNotice(store));
        Assert.False(Copilot.Available);
        Assert.False(Copilot.Ready(store));
        Copilot.Remember(store, true, "octocat");
        Assert.False(Copilot.Ready(store));
    }

    [Fact]
    public async Task Placeholders_ThrowNotSupported()
    {
        var provider = new CopilotChatClientProvider();
        Assert.Equal("Copilot", provider.Name);
        var error = Assert.Throws<NotSupportedException>(
            () => provider.CreateChatClient(new ChatProviderSettings("key", "auto")));
        Assert.Contains("GitHub.Copilot.SDK", error.Message);
        Assert.Contains("history import", error.Message);

        var bridge = new CopilotBridge();
        var bridgeError = await Assert.ThrowsAsync<NotSupportedException>(
            () => bridge.RequestAsync("status", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(Copilot.NotSupportedMessage, bridgeError.Message);
        bridge.Close();
    }
}
