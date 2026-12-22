using System.ComponentModel.DataAnnotations;

namespace MMCA.Common.API.RateLimiting;

/// <summary>
/// Configuration for <c>AddCommonRateLimiting</c>, bound from the <c>RateLimiting</c> section.
/// Every property has the same default the parameterized overload of
/// <c>AddCommonRateLimiting</c> has always used, so the section is optional in
/// <c>appsettings.json</c> and a host that omits it keeps the previous behaviour exactly.
/// </summary>
/// <example>
/// <code>
/// "RateLimiting": {
///   "GlobalPermitLimit": 600,
///   "Algorithm": "SlidingWindow",
///   "SegmentsPerWindow": 6,
///   "Distributed": true
/// }
/// </code>
/// </example>
public sealed class RateLimitingSettings
{
    /// <summary>Configuration section name used for options binding.</summary>
    public static readonly string SectionName = "RateLimiting";

    /// <summary>Requests per minute per authenticated user for the always-on global limiter.</summary>
    [Range(1, 1_000_000)]
    public int GlobalPermitLimit { get; init; } = 300;

    /// <summary>
    /// Requests per minute per client IP for the <c>auth-ip</c> policy that throttles anonymous
    /// authentication attempts.
    /// </summary>
    [Range(1, 1_000_000)]
    public int AuthIpPermitLimit { get; init; } = 30;

    /// <summary>
    /// Requests per minute for the <c>mcp</c> policy on the MCP endpoint, per user (subject claim,
    /// then name), else per client IP, else one shared bucket. One tool call is one request, and a
    /// client also lists tools.
    /// </summary>
    [Range(1, 1_000_000)]
    public int McpPermitLimit { get; init; } = 60;

    /// <summary>
    /// The limiting algorithm for the in-memory partitions. Defaults to
    /// <see cref="RateLimitAlgorithm.FixedWindow"/>, which is what the framework has always used.
    /// </summary>
    public RateLimitAlgorithm Algorithm { get; init; } = RateLimitAlgorithm.FixedWindow;

    /// <summary>
    /// Number of segments the one-minute window is divided into when
    /// <see cref="Algorithm"/> is <see cref="RateLimitAlgorithm.SlidingWindow"/>. Ignored for
    /// <see cref="RateLimitAlgorithm.FixedWindow"/>. Higher values smooth the window further and
    /// cost one more counter per partition.
    /// </summary>
    [Range(1, 60)]
    public int SegmentsPerWindow { get; init; } = 4;

    /// <summary>
    /// Whether the global limiter, its anonymous and anonymous hub partitions, the <c>mcp</c> policy (and the per-tool
    /// MCP limit), the <c>wellknown</c> policy and the <c>auth-ip</c> policy should count against a
    /// shared Redis counter instead of per-instance
    /// memory, so a limit means the same thing behind a load balancer as it does on one node. Requires
    /// an <c>IConnectionMultiplexer</c> in the container; when none is registered the limiters silently
    /// fall back to the in-memory (per-instance) behaviour rather than failing startup. On a Redis
    /// fault <c>auth-ip</c>, <c>mcp</c> and the per-tool MCP limit count per instance until Redis recovers,
    /// while the others fail open.
    /// </summary>
    public bool Distributed { get; init; }

    /// <summary>
    /// Path prefixes that host a real-time hub. Anonymous traffic to these paths is metered per
    /// client IP in a window of its own, <see cref="AnonymousHubPermitLimit"/>, rather than
    /// <see cref="AnonymousPermitLimit"/> (SEC-ADC-25).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A hub gets its own anonymous window, metered even where <see cref="AnonymousPermitLimit"/> is
    /// off (a service behind a gateway). A gateway that
    /// bypasses <c>/hubs</c> at the edge (which ADR-024 requires, because the hub authenticates from
    /// a query-string token the edge cannot read) left <c>/hubs/*/negotiate</c> metered NOWHERE: an
    /// unauthenticated loop cost full middleware plus auth-reject CPU on every request with nothing
    /// counting it, unlike every other anonymous route, which the edge still limits.
    /// </para>
    /// <para>
    /// Authenticated hub traffic is unaffected: it already takes the per-user partition.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> HubPathPrefixes { get; init; } = ["/hubs"];

    /// <summary>
    /// Requests per minute per client IP for ANONYMOUS traffic to
    /// <see cref="HubPathPrefixes"/>. Generous, because one browser tab reconnecting behind a
    /// flaky network legitimately negotiates several times a minute.
    /// </summary>
    [Range(1, 1_000_000)]
    public int AnonymousHubPermitLimit { get; init; } = 60;

    /// <summary>
    /// Requests per minute per client IP for the <c>wellknown</c> policy that the JWKS
    /// (<c>/.well-known/jwks.json</c>) and OpenID discovery (<c>/.well-known/openid-configuration</c>)
    /// endpoints carry, whether the caller is anonymous or not. Generous, because validators cache
    /// both documents and a fleet of replicas behind one address refreshes them together. A caller
    /// with no resolvable client IP is not limited.
    /// </summary>
    [Range(1, 1_000_000)]
    public int WellKnownPermitLimit { get; init; } = 60;

    /// <summary>
    /// Requests per minute per client address for ANONYMOUS traffic in the global limiter, outside
    /// <see cref="HubPathPrefixes"/> (STRIDE-D-001). Default 300, generous enough for browsing;
    /// <see langword="null"/> or 0 turns it off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Set 0 on a service behind <c>MmcaGateway</c>.</b> The gateway already meters anonymous
    /// traffic per visitor at the edge, so a window here meters the same traffic a second time, and
    /// where <c>X-Forwarded-For</c> does not survive the internal hop it counts every visitor as one
    /// client.
    /// </para>
    /// <para>
    /// A host whose anonymous calls come from a server-rendered UI host keeps those per visitor by
    /// sharing <see cref="TrustedCallerSecret"/> with it. A Redis fault fails open for this window, as
    /// it does for the global window: it protects capacity, while the credential endpoints keep the
    /// <c>auth-ip</c> policy, which counts locally through an outage.
    /// </para>
    /// </remarks>
    [Range(0, 1_000_000)]
    public int? AnonymousPermitLimit { get; init; } = 300;

    /// <summary>
    /// The secret a trusted internal caller (a server-rendered UI host) presents in
    /// <see cref="TrustedCallerHeaderName"/>, so its anonymous calls count per visitor it forwards in
    /// <c>X-Forwarded-For</c> instead of all against its own address. Give this host the value the UI
    /// host has as <c>GatewayRateLimiting:TrustedCallerSecret</c> (its <c>AddTrustedCallerHeader</c>
    /// stamps the header on calls to <c>Api:ApiEndpoint</c>), from a secret store, never from source.
    /// </summary>
    /// <remarks>
    /// <see langword="null"/> (the default) trusts no caller, so <c>X-Forwarded-For</c> is never read
    /// beyond the forwarded-headers step. A request presenting any other value is an ordinary client.
    /// </remarks>
    public string? TrustedCallerSecret { get; init; }

    /// <summary>
    /// The header <see cref="TrustedCallerSecret"/> arrives in: <c>X-Internal-Caller-Key</c>, the
    /// header the UI host's <c>AddTrustedCallerHeader</c> and the gateway use by default.
    /// </summary>
    public string TrustedCallerHeaderName { get; init; } = "X-Internal-Caller-Key";
}
