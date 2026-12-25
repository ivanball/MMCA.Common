using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using MMCA.Common.Shared.Resilience;
using Xunit;

namespace MMCA.Common.Grpc.Tests.Resilience;

/// <summary>
/// A request whose internal call fails in the real <c>AddTypedGrpcClient</c> pipeline, with the
/// exception left unhandled by the endpoint: a peer that is down, slow, or cut off by the open
/// breaker or the timeout policy answers 503 with Problem Details, and a business status stays 500.
/// </summary>
public sealed class UnavailableDependencyPipelineTests
{
    [Fact]
    public async Task PeerAnsweringUnavailable_Answers503()
    {
        await using var app = await StartAsync((_, _) => Task.FromResult(TrailersOnly(StatusCode.Unavailable)));

        await AssertUnavailableAsync(app);
    }

    [Fact]
    public async Task PeerHungPastTheCallDeadline_Answers503()
    {
        await using var app = await StartAsync(HangAsync, deadline: TimeSpan.FromMilliseconds(300));

        await AssertUnavailableAsync(app);
    }

    [Fact]
    public async Task AttemptCutByTheTimeoutPolicy_Answers503()
    {
        await using var app = await StartAsync(
            HangAsync,
            configureResilience: options => options.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(300));

        await AssertUnavailableAsync(app);
    }

    [Fact]
    public async Task CallRejectedByTheOpenBreaker_Answers503()
    {
        var calls = 0;
        await using var app = await StartAsync((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(TrailersOnly(StatusCode.Unavailable));
        });
        using var client = app.GetTestClient();
        for (var i = 0; i < HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput; i++)
        {
            using var failed = await client.GetAsync(new Uri("/call", UriKind.Relative), TestContext.Current.CancellationToken);
        }

        await AssertUnavailableAsync(app);

        calls.Should().Be(HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput, "the last call was rejected by the breaker");
    }

    [Fact]
    public async Task CallRejectedByTheConcurrencyLimit_Answers503()
    {
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(
            (request, cancellationToken) =>
            {
                busy.TrySetResult();
                return HangAsync(request, cancellationToken);
            },
            configureResilience: options => options.RateLimiter.DefaultRateLimiterOptions = new() { PermitLimit = 1, QueueLimit = 0 });
        using var client = app.GetTestClient();
        using var hangUp = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var occupying = client.GetAsync(new Uri("/call", UriKind.Relative), hangUp.Token);
        await busy.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await AssertUnavailableAsync(app);

        occupying.IsCompleted.Should().BeFalse("control: the first call still holds the only permit");
        await hangUp.CancelAsync();
        await FluentActions.Awaiting(() => occupying).Should().ThrowAsync<OperationCanceledException>();
    }

    // -- Control --
    [Fact]
    public async Task PeerAnsweringNotFound_StillAnswers500()
    {
        await using var app = await StartAsync((_, _) => Task.FromResult(TrailersOnly(StatusCode.NotFound)));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(new Uri("/call", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    private static async Task AssertUnavailableAsync(WebApplication app)
    {
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(new Uri("/call", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    private static async Task<WebApplication> StartAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> peer,
        TimeSpan? deadline = null,
        Action<HttpStandardResilienceOptions>? configureResilience = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        builder.Services
            .AddTypedGrpcClient<GrpcCircuitBreakerFaultInjectionTests.EchoClient>("echo", configureResilience)
            .ConfigurePrimaryHttpMessageHandler(() => new Peer(peer));

        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapGet("/call", (GrpcCircuitBreakerFaultInjectionTests.EchoClient echo) =>
            echo.EchoAsync("ping", deadline is { } limit ? DateTime.UtcNow.Add(limit) : null));
        await app.StartAsync();
        return app;
    }

    private static HttpResponseMessage TrailersOnly(StatusCode status)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Version = HttpVersion.Version20,
            Content = new ByteArrayContent([]),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        response.Headers.Add("grpc-status", ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    private static async Task<HttpResponseMessage> HangAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("unreachable: the delay only ends by cancellation");
    }

    private sealed class Peer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
