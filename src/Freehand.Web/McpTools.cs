using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Freehand.Web;

/// <summary>Список инструментов MCP-сервера через настоящий клиент ModelContextProtocol (аналог mcp.open_client).</summary>
public static class McpTools
{
    private static readonly Regex EnvRef = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

    /// <summary>Подключается к серверу на 30 секунд и возвращает имена и описания его инструментов.</summary>
    public static async Task<JsonObject> ListAsync(WebHub hub, string name, JsonObject spec, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            IClientTransport transport;
            var url = WebJson.GetString(spec, "url");
            if (url.Length > 0)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                {
                    throw new InvalidOperationException($"invalid URL: {url}");
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (spec["headers"] is JsonObject headerObject)
                {
                    foreach (var (key, value) in headerObject)
                    {
                        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                        {
                            headers[key] = Expand(text);
                        }
                    }
                }

                var options = new HttpClientTransportOptions
                {
                    Name = name,
                    Endpoint = endpoint,
                    AdditionalHeaders = headers.Count > 0 ? headers : null,
                    ConnectionTimeout = TimeSpan.FromSeconds(30),
                };
                var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
                transport = new HttpClientTransport(options, http, loggerFactory: null, ownsHttpClient: true);
            }
            else
            {
                var command = WebJson.GetString(spec, "command");
                if (command.Length == 0)
                {
                    throw new InvalidOperationException("neither command nor url is set");
                }

                var arguments = new List<string>();
                if (spec["args"] is JsonArray args)
                {
                    foreach (var item in args)
                    {
                        arguments.Add(item?.ToString() ?? string.Empty);
                    }
                }

                var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
                if (spec["env"] is JsonObject env)
                {
                    foreach (var (key, value) in env)
                    {
                        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                        {
                            environment[key] = Expand(text);
                        }
                    }
                }

                environment["NoDefaultCurrentDirectoryInExePath"] = "1";
                var directory = WebJson.GetString(spec, "cwd");
                var workingDirectory = directory.Length > 0 ? Path.Combine(hub.Cwd, directory) : hub.Cwd;
                transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = name,
                    Command = command,
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    EnvironmentVariables = environment,
                });
            }

            await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
            var listed = await client.ListToolsAsync(cancellationToken: timeout.Token);
            var tools = new JsonArray();
            foreach (var tool in listed)
            {
                var description = (tool.Description ?? string.Empty).Trim();
                if (description.Length > 400)
                {
                    description = description[..400];
                }

                tools.Add(WebJson.Obj(("name", tool.Name), ("description", description)));
            }

            return WebJson.Obj(("tools", tools));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException ? "timed out" : ex.Message;
            throw new WebException(502, $"{name}: {message}");
        }
    }

    private static string Expand(string value) =>
        EnvRef.Replace(value, match => Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? string.Empty);
}
