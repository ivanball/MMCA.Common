using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using MMCA.Common.Shared.Resilience;
using Polly;
using Polly.Retry;
using Polly.Timeout;
using Xunit;

namespace MMCA.Common.Grpc.Tests;

/// <summary>
/// Fitness function for ADR-009: every typed gRPC client registered through the framework's
/// convention must wire the standard resilience handler (timeout / retry / circuit breaker), so
/// the policy cannot silently regress when a new outbound client is added.
/// </summary>
public sealed class ResilienceHandlerTests
{
    // A stand-in for a generated gRPC client class. AddTypedGrpcClient only configures
    // registrations (it is never resolved here), so any reference type suffices.
    private sealed class FakeGrpcClient;

    [Fact]
    public void AddTypedGrpcClient_WiresStandardResilienceHandler()
    {
        var services = new ServiceCollection();

        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");

        // AddStandardResilienceHandler registers options typed as HttpStandardResilienceOptions
        // (configure/validate). Their presence is the registration-level proof that the standard
        // resilience pipeline was applied to this client; removing the handler removes them.
        services.Should().Contain(
            descriptor => descriptor.ServiceType.FullName != null
                && descriptor.ServiceType.FullName.Contains(nameof(HttpStandardResilienceOptions), StringComparison.Ordinal),
            "every typed gRPC client must wire the standard resilience handler (ADR-009)");
    }

    [Fact]
    public void AddTypedGrpcClient_RequiresServiceName()
    {
        var services = new ServiceCollection();

        var act = () => services.AddTypedGrpcClient<FakeGrpcClient>("  ");

        act.Should().Throw<ArgumentException>();
    }

    // ── The configured pipeline must carry the shared east-west values, breaker included ──
    [Fact]
    public void AddTypedGrpcClient_ConfiguresTheGrpcResilienceValues()
    {
        var services = new ServiceCollection();

        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");

        // The standard resilience handler names its options "{clientName}-standard", where the
        // client name defaults to the client type's name. Resolving through the options monitor
        // exercises the exact path the handler itself uses, factory registrations included. A
        // wrong name here would come back as library defaults and fail every value assertion.
        using var provider = services.BuildServiceProvider();
        var options = provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");

        options.AttemptTimeout.Timeout.Should().Be(HttpResilienceDefaults.GrpcAttemptTimeout);
        options.TotalRequestTimeout.Timeout.Should().Be(HttpResilienceDefaults.GrpcTotalRequestTimeout);
        options.Retry.MaxRetryAttempts.Should().Be(HttpResilienceDefaults.MaxRetryAttempts);
        options.CircuitBreaker.SamplingDuration.Should().Be(HttpResilienceDefaults.CircuitBreakerSamplingDuration);
        options.CircuitBreaker.FailureRatio.Should().Be(
            HttpResilienceDefaults.GrpcCircuitBreakerFailureRatio,
            "east-west gRPC calls bypass the Gateway's active health checks, so the breaker shape is explicit rather than left at the library default");
        options.CircuitBreaker.MinimumThroughput.Should().Be(HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput);
        options.CircuitBreaker.BreakDuration.Should().Be(HttpResilienceDefaults.GrpcCircuitBreakerBreakDuration);
    }

    // -- A per-client override runs after the defaults: it wins where it sets a value and leaves the rest --
    [Fact]
    public void AddTypedGrpcClient_AppliesTheOverrideAfterTheDefaults()
    {
        var services = new ServiceCollection();

        services.AddTypedGrpcClient<FakeGrpcClient>(
            "fake-service",
            options => options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15));

        using var provider = services.BuildServiceProvider();
        var options = provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");

        options.AttemptTimeout.Timeout.Should().Be(TimeSpan.FromSeconds(15));
        options.TotalRequestTimeout.Timeout.Should().Be(HttpResilienceDefaults.GrpcTotalRequestTimeout);
        options.CircuitBreaker.FailureRatio.Should().Be(HttpResilienceDefaults.GrpcCircuitBreakerFailureRatio);
    }

    [Fact]
    public void AddTypedGrpcClient_WithoutAnOverride_KeepsTheDefaults()
    {
        var services = new ServiceCollection();

        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service", configureResilience: null);

        using var provider = services.BuildServiceProvider();
        var options = provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");

        options.AttemptTimeout.Timeout.Should().Be(HttpResilienceDefaults.GrpcAttemptTimeout);
    }

    // -- The retry must never replay a call that may have reached the handler (L80) --
    [Fact]
    public async Task AddTypedGrpcClient_RetriesOnlyConnectionFailures()
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");
        await using var provider = services.BuildServiceProvider();
        var options = provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");

        (await ShouldHandleAsync(options, Outcome.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))))
            .Should().BeFalse("a 503 came from a server that may have run the call");
        (await ShouldHandleAsync(options, Outcome.FromException<HttpResponseMessage>(new TimeoutRejectedException())))
            .Should().BeFalse("a timed-out attempt may still be running on the server");
        (await ShouldHandleAsync(options, Outcome.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.ConnectionError, "connection refused"))))
            .Should().BeTrue("a failure to reach the service is the replica-rollover case the retry exists for");
    }

    // -- M233: only a failure BEFORE the request was sent is retried --
    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, true)]
    [InlineData(HttpRequestError.ConnectionError, true)]
    [InlineData(HttpRequestError.SecureConnectionError, true)]
    [InlineData(HttpRequestError.ResponseEnded, false)]
    [InlineData(HttpRequestError.HttpProtocolError, false)]
    [InlineData(HttpRequestError.InvalidResponse, false)]
    [InlineData(HttpRequestError.Unknown, false)]
    public async Task AddTypedGrpcClient_RetriesOnlyFailuresBeforeTheRequestWasSent(HttpRequestError error, bool retried)
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");
        await using var provider = services.BuildServiceProvider();
        var options = provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");

        // A connection lost after the request frames were written surfaces as an HttpRequestException
        // too (ResponseEnded, a protocol error, or Unknown wrapping an IOException); replaying it could
        // run a non-idempotent call twice.
        var exception = new HttpRequestException(error, "transport failure", new IOException("connection reset"));

        (await ShouldHandleAsync(options, Outcome.FromException<HttpResponseMessage>(exception)))
            .Should().Be(retried);
    }

    private static async Task<bool> ShouldHandleAsync(HttpStandardResilienceOptions options, Outcome<HttpResponseMessage> outcome)
    {
        var context = ResilienceContextPool.Shared.Get(TestContext.Current.CancellationToken);
        try
        {
            return await options.Retry.ShouldHandle(
                new RetryPredicateArguments<HttpResponseMessage>(context, outcome, attemptNumber: 0));
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    // ── The values themselves, pinned so a silent edit shows up as a failing test ──
    [Fact]
    public void GrpcResilienceValues_PinTheEastWestValues()
    {
        HttpResilienceDefaults.GrpcAttemptTimeout.Should().Be(TimeSpan.FromSeconds(8));
        HttpResilienceDefaults.GrpcTotalRequestTimeout.Should().Be(TimeSpan.FromSeconds(20));
        HttpResilienceDefaults.CircuitBreakerSamplingDuration.Should().Be(TimeSpan.FromSeconds(60));
        HttpResilienceDefaults.MaxRetryAttempts.Should().Be(1);
        HttpResilienceDefaults.GrpcCircuitBreakerFailureRatio.Should().Be(0.5);
        HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput.Should().Be(10);
        HttpResilienceDefaults.GrpcCircuitBreakerBreakDuration.Should().Be(TimeSpan.FromSeconds(10));
        HttpResilienceDefaults.GrpcCallDeadline.Should().Be(TimeSpan.FromSeconds(5));
    }

    // -- G13-12: the default call deadline ends a hung call before the attempt timeout does --
    [Fact]
    public void GrpcCallDeadline_IsBelowTheAttemptTimeout()
    {
        HttpResilienceDefaults.GrpcCallDeadline.Should().BeLessThan(
            HttpResilienceDefaults.GrpcAttemptTimeout,
            "the call's own deadline, which the peer also sees, must end a hung call before the HTTP attempt timeout");
        HttpResilienceDefaults.GrpcCallDeadline.Should().BePositive();
    }

    // -- G13-1: the breaker keeps the HTTP predicate and adds the two gRPC failure shapes --
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.OK, false)]
    public async Task AddTypedGrpcClient_BreakerKeepsTheHttpPredicate(HttpStatusCode status, bool counted)
    {
        var options = ResolveOptions();

        (await BreakerShouldHandleAsync(options, Outcome.FromResult(new HttpResponseMessage(status))))
            .Should().Be(counted);
        (await BreakerShouldHandleAsync(options, Outcome.FromException<HttpResponseMessage>(new TimeoutRejectedException())))
            .Should().BeTrue("an attempt timeout is still a failure");
    }

    [Theory]
    [InlineData("14", true)]
    [InlineData("13", true)]
    [InlineData("2", true)]
    [InlineData("4", true)]
    [InlineData("5", false)]
    [InlineData("8", false)]
    [InlineData("16", false)]
    [InlineData("0", false)]
    [InlineData("not-a-status", false)]
    public async Task AddTypedGrpcClient_BreakerCountsOnlyThePeerFailureStatuses(string grpcStatus, bool counted)
    {
        var options = ResolveOptions();
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Add("grpc-status", grpcStatus);

        (await BreakerShouldHandleAsync(options, Outcome.FromResult(response))).Should().Be(counted);
    }

    [Fact]
    public async Task AddTypedGrpcClient_BreakerIgnoresAnUnmarkedCancellation()
    {
        var options = ResolveOptions();

        (await BreakerShouldHandleAsync(options, Outcome.FromException<HttpResponseMessage>(new OperationCanceledException())))
            .Should().BeFalse("a cancellation that is not an expired deadline is the caller leaving");
    }

    private static HttpStandardResilienceOptions ResolveOptions()
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");
        using var provider = services.BuildServiceProvider();
        return provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");
    }

    private static async Task<bool> BreakerShouldHandleAsync(HttpStandardResilienceOptions options, Outcome<HttpResponseMessage> outcome)
    {
        var context = ResilienceContextPool.Shared.Get(TestContext.Current.CancellationToken);
        try
        {
            return await options.CircuitBreaker.ShouldHandle(
                new Polly.CircuitBreaker.CircuitBreakerPredicateArguments<HttpResponseMessage>(context, outcome));
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    [Fact]
    public void GrpcResilienceValues_TimeoutsAreTighterThanTheHttpPath()
    {
        HttpResilienceDefaults.GrpcAttemptTimeout.Should().BeLessThan(HttpResilienceDefaults.AttemptTimeout);
        HttpResilienceDefaults.GrpcTotalRequestTimeout.Should().BeLessThan(HttpResilienceDefaults.TotalRequestTimeout);
        HttpResilienceDefaults.GrpcTotalRequestTimeout.Should().BeGreaterThanOrEqualTo(
            HttpResilienceDefaults.GrpcAttemptTimeout * (HttpResilienceDefaults.MaxRetryAttempts + 1),
            "the total budget must leave room for every attempt");
    }

    // -- Polly validates SamplingDuration >= 2 x AttemptTimeout; the configured options must pass --
    [Fact]
    public void AddTypedGrpcClient_ConfiguredOptionsPassValidation()
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");
        using var provider = services.BuildServiceProvider();

        var act = () => provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");

        act.Should().NotThrow();
        HttpResilienceDefaults.CircuitBreakerSamplingDuration.Should().BeGreaterThanOrEqualTo(HttpResilienceDefaults.GrpcAttemptTimeout * 2);
    }

    // -- GRPC-1: with the service defaults' ConfigureHttpClientDefaults present (every service host has
    // them), the typed gRPC client still carries exactly ONE resilience handler: its own. --
    [Fact]
    public void AddTypedGrpcClient_WithHttpClientDefaults_CarriesExactlyOneResilienceHandler()
    {
        var services = new ServiceCollection();
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");
        using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(FakeGrpcClient));

        var resilienceHandlers = HandlerChain(handler).OfType<ResilienceHandler>().ToList();
        resilienceHandlers.Should().ContainSingle(
            "the outbound-HTTP pipeline the defaults add would stack a second breaker and limiter around the gRPC one");

        // The one left is the gRPC pipeline: the deadline observer is added after it, so it sits inside it.
        HandlerChain(handler).SkipWhile(h => h is not ResilienceHandler).Skip(1)
            .Should().Contain(h => h is MMCA.Common.Grpc.Resilience.GrpcDeadlineObserverHandler);
    }

    [Fact]
    public void AddTypedGrpcClient_LeavesOtherClientsTheirDefaultResilienceHandler()
    {
        var services = new ServiceCollection();
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        services.AddHttpClient("plain-http");
        services.AddTypedGrpcClient<FakeGrpcClient>("fake-service");
        using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("plain-http");

        HandlerChain(handler).OfType<ResilienceHandler>().Should().ContainSingle(
            "only the gRPC client drops the default pipeline");
    }

    // -- GRPC-2: the concurrency limiter is sized from HttpResilienceDefaults, not the library default --
    [Fact]
    public void AddTypedGrpcClient_SizesTheConcurrencyLimiterFromTheResilienceDefaults()
    {
        var options = ResolveOptions();

        options.RateLimiter.DefaultRateLimiterOptions.PermitLimit.Should().Be(HttpResilienceDefaults.GrpcMaxConcurrentCalls);
        options.RateLimiter.DefaultRateLimiterOptions.QueueLimit.Should().Be(HttpResilienceDefaults.GrpcConcurrentCallQueueLimit);
    }

    [Fact]
    public void AddTypedGrpcClient_LetsAClientOverrideTheConcurrencyLimiter()
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeGrpcClient>(
            "fake-service",
            options => options.RateLimiter.DefaultRateLimiterOptions.PermitLimit = 50);
        using var provider = services.BuildServiceProvider();

        var options = provider
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get($"{nameof(FakeGrpcClient)}-standard");

        options.RateLimiter.DefaultRateLimiterOptions.PermitLimit.Should().Be(50);
    }

    [Fact]
    public void GrpcConcurrencyValues_PinTheLimiter()
    {
        HttpResilienceDefaults.GrpcMaxConcurrentCalls.Should().Be(1000);
        HttpResilienceDefaults.GrpcConcurrentCallQueueLimit.Should().Be(0);
    }

    private static IEnumerable<HttpMessageHandler> HandlerChain(HttpMessageHandler handler)
    {
        for (HttpMessageHandler? current = handler; current is not null; current = (current as DelegatingHandler)?.InnerHandler)
        {
            yield return current;
        }
    }
}
