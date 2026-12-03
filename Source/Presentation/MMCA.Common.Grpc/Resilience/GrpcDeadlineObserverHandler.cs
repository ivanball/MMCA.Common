using System.Globalization;

namespace MMCA.Common.Grpc.Resilience;

/// <summary>
/// Tells the circuit breaker when a gRPC call ended because its deadline expired. The gRPC client
/// enforces a deadline by cancelling the HTTP request, the same signal a caller's own cancellation
/// sends, so the two look alike to the resilience pipeline. This handler sits inside the pipeline, reads
/// the budget the client wrote into the <c>grpc-timeout</c> request header, and when the request is
/// cancelled once that budget is spent, counted from the call's first attempt so a retried attempt is
/// judged against what is left of the call, it marks the request for <see cref="GrpcCircuitBreakerPredicate"/>.
/// The cancellation itself is rethrown unchanged, so the caller still sees
/// <c>StatusCode.DeadlineExceeded</c>. A request without the header (no deadline) passes straight through.
/// </summary>
/// <param name="timeProvider">The clock that times the request against its budget.</param>
internal sealed class GrpcDeadlineObserverHandler(TimeProvider timeProvider) : DelegatingHandler
{
    private const string TimeoutHeader = "grpc-timeout";

    /// <summary>
    /// How far short of its budget a cancelled request still counts as an expired deadline: the gap
    /// between the client stamping <c>grpc-timeout</c> and the request reaching this handler, plus the
    /// header's whole-unit rounding. A caller cancelling inside this last sliver is counted as a deadline.
    /// </summary>
    internal static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(50);

    private static readonly HttpRequestOptionsKey<bool> DeadlineExpiredKey = new("MMCA.Common.Grpc.DeadlineExpired");

    private static readonly HttpRequestOptionsKey<long> CallStartedKey = new("MMCA.Common.Grpc.CallStarted");

    /// <summary>Whether this handler marked <paramref name="request"/> as ended by its deadline.</summary>
    internal static bool DeadlineExpired(HttpRequestMessage? request) =>
        request is not null && request.Options.TryGetValue(DeadlineExpiredKey, out var expired) && expired;

    /// <summary>
    /// Parses a <c>grpc-timeout</c> value: up to eight digits and one unit (<c>H</c>, <c>M</c>, <c>S</c>,
    /// <c>m</c>, <c>u</c> or <c>n</c>), per the gRPC over HTTP/2 protocol.
    /// </summary>
    internal static bool TryParseTimeout(string? text, out TimeSpan timeout)
    {
        timeout = default;
        if (text is not { Length: >= 2 and <= 9 }
            || !long.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            || TicksPerUnit(text[^1]) is not { } ticksPerUnit)
        {
            return false;
        }

        timeout = ticksPerUnit > 0
            ? TimeSpan.FromTicks(amount * ticksPerUnit)
            : TimeSpan.FromTicks(amount / TimeSpan.NanosecondsPerTick);
        return true;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.Headers.TryGetValues(TimeoutHeader, out var values)
            || !TryParseTimeout(values.FirstOrDefault(), out var budget))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // The header is stamped once per CALL and resent unchanged by a retry, so the budget is measured
        // from the call's first attempt, not from this one: a retried attempt cut by the call deadline
        // has had only what the first attempt and the backoff left of it.
        var started = CallStarted(request);
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeProvider.GetElapsedTime(started) >= budget - Tolerance)
        {
            request.Options.Set(DeadlineExpiredKey, true);
            throw;
        }
    }

    /// <summary>
    /// The timestamp of the call's first attempt: read from <paramref name="request"/> when an earlier
    /// attempt stamped it, otherwise taken now and stamped. The resilience pipeline resends the same
    /// request message on a retry, so its options carry the stamp to the later attempts.
    /// </summary>
    private long CallStarted(HttpRequestMessage request)
    {
        if (request.Options.TryGetValue(CallStartedKey, out var started))
        {
            return started;
        }

        started = timeProvider.GetTimestamp();
        request.Options.Set(CallStartedKey, started);
        return started;
    }

    /// <summary>Ticks per unit, or zero for nanoseconds (smaller than a tick); null for an unknown unit.</summary>
    private static long? TicksPerUnit(char unit) => unit switch
    {
        'H' => TimeSpan.TicksPerHour,
        'M' => TimeSpan.TicksPerMinute,
        'S' => TimeSpan.TicksPerSecond,
        'm' => TimeSpan.TicksPerMillisecond,
        'u' => TimeSpan.TicksPerMicrosecond,
        'n' => 0,
        _ => null,
    };
}
