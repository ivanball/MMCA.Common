using Grpc.Net.ClientFactory;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using MMCA.Common.Grpc.Interceptors;
using MMCA.Common.Grpc.Middleware;
using MMCA.Common.Grpc.Resilience;
using MMCA.Common.Shared.Resilience;

namespace MMCA.Common.Grpc;

/// <summary>
/// gRPC infrastructure registration. Provides server-side defaults
/// (<see cref="GrpcResultExceptionInterceptor"/> and server reflection) and a
/// typed-client convention that wires Aspire service discovery, Polly resilience, and
/// JWT bearer forwarding via <see cref="JwtForwardingClientInterceptor"/>.
/// </summary>
/// <remarks>
/// This package is the extraction boundary for a module lifted out of the modular monolith: it
/// carries transport concerns only. The h2c (HTTP/2 cleartext) address scheme used by
/// <c>AddTypedGrpcClient</c> is deliberate for in-cluster service-to-service calls (the Aspire
/// service-discovery rationale is on that method). Consuming modules keep the generated protobuf
/// types out of their application and domain code by placing a hand-written adapter between the
/// typed client and their own interface contract: that adapter is the module's Anti-Corruption
/// Layer (ADR-007), and the monolith-to-service move itself follows the Strangler Fig route
/// (ADR-008).
/// </remarks>
public static class DependencyInjection
{
    /// <summary>
    /// The framework's catch-all, which must stay the last handler asked. Named because it lives in
    /// MMCA.Common.API, a package this one does not reference.
    /// </summary>
    private const string CatchAllHandlerName = "MMCA.Common.API.Middleware.GlobalExceptionHandler";

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers gRPC server services with the MMCA defaults: the
        /// <see cref="GrpcResultExceptionInterceptor"/> for translating <c>Result</c> failures
        /// to <c>RpcException</c>, server reflection so tools like grpcurl can introspect the
        /// schema, and <see cref="HttpResilienceDefaults.GrpcMaxMessageSize"/> as the receive and send
        /// message-size limit. A request that fails because a service it calls is unavailable answers
        /// 503 (<see cref="UnavailableDependencyExceptionHandler"/>).
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddGrpcServiceDefaults()
        {
            services.TryAddSingleton<GrpcResultExceptionInterceptor>();

            services.AddGrpc(options =>
            {
                options.Interceptors.Add<GrpcResultExceptionInterceptor>();
                options.EnableDetailedErrors = false;

                // Explicit on both directions and equal to the typed clients' limits, so a reply too
                // large for the caller fails here, where it is logged, not after it crossed the network.
                options.MaxReceiveMessageSize = HttpResilienceDefaults.GrpcMaxMessageSize;
                options.MaxSendMessageSize = HttpResilienceDefaults.GrpcMaxMessageSize;
            });

            services.AddGrpcReflection();
            AddUnavailableDependencyHandler(services);
            return services;
        }

        /// <summary>
        /// Registers a typed gRPC client (<typeparamref name="TClient"/>) targeted at the named
        /// service via Aspire service discovery. The client is wired with:
        /// <list type="bullet">
        ///   <item>Service discovery: address resolved as <c>http://{serviceName}</c> — HTTP/2
        ///   cleartext (h2c) with prior knowledge. We use h2c rather than HTTPS because Aspire's
        ///   project-resource endpoint discovery from <c>launchSettings.json</c> doesn't reliably
        ///   create a <c>services__&lt;name&gt;__https__0</c> discovery key for project resources;
        ///   the resolver silently falls back to <c>http</c> regardless of the requested scheme.
        ///   The target service must serve HTTP/2 on its cleartext endpoint via
        ///   <c>"Kestrel": { "EndpointDefaults": { "Protocols": "Http2" } }</c> in its
        ///   <c>appsettings.json</c> — otherwise Kestrel rejects HTTP/2 frames with
        ///   <c>HTTP_1_1_REQUIRED</c>.</item>
        ///   <item><see cref="JwtForwardingClientInterceptor"/>: forwards the inbound user's bearer
        ///   token only; a call with no user token goes out without one unless the client also
        ///   opts in with <c>WithServiceToken()</c>, which adds <c>ServiceTokenClientInterceptor</c>
        ///   to attach this service's own token.</item>
        ///   <item>Standard Polly resilience handler: the east-west gRPC values from
        ///   <see cref="HttpResilienceDefaults"/> (its <c>Grpc</c>-prefixed members), then
        ///   <paramref name="configureResilience"/> when the caller passes one. Its circuit breaker also
        ///   counts a failing gRPC status (HTTP 200 with <c>grpc-status</c> Unavailable, Internal, Unknown or
        ///   DeadlineExceeded) and a call ended by its own deadline, the two ways a gRPC peer fails. It is the
        ///   client's ONLY resilience pipeline: the outbound-HTTP one <c>AddServiceDefaults()</c> puts on
        ///   every factory client is removed from this client first, and the pipeline's concurrency limiter
        ///   is sized from <see cref="HttpResilienceDefaults.GrpcMaxConcurrentCalls"/>.</item>
        ///   <item>Message-size limits: <see cref="HttpResilienceDefaults.GrpcMaxMessageSize"/> on both
        ///   directions, the same value <see cref="AddGrpcServiceDefaults"/> sets on the server.</item>
        ///   <item>A default deadline: a unary call whose caller sets none gets
        ///   <see cref="HttpResilienceDefaults.GrpcCallDeadline"/>; a caller-set deadline wins.</item>
        /// </list>
        /// <para>
        /// Generated gRPC client classes (e.g. <c>Catalog.V1.ProductVariantService.ProductVariantServiceClient</c>)
        /// can be passed as <typeparamref name="TClient"/>. Application code should not consume that
        /// generated client directly: register a hand-written adapter that implements the consuming
        /// module's own C# interface contract (<c>IProductVariantService</c>) and delegates to this
        /// typed gRPC client. That adapter IS the consuming module's Anti-Corruption Layer: the only
        /// place where the peer's wire model (the generated protobuf types) is translated into the
        /// module's own interface contract and domain types, so the peer's contract never leaks
        /// inward past it. ADR-007 names the pattern
        /// (https://ivanball.github.io/docs/adr/007-grpc-extraction.html).
        /// </para>
        /// <para>
        /// Extraction itself follows the Strangler Fig route recorded in ADR-008
        /// (https://ivanball.github.io/docs/adr/008-service-extraction-topology.html): the new service
        /// host is stood up beside the modular monolith, the typed client and its Anti-Corruption
        /// Layer adapter move traffic to it, and the in-process path is retired last.
        /// </para>
        /// </summary>
        /// <typeparam name="TClient">The generated gRPC client class.</typeparam>
        /// <param name="serviceName">The Aspire service-discovery name (e.g. <c>"catalog"</c>).</param>
        /// <param name="configureResilience">
        /// Optional per-client override, applied AFTER the framework defaults so it only needs to set what
        /// differs (for example a longer <c>AttemptTimeout</c> for an edge that is legitimately slow). Keep
        /// <c>CircuitBreaker.SamplingDuration</c> at least twice the attempt timeout: the resilience library
        /// validates it when the client is first resolved.
        /// </param>
        /// <returns>The <see cref="IHttpClientBuilder"/> for further customization.</returns>
        public IHttpClientBuilder AddTypedGrpcClient<TClient>(
            string serviceName,
            Action<HttpStandardResilienceOptions>? configureResilience = null)
            where TClient : class
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

            services.AddHttpContextAccessor();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddTransient<JwtForwardingClientInterceptor>();
            services.TryAddSingleton<GrpcDefaultDeadlineInterceptor>();
            services.TryAddTransient<GrpcDeadlineObserverHandler>();
            AddUnavailableDependencyHandler(services);

#pragma warning disable S5332 // Deliberate h2c (HTTP/2 cleartext) gRPC transport for in-cluster service-to-service calls; see the class-level extraction boundary remarks
            var builder = services.AddGrpcClient<TClient>(options =>
                    options.Address = new Uri($"http://{serviceName}"))
                .AddInterceptor<JwtForwardingClientInterceptor>(InterceptorScope.Client)
                .AddInterceptor<GrpcDefaultDeadlineInterceptor>(InterceptorScope.Client);
#pragma warning restore S5332

            // The message-size limits, stated on both directions rather than left to the gRPC defaults
            // (4 MiB receive, unlimited send), and equal to the server's (AddGrpcServiceDefaults).
            builder.ConfigureChannel(channel =>
            {
                channel.MaxReceiveMessageSize = HttpResilienceDefaults.GrpcMaxMessageSize;
                channel.MaxSendMessageSize = HttpResilienceDefaults.GrpcMaxMessageSize;
            });

            // Force the primary handler to a SocketsHttpHandler that explicitly opts into
            // HTTP/2. The global ConfigureHttpClientDefaults from MMCA.Common.Aspire applies
            // to ALL HttpClients including the gRPC client, and its standard resilience
            // pipeline can wrap the primary handler in a way that defeats HTTP/2 negotiation
            // (the default HttpClientHandler doesn't always honor HTTP/2 preference even when
            // the request specifies Version=2.0). Setting SocketsHttpHandler explicitly
            // bypasses that wrapper for the gRPC client only — so the connection-hygiene
            // values (pooled lifetime for ACA replica-rollover DNS pickup, keep-alive pings)
            // must be re-applied here from the same HttpResilienceDefaults source of truth.
            builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                PooledConnectionLifetime = HttpResilienceDefaults.PooledConnectionLifetime,
                PooledConnectionIdleTimeout = HttpResilienceDefaults.PooledConnectionIdleTimeout,
                KeepAlivePingDelay = HttpResilienceDefaults.KeepAlivePingDelay,
                KeepAlivePingTimeout = HttpResilienceDefaults.KeepAlivePingTimeout,
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            });

            // One resilience pipeline per gRPC client, this method's. AddServiceDefaults() puts the
            // outbound-HTTP standard pipeline on EVERY factory client through ConfigureHttpClientDefaults,
            // this one included, which would stack a second breaker and limiter at library defaults
            // around the gRPC pipeline. The defaults' handler actions run before this client's own, so
            // the handlers present when this action runs are exactly the defaults'; it is registered
            // BEFORE the gRPC pipeline below, so it never removes that one (removing it afterwards, as
            // the gateway probe does, would also strip the gRPC breaker). This is what
            // RemoveAllResilienceHandlers() does, written against the stable
            // ConfigureAdditionalHttpMessageHandlers because that helper is still experimental.
            builder.ConfigureAdditionalHttpMessageHandlers(static (handlers, _) =>
            {
                for (var i = handlers.Count - 1; i >= 0; i--)
                {
                    if (handlers[i] is ResilienceHandler)
                    {
                        handlers.RemoveAt(i);
                    }
                }
            });

            // AddStandardResilienceHandler returns IHttpStandardResiliencePipelineBuilder; the
            // pipeline is wired onto the same IHttpClientBuilder, so return the original builder
            // for chaining further customization (e.g., additional message handlers). Every value
            // comes from HttpResilienceDefaults (its Grpc-prefixed members): its timeouts are the east-west path's own, sized from
            // measured gRPC latency (tighter than the outbound-HTTP 30s/90s), its retry budget is the
            // one MMCA.Common.Aspire's ConfigureHttpClientDefaults applies, and its circuit-breaker
            // values are explicit because an east-west gRPC call bypasses the Gateway's active health
            // checks.
            builder.AddStandardResilienceHandler(options =>
            {
                options.AttemptTimeout.Timeout = HttpResilienceDefaults.GrpcAttemptTimeout;
                options.TotalRequestTimeout.Timeout = HttpResilienceDefaults.GrpcTotalRequestTimeout;
                options.Retry.MaxRetryAttempts = HttpResilienceDefaults.MaxRetryAttempts;

                // Every gRPC call is a POST, so the unsafe-method opt-out would switch the retry off
                // entirely. Instead only a failure to reach the service BEFORE the request was sent
                // is retried: name resolution, the TCP connect, or the TLS handshake (an ACA replica
                // rollover). Anything else may have reached the handler and replaying it could run the
                // call twice: a status, an attempt timeout, and an HttpRequestException raised after
                // the request frames were written (ResponseEnded, a protocol error, or Unknown wrapping
                // a connection reset).
                options.Retry.ShouldHandle = args => ValueTask.FromResult(args.Outcome.Exception is HttpRequestException
                {
                    HttpRequestError: HttpRequestError.NameResolutionError
                        or HttpRequestError.ConnectionError
                        or HttpRequestError.SecureConnectionError,
                });
                options.CircuitBreaker.SamplingDuration = HttpResilienceDefaults.CircuitBreakerSamplingDuration;
                options.CircuitBreaker.FailureRatio = HttpResilienceDefaults.GrpcCircuitBreakerFailureRatio;
                options.CircuitBreaker.MinimumThroughput = HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput;
                options.CircuitBreaker.BreakDuration = HttpResilienceDefaults.GrpcCircuitBreakerBreakDuration;

                // A gRPC peer fails as HTTP 200 with a grpc-status, or hangs until the call's deadline
                // cancels the request; the HTTP predicate sees neither, so it is widened to count both.
                options.CircuitBreaker.ShouldHandle = GrpcCircuitBreakerPredicate.Extend(options.CircuitBreaker.ShouldHandle);

                // The standard pipeline always carries a concurrency limiter; its size is stated here
                // from HttpResilienceDefaults rather than left at the library default.
                options.RateLimiter.DefaultRateLimiterOptions.PermitLimit = HttpResilienceDefaults.GrpcMaxConcurrentCalls;
                options.RateLimiter.DefaultRateLimiterOptions.QueueLimit = HttpResilienceDefaults.GrpcConcurrentCallQueueLimit;

                // The caller's override runs last, so it wins over every default above.
                configureResilience?.Invoke(options);
            });

            // Added after the resilience handler, so it runs inside it, once per attempt: it marks a
            // request whose deadline expired for the breaker predicate above.
            builder.AddHttpMessageHandler<GrpcDeadlineObserverHandler>();
            return builder;
        }
    }

    /// <summary>
    /// Registers the 503 mapping once. Handlers are asked in registration order, so it goes in front of
    /// the framework's catch-all when that one is registered already, and behind a host's own handlers.
    /// </summary>
    /// <param name="services">The service collection.</param>
    private static void AddUnavailableDependencyHandler(IServiceCollection services)
    {
        var handler = ServiceDescriptor.Singleton<IExceptionHandler, UnavailableDependencyExceptionHandler>();
        var catchAll = services.Count;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].IsKeyedService || services[i].ServiceType != typeof(IExceptionHandler))
            {
                continue;
            }

            if (services[i].ImplementationType == typeof(UnavailableDependencyExceptionHandler))
            {
                return;
            }

            if (services[i].ImplementationType?.FullName == CatchAllHandlerName)
            {
                catchAll = i;
            }
        }

        services.AddProblemDetails();
        services.Insert(catchAll, handler);
    }
}
