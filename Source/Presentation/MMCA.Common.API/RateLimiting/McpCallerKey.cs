using System.Net;
using System.Security.Claims;
using MMCA.Common.RateLimiting;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.API.RateLimiting;

/// <summary>
/// The one caller key both MCP limiters partition by: the endpoint-wide <c>mcp</c> rate-limit policy
/// (<c>WebApplicationBuilderExtensions.RateLimitPolicyMcp</c>) and the per-tool limit in
/// <c>MMCA.Common.Mcp</c> (<c>Mcp:Tools:&lt;name&gt;:PermitsPerMinute</c>), so a caller is the same
/// partition at both and the per-tool window can never be dodged by a key the endpoint reads
/// differently.
/// </summary>
/// <remarks>
/// The user id (subject claim), else the identity name, else the client address key
/// (<see cref="ClientAddressKey"/>: IPv6 masked to /64, IPv4-mapped unmapped), else one shared
/// <see cref="Unattributable"/> bucket. An unattributable caller is limited, not waved through:
/// behind the gateway every request carries a remote address, so a request with none is an
/// in-process host or a misconfigured proxy, and either should share one window rather than
/// escape limiting. Internal, visible to <c>MMCA.Common.Mcp</c> and the test project.
/// </remarks>
internal static class McpCallerKey
{
    /// <summary>The partition every caller with no user and no remote address shares.</summary>
    internal const string Unattributable = "__unattributable-mcp-caller";

    /// <summary>Returns the partition key for one MCP caller.</summary>
    /// <param name="user">The caller's principal, if any.</param>
    /// <param name="remoteIpAddress">The connection's remote address, if any.</param>
    /// <returns>The caller key; never <see langword="null"/>.</returns>
    internal static string For(ClaimsPrincipal? user, IPAddress? remoteIpAddress) =>
        user.FindUserIdValue()
        ?? user?.Identity?.Name
        ?? ClientAddressKey.For(remoteIpAddress)
        ?? Unattributable;
}
