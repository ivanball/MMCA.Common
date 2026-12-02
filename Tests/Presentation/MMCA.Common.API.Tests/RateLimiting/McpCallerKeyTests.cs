using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.API.Tests.RateLimiting;

/// <summary>
/// G27-7: the one caller key both MCP limiters use (the endpoint-wide <c>mcp</c> policy and the
/// per-tool limit in <c>MMCA.Common.Mcp</c>). The fallback order is pinned here once; the endpoint
/// half is pinned against this function in <c>RateLimitPartitionTests</c>.
/// </summary>
public sealed class McpCallerKeyTests
{
    private static readonly IPAddress Ip = IPAddress.Parse("203.0.113.9");

    [Fact]
    public void For_PrefersTheUserId() =>
        McpCallerKey.For(User(name: "alice", subject: "42"), Ip).Should().Be("42");

    [Fact]
    public void For_FallsBackToTheIdentityName() =>
        McpCallerKey.For(User(name: "alice", subject: null), Ip).Should().Be("alice");

    [Fact]
    public void For_FallsBackToTheClientIp() =>
        McpCallerKey.For(new ClaimsPrincipal(new ClaimsIdentity()), Ip).Should().Be("203.0.113.9");

    [Fact]
    public void For_NeverReturnsNull_AnUnattributableCallerSharesOneBucket()
    {
        McpCallerKey.For(user: null, remoteIpAddress: null).Should().Be(McpCallerKey.Unattributable);
        McpCallerKey.For(new ClaimsPrincipal(new ClaimsIdentity()), remoteIpAddress: null).Should().Be(McpCallerKey.Unattributable);
    }

    private static ClaimsPrincipal User(string name, string? subject)
    {
        List<Claim> claims = [new(ClaimTypes.Name, name)];
        if (subject is not null)
        {
            claims.Add(new Claim(AuthClaimTypes.Subject, subject));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "TestAuth"));
    }
}
