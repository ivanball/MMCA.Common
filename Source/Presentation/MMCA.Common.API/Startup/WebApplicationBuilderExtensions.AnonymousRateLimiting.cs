using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.RateLimiting;

namespace MMCA.Common.API.Startup;

/// <content>
/// The global limiter's anonymous partitions (STRIDE-D-001, SEC-ADC-25): a window per client address
/// for anonymous traffic, re-keyed to the visitor for a proven trusted UI host, and the separate
/// window for anonymous real-time hub requests.
/// </content>
public static partial class WebApplicationBuilderExtensions
{
    /// <summary>
    /// Prefix on an anonymous partition key, so an anonymous client and an authenticated caller whose
    /// only identifying value is the same address never share one limiter.
    /// </summary>
    private const string AnonymousPartitionKeyPrefix = "anon:";

    /// <summary>The header a trusted caller's forwarded visitor address arrives in.</summary>
    private const string ForwardedForHeaderName = "X-Forwarded-For";

    /// <summary>
    /// The partition an UNAUTHENTICATED request counts against: on a real-time hub path, the hub
    /// window per client IP (SEC-ADC-25); otherwise one window per client address at
    /// <see cref="RateLimitingSettings.AnonymousPermitLimit"/> (STRIDE-D-001), or none when that is
    /// null or 0 or the address is unattributable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The client address.</b> It is <see cref="ConnectionInfo.RemoteIpAddress"/> after the
    /// forwarded-headers step, except for a request that proves it comes from a trusted internal
    /// caller (<see cref="IsTrustedAnonymousCaller"/>): a server-rendered UI host sends every
    /// visitor's anonymous calls from its own address, so it is counted per visitor it forwards
    /// instead (<see cref="AnonymousClientAddress"/>). <c>X-Forwarded-For</c> from any other sender is
    /// never read here, so a forged header buys nothing.
    /// </para>
    /// <para>
    /// <b>A Redis fault fails open</b>, as the other capacity partitions do (the global, hub and
    /// discovery windows): the window protects capacity, and refusing healthy anonymous traffic for
    /// an outage's length is the worse failure. The credential endpoints keep their own
    /// <c>auth-ip</c> policy, which counts locally through an outage.
    /// </para>
    /// <para>
    /// An unattributable address (an in-process TestServer, the integration tier) gets no limiter,
    /// the choice the <c>auth-ip</c> policy makes, rather than one bucket every such request shares.
    /// </para>
    /// </remarks>
    private static RateLimitPartition<string> AnonymousPartition(HttpContext httpContext, RateLimitingSettings settings)
    {
        if (IsAnonymousHubRequest(httpContext, settings))
        {
            return CreateLimitedPartition(
                httpContext,
                partitionKey: ClientAddressKey.For(httpContext.Connection.RemoteIpAddress) ?? "anonymous-hub",
                redisScope: "hub",
                permitLimit: settings.AnonymousHubPermitLimit,
                queueLimit: 0,
                settings,
                countLocallyOnRedisFault: false);
        }

        if (settings.AnonymousPermitLimit is not { } permitLimit || permitLimit <= 0)
        {
            return RateLimitPartition.GetNoLimiter("__anonymous");
        }

        var clientKey = ClientAddressKey.For(AnonymousClientAddress(httpContext, settings));
        return clientKey is null
            ? RateLimitPartition.GetNoLimiter("__unknown-ip")
            : CreateLimitedPartition(
                httpContext,
                partitionKey: string.Concat(AnonymousPartitionKeyPrefix, clientKey),
                redisScope: "anonymous",
                permitLimit,
                queueLimit: 0,
                settings,
                countLocallyOnRedisFault: false);
    }

    /// <summary>
    /// The address an anonymous request is counted against: the connection's, or, for a proven
    /// trusted internal caller, the visitor it forwards.
    /// </summary>
    /// <param name="httpContext">The request, after the forwarded-headers step.</param>
    /// <param name="settings">The bound rate-limiting settings.</param>
    /// <returns>The address, or <see langword="null"/> when none is known.</returns>
    /// <remarks>
    /// <para>
    /// For a trusted caller the visitor is the right-most <c>X-Forwarded-For</c> entry LEFT after the
    /// forwarded-headers step, the gateway's rule (<c>TrustedCallerVisitorIp</c>): behind an ingress
    /// that step consumes the hop the ingress appended, so the remaining right-most entry is the one
    /// the caller wrote (<c>BrowserOriginHandler</c> writes exactly one, the visitor's). With no entry
    /// left, the step already took the caller's own stamp as the connection address (a direct call),
    /// or the caller forwarded no visitor (a background call), and the connection address is used.
    /// </para>
    /// <para>Internal so the selection is unit-testable via <c>InternalsVisibleTo</c>.</para>
    /// </remarks>
    internal static IPAddress? AnonymousClientAddress(HttpContext httpContext, RateLimitingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(settings);

        var connectionAddress = httpContext.Connection.RemoteIpAddress;
        if (!IsTrustedAnonymousCaller(httpContext, settings))
        {
            return connectionAddress;
        }

        var lastForwarded = string.Join(',', httpContext.Request.Headers[ForwardedForHeaderName].ToArray())
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();

        return lastForwarded is not null && IPEndPoint.TryParse(lastForwarded, out var visitor)
            ? visitor.Address
            : connectionAddress;
    }

    /// <summary>
    /// Whether the request presents <see cref="RateLimitingSettings.TrustedCallerSecret"/> in
    /// <see cref="RateLimitingSettings.TrustedCallerHeaderName"/>: exactly one header value, compared
    /// in constant time over UTF-8 bytes, as the gateway's trusted-caller check does. Always
    /// <see langword="false"/> when no secret is configured.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="settings">The bound rate-limiting settings.</param>
    /// <returns><see langword="true"/> for a proven trusted internal caller.</returns>
    /// <remarks>Internal so the check is unit-testable via <c>InternalsVisibleTo</c>.</remarks>
    internal static bool IsTrustedAnonymousCaller(HttpContext httpContext, RateLimitingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(settings.TrustedCallerSecret) || string.IsNullOrWhiteSpace(settings.TrustedCallerHeaderName))
        {
            return false;
        }

        var presented = httpContext.Request.Headers[settings.TrustedCallerHeaderName];
        return presented.Count == 1
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(presented[0] ?? string.Empty),
                Encoding.UTF8.GetBytes(settings.TrustedCallerSecret));
    }

    /// <summary>
    /// Whether an unauthenticated request targets one of the configured hub path prefixes
    /// (SEC-ADC-25).
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="settings">The bound rate-limiting settings.</param>
    /// <returns><see langword="true"/> when the anonymous request must be metered per client IP.</returns>
    /// <remarks>Internal so the path match is unit-testable via <c>InternalsVisibleTo</c>.</remarks>
    internal static bool IsAnonymousHubRequest(HttpContext httpContext, RateLimitingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(settings);

        var path = httpContext.Request.Path;

        return settings.HubPathPrefixes.Any(prefix =>
            !string.IsNullOrWhiteSpace(prefix)
            && path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
    }
}
