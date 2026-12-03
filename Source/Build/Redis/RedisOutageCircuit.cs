using System.Runtime.CompilerServices;
using StackExchange.Redis;

namespace MMCA.Common.Redis;

/// <summary>
/// A short open-circuit window around one Redis connection, shared by the two fail-soft Redis
/// counters: the counter store (<c>RedisCounterStore</c>, MMCA.Common.Infrastructure) and the
/// distributed rate limiter (<c>RedisFixedWindowRateLimiter</c>, MMCA.Common.API).
/// </summary>
/// <remarks>
/// <para>
/// Both counters already answer a Redis fault from a process-local fallback, but without a circuit
/// every call still waited for the client to give up first. With the StackExchange.Redis defaults
/// (commands queued while disconnected, a five-second asynchronous timeout) a measured call against an
/// unreachable server took about six seconds before falling back, on every call (C7). After a fault
/// the circuit opens for <see cref="OpenDuration"/>: callers skip Redis and use their fallback at
/// once. When the window has passed, exactly one caller probes Redis while the others keep the
/// fallback; a success closes the circuit, a fault opens it again.
/// </para>
/// <para>
/// One circuit per connection, because a fault is a property of the connection every partition and
/// key shares. A linked source like <see cref="RedisCounterScript"/>, so each package holds its own
/// copy of the table: the store and the limiter open their circuits independently.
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
