using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.RateLimiting;

namespace MMCA.Common.Gateway.RateLimiting;

/// <summary>
/// Registers the NAMED rate-limiter policies a YARP route references through its own
/// <c>RateLimiterPolicy</c> property (<c>"RateLimiterPolicy": "auth-tight"</c>). YARP already knows
/// how to attach a named policy to a route; what it cannot do is create one, and hand-writing an
/// <c>AddPolicy</c> block per gateway is exactly the duplication this package exists to remove.
/// <para>
/// These are ADDITIVE to any global limiter the host installs (for example
/// <c>MMCA.Common.Aspire.Gateway.AddGatewayRateLimiting</c>, which assigns
/// <c>RateLimiterOptions.GlobalLimiter</c>). ASP.NET Core evaluates the global limiter and the
/// route's named policy independently, so a request must satisfy both. Nothing here overwrites the
/// global limiter, and the two packages stay independent of each other.
/// </para>
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with extension(T) blocks, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class GatewayRoutePolicyExtensions
{
    /// <summary>
    /// The <see cref="HttpContext.Items"/> key the edge limiter of <c>MMCA.Common.Aspire</c>
    /// (<c>AddGatewayRateLimiting</c>) stamps with <see langword="true"/> once a request has proven
    /// the trusted-internal-caller secret. The two packages do not reference each other, so the
    /// literal is repeated there; the edge limiter is the global limiter and runs before the
    /// route policy in the same middleware, so the stamp is present by the time
    /// <see cref="Partition"/> runs. A host without the edge limiter never stamps it, and every
    /// request is then limited exactly as before.
    /// </summary>
    internal const string TrustedInternalCallerItemKey = "MMCA.Common.Gateway.TrustedInternalCaller";

    /// <summary>
    /// The <see cref="HttpContext.Items"/> key the edge limiter of <c>MMCA.Common.Aspire</c> stamps
    /// with the forwarded visitor's <see cref="IPAddress"/> when it meters a trusted internal caller
    /// per visitor (the literal is repeated there, as above). When present, <see cref="Partition"/>
    /// keys on that address instead of the connecting one, so the visitor's requests through a
    /// server-rendered UI host and its direct requests share one window.
    /// </summary>
    internal const string TrustedCallerVisitorIpItemKey = "MMCA.Common.Gateway.TrustedCallerVisitorIp";

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers one named fixed-window policy per entry in
        /// <see cref="GatewaySettings.RateLimiterPolicies"/>. A blank name is skipped; an
        /// out-of-range value throws here, at registration, rather than at the first throttled
        /// request (ADR-070 fail-fast).
        /// </summary>
        /// <param name="settings">The bound gateway settings.</param>
        /// <returns>The same service collection for chaining.</returns>
        public IServiceCollection AddGatewayRoutePolicies(GatewaySettings settings)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(settings);

            if (settings.RateLimiterPolicies.Count == 0)
            {
                return services;
            }

            foreach (var policy in settings.RateLimiterPolicies.Values)
            {
                Validator.ValidateObject(policy, new ValidationContext(policy), validateAllProperties: true);
            }

            return services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

                // OnRejected is one shared slot on RateLimiterOptions, so the edge limiter in
                // MMCA.Common.Aspire installs the same header writer; each chains the one before it.
                options.OnRejected = RetryAfterRejection.WithRetryAfterHeader(options.OnRejected);

                foreach (var (name, policy) in settings.RateLimiterPolicies)
                {
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var captured = policy;
                    options.AddPolicy<string>(name, httpContext => Partition(httpContext, captured));
                }
            });
        }
    }

    /// <summary>
    /// The partition one request falls into under <paramref name="policy"/>: a fixed window keyed by
    /// the policy's partition choice, or no limiter at all when a per-IP policy cannot resolve the
    /// caller's address or the edge limiter has exempted the request as a trusted internal caller
    /// (the same exemption the edge limiter grants; a server-rendered UI's sign-ins all leave from
    /// one address and would otherwise share one per-IP bucket). A trusted caller the edge limiter
    /// meters per visitor is keyed on that visitor's address.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="policy">The named policy's settings.</param>
    /// <param name="timeProvider">
    /// Clock for the window's remaining-time hint; <see langword="null"/> (production) is the system clock.
    /// </param>
    /// <returns>The partition this request counts against.</returns>
    /// <remarks>Internal (not private) so the partition-key selection is unit-testable.</remarks>
    internal static RateLimitPartition<string> Partition(
        HttpContext httpContext,
        GatewayRoutePolicySettings policy,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(policy);

        IPAddress? clientIp;
        if (httpContext.Items.TryGetValue(TrustedCallerVisitorIpItemKey, out var visitor) && visitor is IPAddress visitorIp)
        {
            // A trusted caller metered per visitor: the same key the visitor's own request takes.
            clientIp = visitorIp;
        }
        else if (httpContext.Items.TryGetValue(TrustedInternalCallerItemKey, out var trusted) && trusted is true)
        {
            return RateLimitPartition.GetNoLimiter(GatewayRoutePolicySettings.GlobalPartitionKey);
        }
        else
        {
            clientIp = httpContext.Connection.RemoteIpAddress;
        }

        var key = policy.PartitionKey(clientIp);

        // Not RateLimitPartition.GetFixedWindowLimiter: the framework limiter's Retry-After is always the
        // whole window, so the wrapper reports the time actually left in it. AutoReplenishment is off
        // (the wrapper forces it): the middleware's partitioned endpoint limiter replenishes every
        // partition on its own timer, which GetFixedWindowLimiter already relied on by turning the
        // flag off itself.
        return key is null
            ? RateLimitPartition.GetNoLimiter(GatewayRoutePolicySettings.GlobalPartitionKey)
            : RateLimitPartition.Get(key, _ => new RemainingWindowFixedWindowRateLimiter(
                new FixedWindowRateLimiterOptions
                {
                    PermitLimit = policy.PermitLimit,
                    Window = TimeSpan.FromSeconds(policy.WindowSeconds),
                    QueueLimit = policy.QueueLimit,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    AutoReplenishment = false,
                },
                timeProvider));
    }
}
