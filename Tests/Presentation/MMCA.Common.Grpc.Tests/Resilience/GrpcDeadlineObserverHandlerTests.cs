using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Grpc.Resilience;
using Xunit;

namespace MMCA.Common.Grpc.Tests.Resilience;

/// <summary>
/// G13-1: the handler that tells the circuit breaker a cancellation was the call's expired deadline, not
/// the caller leaving. It reads the <c>grpc-timeout</c> budget, marks only a request cancelled once that
/// budget is spent, and always rethrows the cancellation unchanged.
/// </summary>
public sealed class GrpcDeadlineObserverHandlerTests
{
    [Theory]
    [InlineData("5S", 5_000)]
    [InlineData("4999m", 4_999)]
    [InlineData("2M", 120_000)]
    [InlineData("1H", 3_600_000)]
    [InlineData("1000000u", 1_000)]
    [InlineData("50000000n", 50)]
    public void TryParseTimeout_ReadsEveryUnit(string header, int expectedMilliseconds)
    {
        GrpcDeadlineObserverHandler.TryParseTimeout(header, out var timeout).Should().BeTrue();
        timeout.Should().Be(TimeSpan.FromMilliseconds(expectedMilliseconds));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("5")]
    [InlineData("S")]
    [InlineData("5s")]
    [InlineData("-5S")]
    [InlineData("123456789S")]
    public void TryParseTimeout_RejectsMalformedValues(string? header) =>
        GrpcDeadlineObserverHandler.TryParseTimeout(header, out _).Should().BeFalse();

    [Fact]
    public async Task Cancellation_AfterTheBudgetIsSpent_MarksTheRequest()
    {
        var clock = new FakeTimeProvider();
        using var request = NewRequest("100m");

        await SendCancelledAfterAsync(clock, request, TimeSpan.FromMilliseconds(100));

        GrpcDeadlineObserverHandler.DeadlineExpired(request).Should().BeTrue();
    }

    [Fact]
    public async Task Cancellation_WithinTheTolerance_MarksTheRequest()
    {
        var clock = new FakeTimeProvider();
        using var request = NewRequest("1S");

        await SendCancelledAfterAsync(clock, request, TimeSpan.FromSeconds(1) - GrpcDeadlineObserverHandler.Tolerance);

        GrpcDeadlineObserverHandler.DeadlineExpired(request).Should().BeTrue();
    }

    [Fact]
    public async Task Cancellation_BeforeTheBudgetIsSpent_LeavesTheRequestUnmarked()
    {
        var clock = new FakeTimeProvider();
        using var request = NewRequest("5S");

        await SendCancelledAfterAsync(clock, request, TimeSpan.FromSeconds(1));

        GrpcDeadlineObserverHandler.DeadlineExpired(request).Should().BeFalse("the caller left before the deadline");
    }

    [Fact]
    public async Task Cancellation_WithNoDeadlineHeader_LeavesTheRequestUnmarked()
    {
        var clock = new FakeTimeProvider();
        using var request = NewRequest(timeout: null);

        await SendCancelledAfterAsync(clock, request, TimeSpan.FromMinutes(10));

        GrpcDeadlineObserverHandler.DeadlineExpired(request).Should().BeFalse();
    }

    [Fact]
    public async Task Response_PassesThroughUnmarked()
    {
        using var handler = new GrpcDeadlineObserverHandler(new FakeTimeProvider())
        {
            InnerHandler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
        };
        using var invoker = new HttpMessageInvoker(handler);
        using var request = NewRequest("1S");

        using var response = await invoker.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        GrpcDeadlineObserverHandler.DeadlineExpired(request).Should().BeFalse();
    }

    // -- GRPC-4: the grpc-timeout header is stamped once per call and resent unchanged by a retry, so a
    // retried attempt is judged against what is left of the CALL, not against a fresh budget. --
    [Fact]
    public async Task RetriedAttempt_CutByTheCallDeadline_MarksTheRequest()
    {
        var clock = new FakeTimeProvider();
        using var request = NewRequest("5S");
        var attempt = 0;
        using var handler = new GrpcDeadlineObserverHandler(clock)
        {
            InnerHandler = new StubHandler((_, _) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    // The first attempt fails to connect after 2s (connect time plus the retry backoff).
                    clock.Advance(TimeSpan.FromSeconds(2));
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
                }

                // The retry hangs and is cut by the call deadline: 3s into this attempt, 5s into the call.
                clock.Advance(TimeSpan.FromSeconds(3));
                throw new TaskCanceledException("deadline");
            }),
        };
        using var invoker = new HttpMessageInvoker(handler);

        await FluentActions.Awaiting(() => invoker.SendAsync(request, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => invoker.SendAsync(request, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<TaskCanceledException>();

        GrpcDeadlineObserverHandler.DeadlineExpired(request).Should().BeTrue(
            "the call's 5s budget was spent across both attempts, so the cancellation is the deadline");
    }

    [Fact]
    public async Task RetriedAttempt_CancelledBeforeTheCallBudgetIsSpent_LeavesTheRequestUnmarked()
    {
        var clock = new FakeTimeProvider();
        using var request = NewRequest("5S");
        var attempt = 0;
        using var handler = new GrpcDeadlineObserverHandler(clock)
        {
            InnerHandler = new StubHandler((_, _) =>
            {
                attempt++;
                clock.Advance(TimeSpan.FromSeconds(1));
                throw attempt == 1
                    ? new HttpRequestException(HttpRequestError.ConnectionError, "connection refused")
                    : new TaskCanceledException("caller left");
            }),
        };
        using var invoker = new HttpMessageInvoker(handler);

        await FluentActions.Awaiting(() => invoker.SendAsync(request, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => invoker.SendAsync(request, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<TaskCanceledException>();

        GrpcDeadlineObserverHandler.DeadlineExpired(request).Should().BeFalse("only 2s of the 5s call budget had passed");
    }

    [Fact]
    public void DeadlineExpired_OnANullRequest_IsFalse() =>
        GrpcDeadlineObserverHandler.DeadlineExpired(null).Should().BeFalse();

    private static HttpRequestMessage NewRequest(string? timeout)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("http://peer/test.Echo/Echo"));
        if (timeout is not null)
        {
            request.Headers.Add("grpc-timeout", timeout);
        }

        return request;
    }

    /// <summary>Sends through the handler to a peer that lets <paramref name="elapsed"/> pass, then is cancelled.</summary>
    private static async Task SendCancelledAfterAsync(FakeTimeProvider clock, HttpRequestMessage request, TimeSpan elapsed)
    {
        using var handler = new GrpcDeadlineObserverHandler(clock)
        {
            InnerHandler = new StubHandler((_, _) =>
            {
                clock.Advance(elapsed);
                throw new TaskCanceledException("cancelled");
            }),
        };
        using var invoker = new HttpMessageInvoker(handler);

        var send = () => invoker.SendAsync(request, TestContext.Current.CancellationToken);

        await send.Should().ThrowAsync<TaskCanceledException>("the cancellation is rethrown unchanged");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
