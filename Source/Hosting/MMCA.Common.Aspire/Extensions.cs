using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using MMCA.Common.Aspire.Integrations;
using MMCA.Common.Aspire.Logging;
using MMCA.Common.Aspire.Warmup;
using MMCA.Common.Shared.Http;
using MMCA.Common.Shared.Resilience;

namespace MMCA.Common.Aspire;

/// <summary>
/// Shared service defaults applied to every project in the Aspire application model.
/// Configures OpenTelemetry, health checks, service discovery, and HTTP resilience
/// policies so that individual projects do not need to repeat this setup.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with multiple extension(T) blocks in one static class, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static partial class Extensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        /// <summary>
        /// Registers all service defaults: OpenTelemetry, health checks, service discovery,
        /// HTTP client resilience (Polly), Kestrel with no <c>Server</c> response header, and log
        /// redaction of classified values. Call this early in <c>Program.cs</c> before
        /// adding module-specific services.
        /// </summary>
        /// <remarks>
        /// Log redaction erases every classified tag value (a <c>[Pii]</c> property of an object logged
        /// with <c>[LogProperties]</c>, or a parameter carrying a classification attribute) before any
        /// logging provider writes it. It covers source-generated logging only (<c>[LoggerMessage]</c>
        /// compiled by the extended generator in <c>Microsoft.Extensions.Telemetry.Abstractions</c>);
        /// ad-hoc <c>Log*</c> calls, destructuring and interpolated message strings are not
        /// classified and are written as they are.
        /// </remarks>
        /// <returns>The same builder instance for chaining.</returns>
        public TBuilder AddServiceDefaults()
        {
            builder.ConfigureOpenTelemetry();

            // Classified log values (a [Pii] member logged through a source-generated logger) are
            // erased before any provider writes them. Source-generated logging only: an ad-hoc
            // Log* call, destructuring or an interpolated message is not classified.
            builder.AddClassifiedLogRedaction();
            builder.AddDefaultHealthChecks();
            builder.AddWarmupReadiness();
            builder.Services.AddServiceDiscovery();

            // No Server response header on any host: it names the server family to a scanner and
            // carries nothing a client needs.
            builder.Services.Configure<KestrelServerOptions>(static kestrel => kestrel.AddServerHeader = false);

            // Startup tripwire for vendor integrations the configuration asks for but no adapter
            // call registered (an Application Insights connection string with no exporter, a vault
            // URI with no configuration source, a key-ring blob with no DataProtection sink). Runs
            // with the other ValidateOnStart validators, before any hosted service starts.
            builder.Services.AddOptions<HostIntegrationTripwireOptions>().ValidateOnStart();
            builder.Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<HostIntegrationTripwireOptions>, HostIntegrationTripwire>());

            // HttpClient defaults applied via ConfigureHttpClientDefaults — affects every
            // HttpClient registered downstream (typed clients, named clients). The YARP forwarder
            // is not one of them: it builds its clients through its own forwarder client factory.
            builder.Services.ConfigureHttpClientDefaults(http =>
            {
                // Polly resilience pipeline (values from HttpResilienceDefaults; the gRPC typed
                // clients in MMCA.Common.Grpc share only the retry budget and the breaker window):
                //   - 30s per-attempt timeout
                //   - Circuit breaker sampled over 60s
                //   - 90s total request timeout (including retries)
                //   - ONE retry per hop: the UI service base classes own user-facing retries.
                //     Stacking full retry budgets at every hop multiplies load during a backend
                //     brownout (full budgets at both layers would mean up to 4 outer x 4 inner = 16
                //     gateway hits per action).
                http.AddStandardResilienceHandler(options =>
                {
                    options.AttemptTimeout.Timeout = HttpResilienceDefaults.AttemptTimeout;
                    options.CircuitBreaker.SamplingDuration = HttpResilienceDefaults.CircuitBreakerSamplingDuration;
                    options.TotalRequestTimeout.Timeout = HttpResilienceDefaults.TotalRequestTimeout;
                    options.Retry.MaxRetryAttempts = HttpResilienceDefaults.MaxRetryAttempts;

                    // Never replay a POST or PATCH: an attempt that timed out may still be running
                    // server-side, and most hops carry no idempotency key (a server-to-server call
                    // never does; the UI's "APIClient" carries one only where a UI service mints it for a
                    // write it may resend: in the framework, EntityServiceBase creates and updates,
                    // ChildEntityServiceBase joins and the push-notification send, plus whatever app
                    // services add; the UI service base classes own that replay). GET, PUT,
                    // DELETE and the other idempotent verbs keep their one retry, which is why this
                    // names the two verbs rather than using DisableForUnsafeHttpMethods (that helper
                    // also switches the retry off for PUT and DELETE).
                    options.Retry.DisableFor(HttpMethod.Post, HttpMethod.Patch);

                    // ShouldRetryAfterHeader (on by default) makes the retry wait out a 429's
                    // Retry-After, which a rate limiter sets to the rest of its window: up to a minute
                    // holding the request. A 429 asking for more than MaxRetryAfterWait is not retried
                    // here, matching the UI service base classes, so a refused action is one request.
                    // A 500 marked as a commit with an unknown outcome is never retried either (a PUT
                    // or DELETE would otherwise run again against a write that may be durable; see
                    // CommitOutcomeUnknown).
                    var shouldHandle = options.Retry.ShouldHandle;
                    options.Retry.ShouldHandle = args =>
                        RetryAfterHeader.ExceedsRetryBudget(args.Outcome.Result, TimeProvider.System)
                        || args.Outcome.Result is { } response && CommitOutcomeUnknown.Is(response)
                            ? ValueTask.FromResult(false)
                            : shouldHandle(args);
                });
                http.AddServiceDiscovery();

                // SocketsHttpHandler tuned to survive long idle periods on ACA Consumption plan:
                //   - PooledConnectionLifetime: recycle connections every 10 min so DNS changes
                //     (e.g., ACA replica rollover) are picked up without app restart.
                //   - PooledConnectionIdleTimeout: keep idle connections in the pool for 5 min so
                //     low-traffic inter-service calls don't pay TCP+TLS handshake every time.
                //   - KeepAlivePingDelay/Timeout with KeepAlivePingPolicy.WithActiveRequests: HTTP/2
                //     PING frames every 60s, sent ONLY while the connection has a request in flight,
                //     so a peer that dies during a long call or stream is detected within the ping
                //     timeout. An idle connection is never pinged: it sends nothing at all, which is
                //     what keeps an idle replica on idle-vCPU billing (~8x cheaper than active), and
                //     PooledConnectionIdleTimeout alone decides how long it stays pooled.
                //   - EnableMultipleHttp2Connections: HTTP/2 connections are multiplexed but a
                //     single connection can become a bottleneck; allow new ones when needed.
                http.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    PooledConnectionLifetime = HttpResilienceDefaults.PooledConnectionLifetime,
                    PooledConnectionIdleTimeout = HttpResilienceDefaults.PooledConnectionIdleTimeout,
                    KeepAlivePingDelay = HttpResilienceDefaults.KeepAlivePingDelay,
                    KeepAlivePingTimeout = HttpResilienceDefaults.KeepAlivePingTimeout,
                    KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
                    EnableMultipleHttp2Connections = true,
                });
            });

            return builder;
        }

        /// <summary>
        /// Registers the warm-up infrastructure: a singleton <see cref="WarmupReadinessGate"/>,
        /// the <see cref="WarmupHostedService"/> background runner, the
        /// <see cref="WarmupReadinessHealthCheck"/> tagged <c>ready</c>, and the built-in
        /// <see cref="OpenIdConnectMetadataWarmupTask"/> that pre-fetches the OIDC discovery
        /// document for the configured <c>Authentication:JwtBearer:Authority</c>. Additional tasks can be registered
        /// with <c>AddWarmupTask&lt;T&gt;()</c>.
        /// </summary>
        /// <returns>The same builder instance for chaining.</returns>
        public TBuilder AddWarmupReadiness()
        {
            builder.Services.AddSingleton<WarmupReadinessGate>();
            builder.Services.AddHostedService<WarmupHostedService>();

            builder.Services.AddSingleton<IWarmupTask, OpenIdConnectMetadataWarmupTask>();

            builder.Services.AddHealthChecks()
                .AddCheck<WarmupReadinessHealthCheck>("warmup", tags: [HealthCheckTags.Ready]);

            return builder;
        }
    }

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers a custom <see cref="IWarmupTask"/> implementation that will run once at host
        /// startup alongside the built-in tasks. Use for service-specific pre-fetches (output cache,
        /// reference data, etc.).
        /// </summary>
        /// <typeparam name="TTask">The warm-up task implementation type.</typeparam>
        /// <returns>The same service collection for chaining.</returns>
        public IServiceCollection AddWarmupTask<TTask>()
            where TTask : class, IWarmupTask
        {
            services.AddSingleton<IWarmupTask, TTask>();
            return services;
        }
    }
}
