using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Infrastructure.Configuration;
using MMCA.Common.RateLimiting;
using MMCA.Common.Shared.Auth;
using StackExchange.Redis;

namespace MMCA.Common.API.Startup;

public static partial class WebApplicationBuilderExtensions
{
    /// <summary>
    /// Named rate-limit policy throttling ANONYMOUS authentication attempts per client IP. Apply it
    /// with <c>[EnableRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyAuthIp)]</c> on
    /// login/register actions. It exists because the global limiter deliberately no-ops for
    /// anonymous traffic and per-account lockout is per-email, which leaves a password spray (one
    /// password, many emails) from a single source otherwise unthrottled.
    /// </summary>
    public const string RateLimitPolicyAuthIp = "auth-ip";

    /// <summary>
    /// Named rate-limit policy for the MCP endpoint (<c>MMCA.Common.Mcp</c>'s <c>MapCommonMcp</c>
    /// applies it). Partitioned by user id, else identity name, else client IP, else one shared
    /// bucket, so an anonymous caller of a public tool is metered too, unlike under the global
    /// limiter. Permit count:
    /// <see cref="RateLimitingSettings.McpPermitLimit"/>.
    /// </summary>
    public const string RateLimitPolicyMcp = "mcp";

    /// <summary>
    /// Named rate-limit policy for the public discovery documents: one fixed window per client IP,
    /// <see cref="RateLimitingSettings.WellKnownPermitLimit"/> requests per minute (default 60).
    /// <c>MapJwksEndpoint</c> and <c>MapOidcDiscoveryEndpoint</c> apply it, so a host that maps
    /// either one behind <c>UseRateLimiter</c> must register it through
    /// <c>AddCommonRateLimiting</c>. <c>MMCA.Common.Gateway</c> does not register this policy itself:
    /// a YARP gateway declares a policy of the same name under
    /// <c>MmcaGateway:RateLimiterPolicies:wellknown</c> (which <c>AddMmcaGateway</c> registers from
    /// configuration) and attaches it to its <c>/.well-known</c> routes with
    /// <c>"RateLimiterPolicy": "wellknown"</c>. The global limiter still exempts these paths; this
    /// policy is what bounds them.
    /// </summary>
    public const string RateLimitPolicyWellKnown = "wellknown";

    /// <summary>True for traffic that must bypass rate limiting: health/liveness probes, every
    /// <c>/.well-known</c> document (JWKS, OIDC discovery, app association), and gRPC inter-service
    /// calls, all legitimately high-frequency.</summary>
    /// <remarks>
    /// <para>
    /// The gRPC arm is keyed on the ROUTED ENDPOINT, never on the request's <c>Content-Type</c>
    /// (SEC-Common-44). A header is caller-supplied and unverifiable: stamping
    /// <c>Content-Type: application/grpc</c> on ordinary requests would hand any authenticated
    /// account the no-limiter partition and switch off its per-user cap entirely. Endpoint metadata
    /// is produced by routing from the server's own <c>MapGrpcService</c> registrations, so it
    /// cannot be forged. This predicate runs from the rate-limiting middleware, which sits AFTER
    /// <c>UseRouting</c> (see <c>MiddlewarePipelineBuilder</c>), so the endpoint is already resolved.
    /// </para>
    /// <para>
    /// Internal (not private) so the partition/exemption logic is unit-testable via
    /// <c>InternalsVisibleTo</c> rather than only through a full request flood.
    /// </para>
    /// </remarks>
    internal static bool IsRateLimitBypassed(HttpContext httpContext) =>
        httpContext.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)
        || httpContext.Request.Path.StartsWithSegments("/alive", StringComparison.OrdinalIgnoreCase)
        || httpContext.Request.Path.StartsWithSegments("/.well-known", StringComparison.OrdinalIgnoreCase)
        || IsGrpcEndpoint(httpContext);

    /// <summary>
    /// The partition an UNAUTHENTICATED request counts against: none, except on a real-time hub
    /// path, where it is metered per client IP (SEC-ADC-25).
    /// </summary>
    /// <remarks>
    /// Anonymous traffic is exempt everywhere else on purpose: public reads are output-cached and
    /// server-rendered Blazor traffic shares one host IP. A gateway that bypasses <c>/hubs</c> at the
    /// edge (ADR-024 requires it, because the hub authenticates from a query-string token the edge
    /// cannot read) left an anonymous negotiate flood metered nowhere at all.
    /// </remarks>
    private static RateLimitPartition<string> AnonymousPartition(HttpContext httpContext, RateLimitingSettings settings) =>
        IsAnonymousHubRequest(httpContext, settings)
            ? CreateLimitedPartition(
                httpContext,
                partitionKey: ClientAddressKey.For(httpContext.Connection.RemoteIpAddress) ?? "anonymous-hub",
                redisScope: "hub",
                permitLimit: settings.AnonymousHubPermitLimit,
                queueLimit: 0,
                settings,
                countLocallyOnRedisFault: false)
            : RateLimitPartition.GetNoLimiter("__anonymous");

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

    /// <summary>
    /// The namespace every metadata type Grpc.AspNetCore.Server attaches to a mapped gRPC method
    /// lives in. Matched by name so MMCA.Common.API needs no package reference on the gRPC server
    /// stack, which only the extracted service hosts take.
    /// </summary>
    private const string GrpcServerMetadataNamespace = "Grpc.AspNetCore.Server";

    /// <summary>
    /// Whether the request routed to a mapped gRPC method.
    /// </summary>
    /// <param name="httpContext">The request, after routing.</param>
    /// <returns><see langword="true"/> only for an endpoint the server itself mapped as gRPC.</returns>
    /// <remarks>Internal so the metadata match is unit-testable.</remarks>
    internal static bool IsGrpcEndpoint(HttpContext httpContext)
    {
        var endpoint = httpContext.GetEndpoint();
        if (endpoint is null)
        {
            return false;
        }

        foreach (var metadata in endpoint.Metadata)
        {
            var metadataNamespace = metadata?.GetType().Namespace;
            if (metadataNamespace is not null
                && metadataNamespace.StartsWith(GrpcServerMetadataNamespace, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Global rate-limit partition: bypasses infrastructure traffic and anonymous requests
    /// (except an anonymous hub request, metered per client IP), and limits authenticated callers
    /// per user (subject claim, then name, then IP). The subject claim leads
    /// because it is unique per account; the name claim carries the full name, which two users can share.</summary>
    /// <remarks>Internal (not private) so the partition-key selection is unit-testable via
    /// <c>InternalsVisibleTo</c>.</remarks>
    internal static RateLimitPartition<string> GlobalRateLimitPartition(HttpContext httpContext, int globalPermitLimit) =>
        GlobalRateLimitPartition(httpContext, new RateLimitingSettings { GlobalPermitLimit = globalPermitLimit });

    /// <summary>Global rate-limit partition, configured from <see cref="RateLimitingSettings"/>:
    /// same exemptions and same partition keys as the permit-count overload, with the algorithm and
    /// the distributed-counter choice taken from settings.</summary>
    /// <remarks>Internal (not private) so the partition-key selection is unit-testable via
    /// <c>InternalsVisibleTo</c>.</remarks>
    internal static RateLimitPartition<string> GlobalRateLimitPartition(HttpContext httpContext, RateLimitingSettings settings)
    {
        if (IsRateLimitBypassed(httpContext))
        {
            return RateLimitPartition.GetNoLimiter("__infra");
        }

        if (httpContext.User?.Identity?.IsAuthenticated != true)
        {
            return AnonymousPartition(httpContext, settings);
        }

        var partitionKey = httpContext.User.FindUserIdValue()
            ?? httpContext.User.Identity.Name
            ?? ClientAddressKey.For(httpContext.Connection.RemoteIpAddress)
            ?? "authenticated";

        return CreateLimitedPartition(
            httpContext,
            partitionKey,
            redisScope: "global",
            permitLimit: settings.GlobalPermitLimit,
            queueLimit: 0,
            settings,
            countLocallyOnRedisFault: false);
    }

    /// <summary>
    /// Partition selector for <see cref="RateLimitPolicyMcp"/>: one bucket per caller as
    /// <see cref="McpCallerKey"/> keys it (subject claim, then name, then client IP, then one shared
    /// unattributable bucket), the key the per-tool limit in <c>MMCA.Common.Mcp</c> uses too.
    /// </summary>
    /// <remarks>
    /// An unattributable caller (null IP: an in-process host) is limited in one shared bucket rather
    /// than waved through, so the endpoint and the per-tool limit agree on who a caller is and
    /// neither fails open. A Redis fault counts in this process for the outage, as the
    /// <c>auth-ip</c> policy does: an MCP call can drive a paid model or an expensive tool, so a
    /// limit switched off for an outage's length is a cost and capacity risk, not only a lost
    /// request. Internal so the key selection is unit-testable via <c>InternalsVisibleTo</c>.
    /// </remarks>
    internal static RateLimitPartition<string> McpRateLimitPartition(HttpContext httpContext, RateLimitingSettings settings) =>
        CreateLimitedPartition(
            httpContext,
            McpCallerKey.For(httpContext.User, httpContext.Connection.RemoteIpAddress),
            redisScope: "mcp",
            permitLimit: settings.McpPermitLimit,
            queueLimit: 0,
            settings,
            countLocallyOnRedisFault: true);

    /// <summary>
    /// The namespace that qualifies a distributed rate-limit key: the configured
    /// <c>Cache:KeyPrefix</c> without its trailing colon when one is set, else the application
    /// namespace (<see cref="ApplicationNamespace"/>), exactly as the distributed cache resolves its
    /// own prefix.
    /// </summary>
    private static string RateLimitKeyNamespace(IServiceProvider services)
    {
        var configured = services.GetService<IOptions<CacheKeyPrefixOptions>>()?.Value.KeyPrefix;
        return string.IsNullOrEmpty(configured)
            ? ApplicationNamespace.Resolve(services.GetService<IConfiguration>(), services.GetService<IHostEnvironment>())
            : configured.TrimEnd(':');
    }

    /// <summary>
    /// Builds one limited partition for <paramref name="partitionKey"/> from the request's services;
    /// see the <see cref="IServiceProvider"/> overload.
    /// </summary>
    private static RateLimitPartition<string> CreateLimitedPartition(
        HttpContext httpContext,
        string partitionKey,
        string redisScope,
        int permitLimit,
        int queueLimit,
        RateLimitingSettings settings,
        bool countLocallyOnRedisFault)
    {
        // RequestServices is declared non-nullable but is genuinely null outside a request
        // pipeline (a bare DefaultHttpContext in a unit test), so it is read through a nullable
        // local rather than dereferenced.
        IServiceProvider? requestServices = httpContext.RequestServices;
        return CreateLimitedPartition(
            requestServices,
            partitionKey,
            redisScope,
            permitLimit,
            queueLimit,
            settings,
            countLocallyOnRedisFault);
    }

    /// <summary>
    /// Builds one limited partition for <paramref name="partitionKey"/>, choosing between the
    /// shared Redis counter and the in-memory fixed or sliding window.
    /// </summary>
    /// <remarks>
    /// Internal so <c>MMCA.Common.Mcp</c> routes its per-tool limit through the same choice as the
    /// endpoint-wide <c>mcp</c> policy: with <see cref="RateLimitingSettings.Distributed"/> and a
    /// registered Redis client every replica counts one caller's calls to one tool against one
    /// shared allowance.
    /// </remarks>
    /// <param name="services">The services the Redis client, logger and key namespace resolve from; <see langword="null"/> means in memory.</param>
    /// <param name="partitionKey">The partition key, unchanged from what the caller computed.</param>
    /// <param name="redisScope">
    /// Prefix applied to the Redis key only, so two limiters keyed on the same user or IP never share
    /// a counter while both keep their original partition keys.
    /// </param>
    /// <param name="permitLimit">Permits per one-minute window for this partition.</param>
    /// <param name="queueLimit">Queued requests allowed once the partition is saturated.</param>
    /// <param name="settings">The bound rate-limiting settings.</param>
    /// <param name="countLocallyOnRedisFault">
    /// What a Redis fault does to a partition on the shared counter. False fails open (the request is
    /// permitted, capacity protection never rejects a healthy request); true counts in this process
    /// for the outage, which the <c>auth-ip</c> policy takes because a login throttle that fails open
    /// for an outage's length is a worse trade than one that stays local, and the <c>mcp</c> policy
    /// and per-tool limit take because an MCP call can be expensive.
    /// </param>
    /// <returns>The partition.</returns>
    internal static RateLimitPartition<string> CreateLimitedPartition(
        IServiceProvider? services,
        string partitionKey,
        string redisScope,
        int permitLimit,
        int queueLimit,
        RateLimitingSettings settings,
        bool countLocallyOnRedisFault)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Distributed)
        {
            var connection = services?.GetService<IConnectionMultiplexer>();

            if (connection is not null)
            {
                var logger = (ILogger?)services?.GetService<ILogger<RedisFixedWindowRateLimiter>>()
                    ?? NullLogger<RedisFixedWindowRateLimiter>.Instance;

                // The application namespace keeps two MMCA apps on one Redis from sharing counters,
                // under the same rule the distributed cache keys follow (SEC-Common-53). Resolved in
                // the factory, which runs once per partition, not on every request.
                return RateLimitPartition.Get(
                    partitionKey,
                    key => new RedisFixedWindowRateLimiter(
                        connection,
                        $"{RateLimitKeyNamespace(services!)}:{redisScope}:{key}",
                        permitLimit,
                        logger,
                        timeProvider: null,
                        countLocallyOnRedisFault));
            }

            // No multiplexer registered: fall through to the in-memory limiters rather than failing
            // startup, so a host that turns the flag on before wiring Redis degrades to
            // per-instance limits instead of losing rate limiting altogether.
        }

        if (settings.Algorithm == RateLimitAlgorithm.SlidingWindow)
        {
            return RateLimitPartition.GetSlidingWindowLimiter(partitionKey, _ => new SlidingWindowRateLimiterOptions
            {
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = settings.SegmentsPerWindow,
                PermitLimit = permitLimit,
                QueueLimit = queueLimit,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            });
        }

        // Not RateLimitPartition.GetFixedWindowLimiter: the framework limiter's Retry-After is always the
        // whole window, so the wrapper reports the time actually left in it.
        return RateLimitPartition.Get(partitionKey, _ => new RemainingWindowFixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            Window = TimeSpan.FromMinutes(1),
            PermitLimit = permitLimit,
            QueueLimit = queueLimit,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        }));
    }

    /// <summary>
    /// Partition selector for <see cref="RateLimitPolicyAuthIp"/>: a fixed window keyed on the
    /// client IP, or no limiter at all when the IP is unattributable.
    /// </summary>
    /// <remarks>
    /// Internal (not private) for the same reason as
    /// <see cref="GlobalRateLimitPartition(HttpContext, int)"/>: the
    /// load-bearing decision (fail open on a null IP rather than collapsing every such request into
    /// one shared bucket, which would throttle the in-process TestServer and the integration tier to
    /// a standstill) is worth asserting directly rather than only through a request flood.
    /// </remarks>
    internal static RateLimitPartition<string> AuthIpRateLimitPartition(HttpContext httpContext, int authIpPermitLimit) =>
        AuthIpRateLimitPartition(httpContext, new RateLimitingSettings { AuthIpPermitLimit = authIpPermitLimit });

    /// <summary>
    /// Partition selector for <see cref="RateLimitPolicyAuthIp"/>, configured from
    /// <see cref="RateLimitingSettings"/>. With <see cref="RateLimitingSettings.Distributed"/> and a
    /// registered Redis client every instance counts one IP against one shared allowance, so an IP
    /// gets the same allowance however many replicas serve it; a Redis fault falls back to a per-instance
    /// count rather than failing open (see the <c>countLocallyOnRedisFault</c> note on the partition
    /// factory). Without them it is the in-memory limiter of the configured algorithm.
    /// </summary>
    /// <remarks>Internal (not private) for the same reason as the permit-count overload.</remarks>
    internal static RateLimitPartition<string> AuthIpRateLimitPartition(HttpContext httpContext, RateLimitingSettings settings)
    {
        // The shared key (IPv6 /64, IPv4-mapped unmapped), so rotating inside one /64 is one client.
        var clientIp = ClientAddressKey.For(httpContext.Connection.RemoteIpAddress);

        return clientIp is null
            ? RateLimitPartition.GetNoLimiter("__unknown-ip")
            : CreateLimitedPartition(
                httpContext,
                clientIp,
                redisScope: "auth-ip",
                permitLimit: settings.AuthIpPermitLimit,
                queueLimit: 0,
                settings,
                countLocallyOnRedisFault: true);
    }

    /// <summary>
    /// Partition selector for <see cref="RateLimitPolicyWellKnown"/>: one window per client IP
    /// (the shared <see cref="ClientAddressKey"/>), or no limiter when the IP is unattributable,
    /// the same fail-open choice the <c>auth-ip</c> policy makes for an in-process host.
    /// </summary>
    /// <remarks>Internal so the key selection is unit-testable via <c>InternalsVisibleTo</c>.</remarks>
    internal static RateLimitPartition<string> WellKnownRateLimitPartition(HttpContext httpContext, RateLimitingSettings settings)
    {
        var clientIp = ClientAddressKey.For(httpContext.Connection.RemoteIpAddress);

        return clientIp is null
            ? RateLimitPartition.GetNoLimiter("__unknown-ip")
            : CreateLimitedPartition(
                httpContext,
                clientIp,
                redisScope: "wellknown",
                permitLimit: settings.WellKnownPermitLimit,
                queueLimit: 0,
                settings,
                countLocallyOnRedisFault: false);
    }

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers rate limiting. A <b>global</b> limiter (active on every request through
        /// <c>UseRateLimiter</c>) rejects with <c>429</c> over <paramref name="globalPermitLimit"/>
        /// requests/minute <b>per authenticated user</b>. It deliberately does <b>not</b> limit
        /// anonymous traffic — public endpoints are output-cached, login brute-force is handled by
        /// the login-protection service, and anonymous server-rendered (Blazor Server) traffic shares
        /// the UI host's IP, so an IP partition would throttle legitimate public browsing at scale.
        /// The one exception is an anonymous request to a real-time hub path, metered per client IP
        /// (<see cref="RateLimitingSettings.HubPathPrefixes"/>, <see cref="RateLimitingSettings.AnonymousHubPermitLimit"/>).
        /// Health/liveness (<c>/health</c>, <c>/alive</c>), every <c>/.well-known/*</c> document (JWKS,
        /// OIDC discovery, app association) and
        /// gRPC inter-service traffic (a routed gRPC endpoint, not a <c>Content-Type</c> header) are
        /// bypassed, since they legitimately run at high frequency. Three named policies are registered too:
        /// <see cref="RateLimitPolicyAuthIp"/> (the per-IP anonymous-authentication throttle described on
        /// <paramref name="authIpPermitLimit"/>), for opt-in <c>[EnableRateLimiting]</c> use, and
        /// <see cref="RateLimitPolicyMcp"/> and <see cref="RateLimitPolicyWellKnown"/>, which the MCP, JWKS
        /// and OIDC discovery endpoints require themselves.
        /// <para>
        /// This overload keeps every other knob at its default. To reach the sliding-window
        /// algorithm or the shared Redis counter, use the <see cref="IConfiguration"/> overload and
        /// a <c>RateLimiting</c> configuration section (<see cref="RateLimitingSettings"/>).
        /// </para>
        /// </summary>
        /// <param name="globalPermitLimit">Requests per minute per authenticated user for the always-on global limiter.</param>
        /// <param name="authIpPermitLimit">
        /// Requests per minute per client IP for the <see cref="RateLimitPolicyAuthIp"/> policy.
        /// Default 30 rather than a tighter 10 on purpose: Blazor Server interactive circuits issue
        /// the login HTTP call SERVER-side, so every Server-circuit user shares the UI host's IP. A
        /// login burst (and a sequential E2E gate) must fit inside the window, while a spray still
        /// drops from unlimited to roughly 43K attempts/day/IP with per-account lockout intact on
        /// top. Tighten toward 10 only once real client IPs are forwarded end to end.
        /// </param>
        public IServiceCollection AddCommonRateLimiting(int globalPermitLimit = 300, int authIpPermitLimit = 30) =>
            services.AddCommonRateLimiting(new RateLimitingSettings
            {
                GlobalPermitLimit = globalPermitLimit,
                AuthIpPermitLimit = authIpPermitLimit,
            });

        /// <summary>
        /// Registers rate limiting from the <c>RateLimiting</c> configuration section. Equivalent to
        /// the permit-count overload when the section is absent, and the only way to reach the
        /// sliding-window algorithm and the shared Redis counter
        /// (<see cref="RateLimitingSettings.Algorithm"/>, <see cref="RateLimitingSettings.Distributed"/>).
        /// </summary>
        /// <param name="configuration">The application configuration.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddCommonRateLimiting(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            // Validated like the gateway sibling: a [Range] violation fails at startup instead of
            // building a limiter that throws on every authenticated request.
            var section = configuration.GetSection(RateLimitingSettings.SectionName);
            services.AddOptions<RateLimitingSettings>().Bind(section).ValidateDataAnnotations().ValidateOnStart();

            var settings = section.Get<RateLimitingSettings>() ?? new RateLimitingSettings();

            return services.AddCommonRateLimiting(settings);
        }

        /// <summary>
        /// Registers rate limiting from an already-built <see cref="RateLimitingSettings"/>. The
        /// policy names (<see cref="RateLimitPolicyAuthIp"/>, <see cref="RateLimitPolicyMcp"/>,
        /// <see cref="RateLimitPolicyWellKnown"/>), the
        /// bypass list and every partition key are identical whatever the settings say; only the
        /// permit counts, the algorithm and the counter's location change.
        /// </summary>
        /// <param name="settings">The rate-limiting settings.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddCommonRateLimiting(RateLimitingSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

            // The same settings instance the policies below close over, for the per-tool MCP limit,
            // which is not an HTTP policy but must count where the mcp policy counts.
            services.TryAddSingleton(new RegisteredRateLimitingSettings(settings));

            return services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

                // Tell the refused caller when its window resets. The fixed-window and Redis limiters
                // carry the hint, as does the sliding-window limiter on .NET 11; a lease without one (a
                // concurrency rejection, or a sliding-window one on .NET 10, whose lease lists
                // RETRY_AFTER among its metadata names but returns no value for it) sends no header.
                options.OnRejected = RetryAfterRejection.WithRetryAfterHeader(options.OnRejected);

                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
                    httpContext => GlobalRateLimitPartition(httpContext, settings));

                // The MCP endpoint's policy, registered here so a host that maps
                // MapCommonMcp needs no second rate-limiting call. Inert until an endpoint names it.
                options.AddPolicy(RateLimitPolicyMcp, httpContext => McpRateLimitPartition(httpContext, settings));

                // Per-IP anonymous authentication throttle. Client IP is taken from
                // Connection.RemoteIpAddress, which the shared pipeline has already resolved from
                // X-Forwarded-For (UseForwardedHeaders runs before UseRateLimiter), the same
                // canonical source the global partition uses. A null RemoteIpAddress (in-process
                // TestServer, integration tests) is NOT limited, mirroring the global limiter's
                // fail-open posture for unattributable traffic. Endpoints opt in with
                // [EnableRateLimiting(RateLimitPolicyAuthIp)], so health, JWKS and gRPC are
                // untouched.
                options.AddPolicy(
                    RateLimitPolicyAuthIp,
                    httpContext => AuthIpRateLimitPartition(httpContext, settings));

                // Per-IP window for the JWKS and OIDC discovery documents, which the endpoints
                // themselves name, so it applies even though the global limiter bypasses /.well-known.
                options.AddPolicy(
                    RateLimitPolicyWellKnown,
                    httpContext => WellKnownRateLimitPartition(httpContext, settings));
            });
        }
    }

    /// <summary>
    /// The settings <c>AddCommonRateLimiting</c> registered its policies with, resolvable by a limiter
    /// that is not an HTTP policy (the per-tool limit in <c>MMCA.Common.Mcp</c>). Absent when the
    /// host never called <c>AddCommonRateLimiting</c>.
    /// </summary>
    /// <param name="Settings">The registered settings.</param>
    internal sealed record RegisteredRateLimitingSettings(RateLimitingSettings Settings);
}
