using System.Runtime.CompilerServices;
using StackExchange.Redis;

namespace MMCA.Common.Redis;

/// <summary>
/// A short open-circuit window around one Redis connection, shared by everything that degrades during
/// a Redis outage: the counter store (<c>RedisCounterStore</c>), the two-level cache and the
/// distributed lock (all MMCA.Common.Infrastructure), and the distributed rate limiter
/// (<c>RedisFixedWindowRateLimiter</c>, MMCA.Common.API).
/// </summary>
/// <remarks>
/// <para>
/// Each of them has an answer without Redis, but without a circuit every call waits for the client to
/// give up first (it queues commands while disconnected, until the command timeout). After a fault
/// the circuit opens for <see cref="OpenDuration"/>: callers skip Redis and use their fallback at
/// once. When the window has passed, exactly one caller probes Redis while the others keep the
/// fallback; a success closes the circuit, a fault opens it again.
/// </para>
/// <para>
/// One circuit per connection, because a fault is a property of the connection every partition and
/// key shares. A linked source like <see cref="RedisCounterScript"/>, so each package holds its own
/// copy of the table: MMCA.Common.Infrastructure and the limiter open their circuits independently.
/// </para>
/// </remarks>
internal sealed class RedisOutageCircuit
{
    /// <summary>How long the circuit stays open after a fault before one caller probes Redis again.</summary>
    internal static readonly TimeSpan OpenDuration = TimeSpan.FromSeconds(10);

    private static readonly ConditionalWeakTable<IConnectionMultiplexer, RedisOutageCircuit> Circuits = [];

    /// <summary>UTC ticks until which the circuit is open; zero while it is closed.</summary>
    private long _openUntilTicks;

    /// <summary>Gets the circuit of a connection, creating it closed on first use.</summary>
    /// <param name="connection">The Redis connection.</param>
    /// <returns>The connection's circuit.</returns>
    internal static RedisOutageCircuit For(IConnectionMultiplexer connection) =>
        Circuits.GetValue(connection, static _ => new RedisOutageCircuit());

    /// <summary>
    /// Whether the caller should send its command to Redis: always while the circuit is closed, never
    /// while it is open, and for exactly one caller once the open window has passed (that caller's
    /// attempt re-arms the window, so concurrent callers keep the fallback until it reports).
    /// </summary>
    /// <param name="timeProvider">The clock.</param>
    /// <returns><see langword="true"/> to call Redis; <see langword="false"/> to use the fallback.</returns>
    internal bool ShouldAttempt(TimeProvider timeProvider)
    {
        var openUntil = Volatile.Read(ref _openUntilTicks);
        if (openUntil == 0)
        {
            return true;
        }

        var now = timeProvider.GetUtcNow().UtcTicks;
        return now >= openUntil
            && Interlocked.CompareExchange(ref _openUntilTicks, now + OpenDuration.Ticks, openUntil) == openUntil;
    }

    /// <summary>
    /// Whether a command that has no equal fallback should be sent: as <see cref="ShouldAttempt"/>, and
    /// also while the circuit is open as long as the client reports a connection. The open circuit is a
    /// suspicion; a marker not read or a removal not sent is a wrong answer.
    /// </summary>
    /// <param name="connection">The Redis connection.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <returns><see langword="true"/> to call Redis.</returns>
    internal bool ShouldAttemptWhenConnected(IConnectionMultiplexer connection, TimeProvider timeProvider) =>
        connection.IsConnected || ShouldAttempt(timeProvider);

    /// <summary>Closes the circuit after Redis answered.</summary>
    internal void RecordSuccess()
    {
        if (Volatile.Read(ref _openUntilTicks) != 0)
        {
            Volatile.Write(ref _openUntilTicks, 0);
        }
    }

    /// <summary>Opens the circuit for <see cref="OpenDuration"/> after a Redis fault.</summary>
    /// <param name="timeProvider">The clock.</param>
    internal void RecordFault(TimeProvider timeProvider) =>
        Volatile.Write(ref _openUntilTicks, timeProvider.GetUtcNow().UtcTicks + OpenDuration.Ticks);
}
