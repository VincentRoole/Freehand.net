using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Freehand.Voice.Models;

/// <summary>Проверяет наличие файлов модели и при необходимости скачивает их с докачкой и проверкой SHA-256.</summary>
public sealed class ModelProvider(HttpClient http, IReadOnlyDictionary<string, string>? sourceOverrides = null)
{
    private const int BufferSize = 81920;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private readonly HttpClient http = http;
    private readonly IReadOnlyDictionary<string, string>? sourceOverrides = sourceOverrides;

    /// <summary>Проверяет, что все файлы модели уже присутствуют на диске.</summary>
    public bool AreModelsAvailable(ModelPaths paths) => paths.IsComplete();

    /// <summary>Скачивает отсутствующие файлы модели в <see cref="ModelPaths.Root"/>.</summary>
    public async Task EnsureDownloadedAsync(
        ModelPaths paths,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.Root);
        var baseUri = this.ResolveBaseUri(paths.Model);
        var files = paths.Model.Files;

        for (var i = 0; i < files.Count; i++)
        {
            var entry = files[i];
            var destination = paths.File(entry.LocalName);
            if (File.Exists(destination))
            {
                continue;
            }

            if (IsHttp(baseUri))
            {
                await this.FetchOverHttpAsync(baseUri, entry, destination, i, files.Count, progress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await CopyFromFolderAsync(baseUri, entry, destination, i, files.Count, progress, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private string ResolveBaseUri(ModelDescriptor model)
    {
        if (this.sourceOverrides is not null
            && this.sourceOverrides.TryGetValue(model.Id, out var configured)
            && !string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        return model.DefaultBaseUri;
    }

    private static bool IsHttp(string baseUri) =>
        Uri.TryCreate(baseUri, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task FetchOverHttpAsync(
        string baseUri,
        ModelFileEntry entry,
        string destination,
        int index,
        int count,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var partial = destination + ".partial";
        var resumeFrom = File.Exists(partial) ? new FileInfo(partial).Length : 0L;

        var url = new Uri(new Uri(baseUri.EndsWith('/') ? baseUri : baseUri + "/"), entry.SourceRelativePath);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (resumeFrom > 0)
        {
            request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
        }

        using var response = await this.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (resumeFrom > 0 && response.StatusCode != HttpStatusCode.PartialContent)
        {
            File.Delete(partial);
            resumeFrom = 0;
        }

        var total = response.Content.Headers.ContentLength is { } remaining ? remaining + resumeFrom : entry.Size;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await PumpAsync(input, partial, destination, entry, total, resumeFrom, index, count, progress, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyFromFolderAsync(
        string baseDir,
        ModelFileEntry entry,
        string destination,
        int index,
        int count,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var source = Path.Combine(baseDir, entry.SourceRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(source))
        {
            throw new FileNotFoundException($"Файл модели не найден в локальном источнике: {source}", source);
        }

        var partial = destination + ".partial";
        if (File.Exists(partial))
        {
            File.Delete(partial);
        }

        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        await PumpAsync(input, partial, destination, entry, input.Length, 0, index, count, progress, cancellationToken).ConfigureAwait(false);
    }

    private static async Task PumpAsync(
        Stream input,
        string partial,
        string destination,
        ModelFileEntry entry,
        long total,
        long resumeFrom,
        int index,
        int count,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using (var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            output.Position = resumeFrom;
            var sw = Stopwatch.StartNew();
            var buffer = new byte[BufferSize];
            var downloaded = resumeFrom;
            var lastReported = downloaded;
            var lastTime = sw.Elapsed;

            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                downloaded += read;

                var now = sw.Elapsed;
                if (progress is not null && now - lastTime >= ProgressInterval)
                {
                    var bps = (downloaded - lastReported) / Math.Max(0.001, (now - lastTime).TotalSeconds);
                    progress.Report(new DownloadProgress(entry.LocalName, downloaded, total, bps, index, count));
                    lastReported = downloaded;
                    lastTime = now;
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (entry.Sha256 is not null)
        {
            using var sha = SHA256.Create();
            await using var fs = File.OpenRead(partial);
            var actual = Convert.ToHexString(await sha.ComputeHashAsync(fs, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            if (!actual.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partial);
                throw new InvalidDataException($"Не совпала контрольная сумма SHA-256 для {entry.LocalName}.");
            }
        }

        File.Move(partial, destination, overwrite: true);
        progress?.Report(new DownloadProgress(entry.LocalName, total, total, 0, index, count));
    }
}
