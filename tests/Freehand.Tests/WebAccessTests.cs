using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>本地服务的访问规则：票据的区域与有效期、请求守卫对 Host/Origin/Content-Type/令牌的要求。</summary>
public sealed class WebAccessTests
{
    [Fact]
    public void Tickets_AreScopedToTheirArea_ExtendedWhileHeld_AndDroppedWhenExpired()
    {
        var clock = 1000.0;
        var issued = 0;
        var book = new TicketBook(() => clock, () => $"t{++issued}");
        var bootstrap = book.Issue(TicketBook.BootstrapScope, string.Empty, 60);
        Assert.True(book.Allows(bootstrap, TicketBook.BootstrapScope));
        Assert.False(book.Allows(bootstrap, "/api/workbench/other.js"));

        var session = book.Issue("/api/sessions/abc/", string.Empty, 60);
        Assert.Equal("t2", session);
        foreach (var route in TicketBook.SessionRoutes)
        {
            Assert.True(book.Allows(session, $"/api/sessions/abc/{route}"));
            Assert.True(book.Allows(session, $"/api/sessions/abc/{route}/nested/path"));
        }

        Assert.False(book.Allows(session, "/api/sessions/abc/other"));
        Assert.False(book.Allows(session, "/api/sessions/abcd/events"));
        Assert.False(book.Allows(session, "/api/sessions/abc/"));
        Assert.False(book.Allows(session, "/api/sessions/abc"));
        Assert.False(book.Allows("unknown", "/api/sessions/abc/events"));

        // 同一区域的有效票据被延长而不是重签；其他区域则重签。
        clock = 1020;
        Assert.Equal(session, book.Issue("/api/sessions/abc/", session, 60));
        Assert.NotEqual(session, book.Issue("/api/sessions/def/", session, 60));
        // 延长到 1020 + 60 = 1080。
        clock = 1079;
        Assert.True(book.Allows(session, "/api/sessions/abc/events"));
        clock = 1080;
        Assert.False(book.Allows(session, "/api/sessions/abc/events"));
        Assert.False(book.Allows(session, "/api/sessions/abc/events"));

        // 过期的票据不能被延长：重新签发。
        var shortLived = book.Issue("/api/sessions/xyz/", string.Empty, 1);
        clock = 1082;
        Assert.NotEqual(shortLived, book.Issue("/api/sessions/xyz/", shortLived, 60));
        Assert.False(TicketBook.ScopeAllows("/api/sessions/abc", "/api/sessions/abc/events"));
    }

    [Fact]
    public void Guard_RequiresOwnHostAndOrigin_JsonForChanges_AndTokenUnlessATicketAllowsThePath()
    {
        var book = new TicketBook(() => 0, () => "t");
        var ticket = book.Issue("/api/sessions/s/", string.Empty, 60);
        RequestFacts Facts(string host = "127.0.0.1:8080", string? origin = null, bool changing = false,
            string contentType = "", string? bearer = null) =>
            new(host, origin, changing, contentType, string.Empty, bearer ?? "secret");

        Assert.True(RequestGuard.Owns(Facts(), 8080));
        Assert.True(RequestGuard.Owns(Facts("localhost:8080", "http://127.0.0.1:8080"), 8080));
        Assert.True(RequestGuard.Owns(Facts("LOCALHOST:8080", "http://localhost:8080"), 8080));
        Assert.False(RequestGuard.Owns(Facts("127.0.0.1:9999"), 8080));
        Assert.False(RequestGuard.Owns(Facts(origin: "https://evil.example"), 8080));
        Assert.False(RequestGuard.Owns(Facts(origin: "null"), 8080));

        Assert.True(RequestGuard.Allows(Facts(), "/api/state", book, "secret"));
        Assert.False(RequestGuard.Allows(Facts(bearer: "secre"), "/api/state", book, "secret"));
        Assert.False(RequestGuard.Allows(Facts(bearer: string.Empty), "/api/state", book, "secret"));
        Assert.True(RequestGuard.Allows(Facts(origin: "http://127.0.0.1:8080", changing: true, contentType: "application/json; charset=utf-8"),
            "/api/settings", book, "secret"));
        Assert.False(RequestGuard.Allows(Facts(changing: true, contentType: "text/plain"), "/api/settings", book, "secret"));
        Assert.False(RequestGuard.Allows(Facts(changing: true), "/api/settings", book, "secret"));

        var withTicket = Facts(bearer: string.Empty) with { Ticket = ticket };
        Assert.True(RequestGuard.Allows(withTicket, "/api/sessions/s/events", book, "secret"));
        Assert.False(RequestGuard.Allows(withTicket, "/api/sessions/s/other", book, "secret"));
        // 票据不能用于改状态的请求。
        Assert.False(RequestGuard.Allows(withTicket with { Changing = true, ContentType = "application/json" }, "/api/sessions/s/events", book, "secret"));
        Assert.True(RequestGuard.FixedEquals("abc", "abc"));
        Assert.False(RequestGuard.FixedEquals("abc", "abd"));
        Assert.False(RequestGuard.FixedEquals("abc", "ab"));
    }
}
