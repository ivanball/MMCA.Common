using System.Globalization;
using Grpc.Core;
using Polly;
using Polly.CircuitBreaker;

namespace MMCA.Common.Grpc.Resilience;

/// <summary>
/// Widens the HTTP circuit-breaker predicate of a typed gRPC client to the two ways a gRPC peer
/// actually fails, both invisible to the HTTP-only default (which counts a transport exception, an
/// attempt timeout and a 5xx, 408 or 429 response):
/// <list type="bullet">
///   <item>A failing gRPC status. A gRPC server answers a failed unary call with HTTP 200 and the status
///   in the response headers (a trailers-only response), so the breaker reads <c>grpc-status</c> there.
///   Only the statuses that say the peer itself is unwell count: <see cref="StatusCode.Unavailable"/>,
///   <see cref="StatusCode.Internal"/>, <see cref="StatusCode.Unknown"/> and
///   <see cref="StatusCode.DeadlineExceeded"/>. A status the peer's own <c>Result</c> produced
///   (NotFound, InvalidArgument, PermissionDenied, Aborted, FailedPrecondition, ResourceExhausted)
///   means the peer is healthy and never counts.</item>
///   <item>An expired call deadline. A hung peer is cut by the call's own deadline, which arrives at
///   this layer as a cancellation; <see cref="GrpcDeadlineObserverHandler"/> marks the request when that
///   cancellation is the deadline rather than the caller, and only the marked one counts.</item>
/// </list>
/// A status sent after a response message (a mid-stream failure) travels in the HTTP trailers, which
/// arrive after this pipeline has returned, so the breaker cannot see it; a unary failure never takes
/// that shape.
/// </summary>
internal static class GrpcCircuitBreakerPredicate
{
    private const string StatusHeader = "grpc-status";

    /// <summary>Returns a predicate that counts a gRPC peer failure, then defers to <paramref name="httpPredicate"/>.</summary>
    /// <param name="httpPredicate">The breaker's existing (HTTP) predicate, kept so nothing it counts is lost.</param>
    /// <returns>The widened predicate.</returns>
    internal static Func<CircuitBreakerPredicateArguments<HttpResponseMessage>, ValueTask<bool>> Extend(
        Func<CircuitBreakerPredicateArguments<HttpResponseMessage>, ValueTask<bool>> httpPredicate) =>
        args => IsPeerFailure(args.Outcome, args.Context)
            ? ValueTask.FromResult(true)
            : httpPredicate(args);

    /// <summary>Whether the outcome is a failing gRPC status or an expired call deadline.</summary>
    internal static bool IsPeerFailure(Outcome<HttpResponseMessage> outcome, ResilienceContext context) =>
        IsFailingStatus(outcome.Result)
        || outcome.Exception is OperationCanceledException
            && GrpcDeadlineObserverHandler.DeadlineExpired(context.GetRequestMessage());

    private static bool IsFailingStatus(HttpResponseMessage? response) =>
        response is not null
        && response.Headers.TryGetValues(StatusHeader, out var values)
        && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var code)
        && (StatusCode)code is StatusCode.Unavailable or StatusCode.Internal or StatusCode.Unknown or StatusCode.DeadlineExceeded;
}
