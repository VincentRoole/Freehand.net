using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Freehand.Preview;
using Xunit;

namespace Freehand.Tests;

/// <summary>Локальный сервис HTML-превью: изолированный loopback-источник, CSP, гранты и защита путей.</summary>
public sealed class HtmlPreviewTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-preview-tests-" + Guid.NewGuid().ToString("N"));
    private readonly HttpClient client;

    public HtmlPreviewTests()
    {
        Directory.CreateDirectory(this.root);
        this.client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public void Dispose()
    {
        this.client.Dispose();
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private async Task<HttpResponseMessage> GetAsync(string url, string? host = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        return await this.client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Html_GetsIsolatedOriginWithSandboxCsp_AndOnlyLoopbackHost()
    {
        var site = Directory.CreateDirectory(Path.Combine(this.root, "site")).FullName;
        var name = "页面 #1 & draft.HTML";
        var content = Encoding.UTF8.GetBytes("<!doctype html><h1>Document</h1><script>window.localOnly = true</script>");
        File.WriteAllBytes(Path.Combine(site, name), content);
        using var previews = new HtmlPreviews();

        var url = previews.Url(Path.Combine(site, name));
        Assert.StartsWith("http://127.0.0.1:", url);
        using var response = await this.GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(content, await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        var policy = Header(response, "Content-Security-Policy");
        Assert.NotNull(policy);
        Assert.Contains("sandbox allow-scripts; default-src 'none'", policy);
        Assert.DoesNotContain("allow-same-origin", policy);
        Assert.Contains("base-uri 'none'", policy);
        Assert.Contains("form-action 'none'", policy);
        Assert.Equal("*", Header(response, "Access-Control-Allow-Origin"));
        Assert.Null(Header(response, "Set-Cookie"));
        Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));
        Assert.Equal("no-store", Header(response, "Cache-Control"));
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));

        using var post = await this.client.PostAsync(url, new StringContent("{}"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotImplemented, post.StatusCode);
        using var foreign = await this.GetAsync(url, "foreign.example");
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal("Not a local preview address.", await foreign.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var unknown = url.Replace(url.Split('/')[4], "unknown", StringComparison.Ordinal);
        using var missing = await this.GetAsync(unknown);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Assets_AreRelativeBounded_AndDoNotServeOtherFiles()
    {
        var site = Directory.CreateDirectory(Path.Combine(this.root, "site")).FullName;
        var index = Path.Combine(site, "index.html");
        File.WriteAllText(index, "<!doctype html>");
        var assets = Directory.CreateDirectory(Path.Combine(site, "assets")).FullName;
        foreach (var name in new[] { "style.css", "main.js", "module.mjs", "data.json", "picture.png", "font.woff2", "other.htm" })
        {
            File.WriteAllBytes(Path.Combine(assets, name), Encoding.UTF8.GetBytes("local resource"));
        }

        File.WriteAllText(Path.Combine(this.root, "outside.css"), "must not be served");
        File.WriteAllText(Path.Combine(site, "private.txt"), "must not be served");
        File.WriteAllText(Path.Combine(site, ".env"), "auth.json");
        File.WriteAllText(Path.Combine(site, ".hidden.json"), "{}");
        Directory.CreateDirectory(Path.Combine(site, ".hidden-dir"));
        File.WriteAllText(Path.Combine(site, ".hidden-dir", "data.json"), "{}");
        var symlinks = true;
        try
        {
            File.CreateSymbolicLink(Path.Combine(site, "secret.css"), Path.Combine(this.root, "outside.css"));
            Directory.CreateSymbolicLink(Path.Combine(assets, "nested"), this.root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            symlinks = false;
        }

        using var previews = new HtmlPreviews();
        var url = previews.Url(index);
        var baseUrl = url[..(url.LastIndexOf('/') + 1)];
        foreach (var name in new[] { "style.css", "main.js", "module.mjs", "data.json", "picture.png", "font.woff2", "other.htm" })
        {
            using var response = await this.GetAsync(baseUrl + "assets/" + name + "?v=2");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("local resource", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var badPaths = new List<string>
        {
            "../outside.css", "%2e%2e/outside.css", "%2fetc/hosts", "secret.css", "private.txt",
            "assets/nested/outside.css", "assets/%2e%2e/%2e%2e/auth.json", "%00.css", "..%5coutside.css",
            "", "assets/", "/etc/hosts", "missing.css", ".hidden.json", ".hidden-dir/data.json",
        };
        if (!symlinks)
        {
            badPaths.Remove("secret.css");
            badPaths.Remove("assets/nested/outside.css");
        }

        foreach (var path in badPaths)
        {
            using var response = await this.GetAsync(baseUrl + path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("Preview file not found.", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var portRoot = string.Join('/', url.Split('/').Take(3));
        using (var unknown = await this.GetAsync(portRoot + "/unknown/index.html"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        using (var api = await this.GetAsync(portRoot + "/api/state"))
        {
            Assert.Equal(HttpStatusCode.NotFound, api.StatusCode);
        }

        using var small = new HtmlPreviews { AssetMax = 2 };
        var smallUrl = small.Url(Path.Combine(assets, "main.js"));
        using var tooLarge = await this.GetAsync(smallUrl);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal("This preview asset is too large.", await tooLarge.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Close_StopsService_AndClearsGrants()
    {
        var site = Directory.CreateDirectory(Path.Combine(this.root, "site")).FullName;
        var index = Path.Combine(site, "index.html");
        File.WriteAllText(index, "<!doctype html>");
        var previews = new HtmlPreviews();
        var url = previews.Url(index);
        using (var first = await this.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        previews.Close();
        previews.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<Exception>(() => this.client.GetAsync(url, timeout.Token));
        using var restarted = new HtmlPreviews();
        var newUrl = restarted.Url(index);
        Assert.NotEqual(url, newUrl);
        using var response = await this.GetAsync(newUrl);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
