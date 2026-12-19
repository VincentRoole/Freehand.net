using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>启动 Codex 的 app-server，并通过 stdin/stdout 交换 JSON-RPC 字符串（端口 <c>limits._rpc</c>）。</summary>
internal static class CodexRpc
{
    /// <summary><c>initialize</c> 请求：客户端名称与 Freehand 版本。</summary>
    internal static JsonObject Initialize(string version) => new()
    {
        ["id"] = 0,
        ["method"] = "initialize",
        ["params"] = new JsonObject
        {
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "freehand",
                ["title"] = "Freehand",
                ["version"] = version,
            },
        },
    };

    /// <summary>编号请求；<paramref name="parameters"/> 为空时省略 <c>params</c>。</summary>
    internal static JsonObject Request(int id, string method, JsonObject? parameters)
    {
        var request = new JsonObject { ["id"] = id, ["method"] = method };
        if (parameters is not null)
        {
            request["params"] = parameters.DeepClone();
        }

        return request;
    }

    /// <summary>
    /// 从按行输出的 JSON-RPC 流中读取 <c>id</c> 等于 <paramref name="want"/> 的答复；通知、无关字符串
    /// 和其他编号的答复都被跳过，流结束则抛出 <see cref="IOException"/>。
    /// </summary>
    internal static JsonObject Reply(TextReader reader, int want)
    {
        while (true)
        {
            var line = reader.ReadLine();
            if (line is null)
            {
                throw new IOException("the app server closed before it answered");
            }

            try
            {
                if (JsonNode.Parse(line) is JsonObject data && data["id"] is JsonValue idValue
                    && idValue.TryGetValue<int>(out var id) && id == want)
                {
                    return data;
                }
            }
            catch (JsonException)
            {
                // 无关字符串或没有 id 的通知——跳过。
            }
        }
    }

    /// <summary>启动 app-server，完成握手后按顺序执行调用并返回答复（ID 1..n）。</summary>
    public static IReadOnlyList<JsonObject> Run(
        string executable, IReadOnlyList<(string Method, JsonObject? Parameters)> calls, TimeSpan timeout)
    {
        var process = new Process { StartInfo = PlanLimits.CreateStartInfo(executable, ["app-server"]) };
        try
        {
            if (!process.Start())
            {
                throw new IOException("Could not start the app server.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            throw new IOException(ex.Message, ex);
        }

        using (process)
        {
            using var timeoutCts = new CancellationTokenSource();
            timeoutCts.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // 进程已经退出。
                }
            });
            timeoutCts.CancelAfter(timeout);
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                void Send(JsonObject message)
                {
                    process.StandardInput.WriteLine(message.ToJsonString());
                    process.StandardInput.Flush();
                }

                Send(CodexRpc.Initialize(PlanLimits.Version));
                Reply(process.StandardOutput, 0);
                Send(new JsonObject { ["method"] = "initialized" });
                var replies = new List<JsonObject>();
                for (var index = 0; index < calls.Count; index++)
                {
                    Send(CodexRpc.Request(index + 1, calls[index].Method, calls[index].Parameters));
                    replies.Add(Reply(process.StandardOutput, index + 1));
                }

                return replies;
            }
            finally
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }

                    process.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // 进程已经退出。
                }
            }
        }
    }
}
