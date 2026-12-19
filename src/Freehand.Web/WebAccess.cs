using System.Security.Cryptography;
using System.Text;

namespace Freehand.Web;

/// <summary>
/// 限时票据：页面脚本用它们访问自己被允许的路由，而不必持有服务令牌。票据只属于一个区域
/// （引导脚本或某个会话），有效期内重复签发会延长；过期或用完的票据在下次访问时被移除。
/// </summary>
internal sealed class TicketBook(Func<double> now, Func<string> newToken)
{
    /// <summary>引导脚本的区域：只能取脚本本身。</summary>
    public const string BootstrapScope = "/api/workbench/bootstrap.js";

    /// <summary>会话票据可以访问的路由区域（<c>/api/sessions/&lt;id&gt;/</c> 之后的第一段）。</summary>
    public static readonly IReadOnlySet<string> SessionRoutes = new HashSet<string>(StringComparer.Ordinal)
    {
        "images", "queued-images", "file", "pdf", "events",
    };

    private readonly Lock gate = new();
    private readonly Dictionary<string, (string Scope, double Expires)> tickets = new(StringComparer.Ordinal);

    /// <summary>签发或延长区域 <paramref name="scope"/> 的票据；<paramref name="held"/> 仍是该区域的有效票据时沿用。</summary>
    public string Issue(string scope, string held, double ttlSeconds)
    {
        lock (this.gate)
        {
            var current = now();
            foreach (var expired in this.tickets.Where(t => t.Value.Expires <= current).Select(t => t.Key).ToList())
            {
                this.tickets.Remove(expired);
            }

            var ticket = held.Length > 0 && this.tickets.TryGetValue(held, out var existing) && existing.Scope == scope
                ? held
                : newToken();
            this.tickets[ticket] = (scope, current + ttlSeconds);
            return ticket;
        }
    }

    /// <summary>票据当前是否允许访问 <paramref name="path"/>；过期的票据被移除。</summary>
    public bool Allows(string ticket, string path)
    {
        string scope;
        lock (this.gate)
        {
            if (!this.tickets.TryGetValue(ticket, out var item))
            {
                return false;
            }

            if (item.Expires <= now())
            {
                this.tickets.Remove(ticket);
                return false;
            }

            scope = item.Scope;
        }

        return ScopeAllows(scope, path);
    }

    /// <summary>区域规则：引导脚本只能取自己；会话区域（以 <c>/</c> 结尾）下的第一段必须是允许的路由。</summary>
    public static bool ScopeAllows(string scope, string path)
    {
        if (scope == BootstrapScope)
        {
            return path == scope;
        }

        if (scope.StartsWith("/api/sessions/", StringComparison.Ordinal) && scope.EndsWith('/')
            && path.StartsWith(scope, StringComparison.Ordinal))
        {
            var rest = path[scope.Length..];
            var slash = rest.IndexOf('/');
            return SessionRoutes.Contains(slash < 0 ? rest : rest[..slash]);
        }

        return false;
    }
}

/// <summary>一个请求里与访问控制有关的事实。</summary>
/// <param name="Host">请求的 Host 头。</param>
/// <param name="Origin">请求的 Origin 头；没有时为 <see langword="null"/>。</param>
/// <param name="Changing">是否为改变状态的请求（POST）。</param>
/// <param name="ContentType">请求的 Content-Type；没有时为空。</param>
/// <param name="Ticket">查询串里的票据；没有时为空。</param>
/// <param name="Bearer">Authorization 头里的 Bearer 令牌；没有时为空。</param>
internal readonly record struct RequestFacts(
    string Host, string? Origin, bool Changing, string ContentType, string Ticket, string Bearer);

/// <summary>本地服务只接受来自自己页面的请求（纯函数，便于验证规则）。</summary>
internal static class RequestGuard
{
    /// <summary>Host 必须是本机地址加本服务端口。</summary>
    public static bool OwnsHost(string host, int port) => IsOwn(host, port);

    /// <summary>Host 必须是本机地址加本服务端口，Origin 若有必须同样匹配。</summary>
    public static bool Owns(RequestFacts request, int port) =>
        IsOwn(request.Host, port) && (request.Origin is null || IsOwn(request.Origin, port));

    /// <summary>
    /// 改状态的请求必须是 JSON 并带令牌；读取请求可以凭允许该路径的票据，否则同样要令牌。
    /// 令牌比较先做定长时间的哈希比较。
    /// </summary>
    public static bool Allows(RequestFacts request, string path, TicketBook tickets, string token)
    {
        if (request.Changing)
        {
            var media = request.ContentType.Split(';')[0].Trim();
            if (!string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        else if (request.Ticket.Length > 0 && tickets.Allows(request.Ticket, path))
        {
            return true;
        }

        return FixedEquals(request.Bearer, token);
    }

    /// <summary>两个字符串的哈希做定长时间比较，避免按字节短路泄露长度与前缀。</summary>
    public static bool FixedEquals(string a, string b)
    {
        var left = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        var right = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(left, right) && a.Length == b.Length;
    }

    private static bool IsOwn(string value, int port) =>
        string.Equals(value, $"http://127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, $"http://localhost:{port}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, $"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, $"localhost:{port}", StringComparison.OrdinalIgnoreCase);
}
