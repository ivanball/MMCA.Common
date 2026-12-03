using System.Net;
using Microsoft.AspNetCore.SignalR.Client;

namespace MMCA.Common.UI.Services.Notifications;

/// <summary>
/// The automatic reconnect schedule for <see cref="NotificationHubService"/>: it never gives up on a
/// transient failure.
/// <para>
/// The SignalR default (0, 2, 10 and 30 seconds, then stop) abandons a connection after about 42
/// seconds, so a longer network drop left live notifications dead until a page reload. This policy
/// walks a short warm-up schedule and then retries every <see cref="MaxDelay"/> for as long as the
/// connection exists; the service ends the loop by disposing or stopping the connection.
/// </para>
/// <para>
/// Every delay is jittered (<see cref="Jitter"/>): clients that lost the socket in one event (a hub
/// replica restart, a deploy, a gateway blip) would otherwise retry at the same instants and hit the
/// recovering replica in synchronized bursts. The jitter only shortens a delay, so no wait exceeds
/// <see cref="MaxDelay"/>, and the first retry is spread over <see cref="FirstRetrySpread"/> instead
/// of being immediate for everyone.
/// </para>
/// <para>
/// The one failure it does not retry is a refused authentication: a WebSocket handshake answered 401 or 403
/// (<see cref="IsAuthenticationRefused"/>) means the session expired or lost access, which another
/// attempt with the same credentials cannot fix, so the policy stops and the service does not restart.
/// </para>
/// </summary>
/// <param name="sample">
/// The source of uniform samples in [0, 1) the jitter draws from; <see langword="null"/> uses
/// <see cref="Random.Shared"/>. A test passes a constant to pin the schedule.
/// </param>
internal sealed class UnboundedReconnectPolicy(Func<double>? sample = null) : IRetryPolicy
{
    /// <summary>The largest share of a delay the jitter takes off: a delay lands in [70 %, 100 %] of its base.</summary>
    internal const double JitterFraction = 0.3;

    /// <summary>The longest wait between two reconnect attempts.</summary>
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>The window the first retry is spread over (the un-jittered schedule starts at zero).</summary>
    internal static readonly TimeSpan FirstRetrySpread = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan[] WarmUp =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
    ];

#pragma warning disable CA5394 // Random only spaces reconnect attempts apart (jitter); it feeds no security, token, key or cryptographic decision.
    private readonly Func<double> _sample = sample ?? Random.Shared.NextDouble;
#pragma warning restore CA5394

    /// <inheritdoc />
    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        ArgumentNullException.ThrowIfNull(retryContext);

        if (IsAuthenticationRefused(retryContext.RetryReason))
        {
            return null;
        }

        if (retryContext.PreviousRetryCount == 0)
        {
            return FirstRetrySpread * _sample();
        }

        var baseDelay = retryContext.PreviousRetryCount < WarmUp.Length
            ? WarmUp[retryContext.PreviousRetryCount]
            : MaxDelay;
        return Jitter(baseDelay, _sample());
    }

    /// <summary>
    /// Shortens <paramref name="delay"/> by up to <see cref="JitterFraction"/> of itself, so the result
    /// lies in [70 %, 100 %] of <paramref name="delay"/> and never past it. Shared by the reconnect
    /// schedule and the service's own start and restart backoff.
    /// </summary>
    /// <param name="delay">The un-jittered delay.</param>
    /// <param name="sample">A uniform sample in [0, 1); 0 keeps the delay unchanged.</param>
    /// <returns>The jittered delay.</returns>
    internal static TimeSpan Jitter(TimeSpan delay, double sample) =>
        delay * (1 - JitterFraction * Math.Clamp(sample, 0, 1));

    /// <summary>
    /// Whether a connection failure is the server refusing authentication: an HTTP 401 or 403 answer
    /// (the WebSocket handshake, rethrown with its status by the connection's socket factory), found on the exception, its inner exceptions, or an aggregate's members.
    /// </summary>
    /// <param name="exception">The failure, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the server answered 401 or 403.</returns>
    internal static bool IsAuthenticationRefused(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                return aggregate.InnerExceptions.Any(IsAuthenticationRefused);
            }
        }

        return false;
    }
}
