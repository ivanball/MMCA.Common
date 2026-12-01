using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Grpc.Resilience;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Resilience;
using Polly.CircuitBreaker;
using Xunit;

namespace MMCA.Common.Grpc.Tests.Resilience;

/// <summary>
/// Fault injection through the real <c>AddTypedGrpcClient</c> pipeline (G13-1): a gRPC peer fails as
/// HTTP 200 carrying a <c>grpc-status</c> (a trailers-only response), and a hung peer is cut by the
/// call's own deadline rather than by the attempt timeout. The east-west circuit breaker must count
/// both, or it opens only on refused connections. A business status and the caller's own
/// cancellation must not count. Each test issues exactly
/// <see cref="HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput"/> failing calls, then
/// proves whether one more call still reached the peer.
/// </summary>
public sealed class GrpcCircuitBreakerFaultInjectionTests
{
    private static readonly int MinimumThroughput = HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput;

    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Internal)]
    [InlineData(StatusCode.Unknown)]
    public async Task FailingGrpcStatus_OnHttp200_OpensTheBreaker(StatusCode failingStatus)
    {
        using var peer = new FakeGrpcPeer(_ => FakeGrpcPeer.TrailersOnly(failingStatus));
        await using var provider = BuildProvider(peer);
        var client = provider.GetRequiredService<EchoClient>();

        for (var i = 0; i < MinimumThroughput; i++)
        {
            var call = () => client.EchoAsync("ping", DateTime.UtcNow.AddSeconds(5));
            (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(failingStatus);
        }

        var shortCircuited = () => client.EchoAsync("ping", DateTime.UtcNow.AddSeconds(5));
        var rejected = (await shortCircuited.Should().ThrowAsync<RpcException>()).Which;
        peer.CallCount.Should().Be(
            MinimumThroughput,
            "after the minimum throughput of failing statuses the breaker is open and the next call never reaches the peer");

        // The client reports the open breaker as Internal with no trailers; ToResult must still classify
        // it as a dependency that is unavailable (HTTP 503), not a fault in this service (G13-2).
        rejected.StatusCode.Should().Be(StatusCode.Internal);
        rejected.Status.DebugException.Should().BeOfType<BrokenCircuitException>();
        rejected.ToResult(CancellationToken.None).Errors.Should().ContainSingle()
            .Which.Type.Should().Be(ErrorType.Unavailable);
    }

    [Fact]
    public async Task CallWithNoDeadline_GoesOutWithTheDefaultDeadline()
    {
        string? sentTimeout = null;
        using var peer = new FakeGrpcPeer(request =>
        {
            sentTimeout = request.Headers.TryGetValues("grpc-timeout", out var values) ? values.Single() : null;
            return FakeGrpcPeer.TrailersOnly(StatusCode.NotFound);
        });
        await using var provider = BuildProvider(peer);
        var client = provider.GetRequiredService<EchoClient>();

        var call = () => client.EchoAsync("ping", deadline: null);
        await call.Should().ThrowAsync<RpcException>();

        sentTimeout.Should().NotBeNull("the typed client puts the default deadline on a call that set none");
        ParseTimeout(sentTimeout!).Should().BeGreaterThan(HttpResilienceDefaults.GrpcCallDeadline - TimeSpan.FromSeconds(1))
            .And.BeLessThanOrEqualTo(HttpResilienceDefaults.GrpcCallDeadline);
    }

    private static TimeSpan ParseTimeout(string header)
    {
        GrpcDeadlineObserverHandler.TryParseTimeout(header, out var timeout).Should().BeTrue();
        return timeout;
    }

    [Fact]
    public async Task HungPeer_CutByTheCallDeadline_OpensTheBreaker()
    {
        using var peer = new FakeGrpcPeer((_, cancellationToken) => FakeGrpcPeer.HangAsync(cancellationToken));
        await using var provider = BuildProvider(peer);
        var client = provider.GetRequiredService<EchoClient>();

        for (var i = 0; i < MinimumThroughput; i++)
        {
            var call = () => client.EchoAsync("ping", DateTime.UtcNow.AddMilliseconds(300));
            (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.DeadlineExceeded);
        }

        var shortCircuited = () => client.EchoAsync("ping", DateTime.UtcNow.AddMilliseconds(300));
        await shortCircuited.Should().ThrowAsync<RpcException>();
        peer.CallCount.Should().Be(
            MinimumThroughput,
            "a peer that hangs past every call's deadline is a failing peer, so the breaker opens");
    }

    [Theory]
    [InlineData(StatusCode.NotFound)]
    [InlineData(StatusCode.InvalidArgument)]
    [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.FailedPrecondition)]
    [InlineData(StatusCode.Aborted)]
    [InlineData(StatusCode.ResourceExhausted)]
    public async Task BusinessStatus_OnHttp200_LeavesTheBreakerClosed(StatusCode businessStatus)
    {
        using var peer = new FakeGrpcPeer(_ => FakeGrpcPeer.TrailersOnly(businessStatus));
        await using var provider = BuildProvider(peer);
        var client = provider.GetRequiredService<EchoClient>();

        for (var i = 0; i <= MinimumThroughput; i++)
        {
            var call = () => client.EchoAsync("ping", DateTime.UtcNow.AddSeconds(5));
            (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(businessStatus);
        }

        peer.CallCount.Should().Be(
            MinimumThroughput + 1,
            "a status the peer's own Result produced says the peer is healthy");
    }

    [Fact]
    public async Task CallerCancellation_BeforeTheDeadline_LeavesTheBreakerClosed()
    {
        using var peer = new FakeGrpcPeer((_, cancellationToken) => FakeGrpcPeer.HangAsync(cancellationToken));
        await using var provider = BuildProvider(peer);
        var client = provider.GetRequiredService<EchoClient>();

        for (var i = 0; i <= MinimumThroughput; i++)
        {
            // Cancel only once the call has reached the peer, so every call is one the breaker sampled.
            using var callerCancellation = new CancellationTokenSource();
            var pending = client.EchoAsync("ping", DateTime.UtcNow.AddSeconds(5), callerCancellation.Token);
            await WaitForCallCountAsync(peer, i + 1);
            await callerCancellation.CancelAsync();

            var call = () => pending;
            (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Cancelled);
        }

        peer.CallCount.Should().Be(
            MinimumThroughput + 1,
            "the caller abandoning its own calls says nothing about the peer");
    }

    [Fact]
    public async Task SuccessfulCalls_LeaveTheBreakerClosed()
    {
        using var peer = new FakeGrpcPeer(_ => FakeGrpcPeer.TrailersOnly(StatusCode.OK));
        await using var provider = BuildProvider(peer);
        var client = provider.GetRequiredService<EchoClient>();

        for (var i = 0; i <= MinimumThroughput; i++)
        {
            var call = () => client.EchoAsync("ping", DateTime.UtcNow.AddSeconds(5));

            // A trailers-only OK carries no message, which the client reports as a missing response;
            // the point is that it is not a failing status, so the breaker stays closed.
            await call.Should().ThrowAsync<RpcException>();
        }

        peer.CallCount.Should().Be(MinimumThroughput + 1);
    }

    private static async Task WaitForCallCountAsync(FakeGrpcPeer peer, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (peer.CallCount < expected)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), timeout.Token);
        }
    }

    private static ServiceProvider BuildProvider(FakeGrpcPeer peer)
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<EchoClient>("echo")
            .ConfigurePrimaryHttpMessageHandler(() => peer);
        return services.BuildServiceProvider();
    }

    /// <summary>A minimal hand-written gRPC client: one unary method with a UTF-8 string marshaller.</summary>
    public sealed class EchoClient : ClientBase<EchoClient>
    {
        private static readonly Marshaller<string> Utf8 = Marshallers.Create(
            value => System.Text.Encoding.UTF8.GetBytes(value),
            bytes => System.Text.Encoding.UTF8.GetString(bytes));

        private static readonly Method<string, string> EchoMethod =
            new(MethodType.Unary, "test.Echo", "Echo", Utf8, Utf8);

        public EchoClient(CallInvoker callInvoker)
            : base(callInvoker)
        {
        }

        private EchoClient(ClientBaseConfiguration configuration)
            : base(configuration)
        {
        }

        public async Task<string> EchoAsync(string request, DateTime? deadline, CancellationToken cancellationToken = default)
        {
            using var call = CallInvoker.AsyncUnaryCall(
                EchoMethod,
                host: null,
                new CallOptions(deadline: deadline, cancellationToken: cancellationToken),
                request);
            return await call.ResponseAsync;
        }

        protected override EchoClient NewInstance(ClientBaseConfiguration configuration) => new(configuration);
    }

    /// <summary>The peer's HTTP/2 face: counts every request that reached it and answers per test.</summary>
    private sealed class FakeGrpcPeer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _callCount;

        public FakeGrpcPeer(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request)))
        {
        }

        public int CallCount => Volatile.Read(ref _callCount);

        /// <summary>
        /// The shape a gRPC server answers a failed unary call with: HTTP 200, no message, and the
        /// status in the response headers.
        /// </summary>
        public static HttpResponseMessage TrailersOnly(StatusCode status)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                Content = new ByteArrayContent([]),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            response.Headers.Add("grpc-status", ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
            response.Headers.Add("grpc-message", "injected");
            return response;
        }

        public static async Task<HttpResponseMessage> HangAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable: the delay only ends by cancellation");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return respond(request, cancellationToken);
        }
    }
}
