using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Grpc.Resilience;
using Xunit;

namespace MMCA.Common.Grpc.Tests.Resilience;

/// <summary>
/// GRPC-4 through the real <c>AddTypedGrpcClient</c> handler chain: the standard resilience handler's
/// retry resends the request, so the deadline observer must time a retried attempt from the call's first
/// attempt. A connect failure followed by a retry that the call deadline cuts must be marked for the
/// circuit breaker, or a hung peer behind a flapping connection is never counted.
/// </summary>
public sealed class GrpcDeadlineObserverPipelineTests
{
    private sealed class FakeGrpcClient;

    [Fact]
    public async Task RetryAfterAConnectFailure_CutByTheCallDeadline_IsMarkedOnTheAttemptTheBreakerSees()
    {
        var clock = new FakeTimeProvider();
        var seen = new List<HttpRequestMessage>();
        var primary = new ScriptedPrimaryHandler(request =>
        {
            seen.Add(request);
            if (seen.Count == 1)
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
            }

            clock.Advance(TimeSpan.FromSeconds(3));
            throw new TaskCanceledException("deadline");
        });

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddTypedGrpcClient<FakeGrpcClient>(
                "fake-service",
                options =>
                {
                    // No backoff wait on the fake clock: the scripted attempts advance it themselves.
                    options.Retry.Delay = TimeSpan.Zero;
                    options.Retry.UseJitter = false;
                })
            .ConfigurePrimaryHttpMessageHandler(() => primary);
        await using var provider = services.BuildServiceProvider();
        using var invoker = new HttpMessageInvoker(
            provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(FakeGrpcClient)),
            disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("http://fake-service/test.Echo/Echo"));
        request.Headers.Add("grpc-timeout", "5S");

        await FluentActions.Awaiting(() => invoker.SendAsync(request, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OperationCanceledException>();

        seen.Should().HaveCount(2, "the connect failure is retried once");
        GrpcDeadlineObserverHandler.DeadlineExpired(seen[^1]).Should().BeTrue(
            "5s of the 5s call budget had passed when the retry was cancelled");
    }

    private sealed class ScriptedPrimaryHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
