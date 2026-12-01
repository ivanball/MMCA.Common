namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Atomic fixed-window counters for rate limits and brute-force throttles (ADR-029): login failure
/// counts, registration and token-request throttles. Kept apart from <see cref="ICacheService"/>
/// because a counter needs an atomic increment and an expiry anchored to its first increment, which
/// a cache entry written through a get and a set cannot give.
/// </summary>
/// <remarks>
/// <para>
/// <b>Fixed window.</b> The increment that creates a counter sets its lifetime to the window; later
/// increments never extend it, so a caller who keeps hitting a counter cannot hold it open, and the
/// allowance resets when the window that the first increment opened ends.
/// </para>
/// <para>
/// <b>Shared across replicas when Redis is registered.</b> The framework registers a Redis store when
/// an <c>IConnectionMultiplexer</c> is available and a process-local store otherwise, the same choice
/// <see cref="IDistributedLock"/> makes. A Redis fault never fails the caller: the Redis store logs a
/// warning (at most once a minute) and counts in this process until Redis answers again, so a limit
/// keeps applying per replica rather than either failing every request or switching off.
/// </para>
/// </remarks>
public interface ICounterStore
{
    /// <summary>
    /// Adds one to the counter and returns its new value. The increment that creates the counter
    /// sets its lifetime to <paramref name="window"/>; later increments leave the lifetime alone.
    /// </summary>
    /// <param name="key">The counter key.</param>
    /// <param name="window">The window the counter lives for, measured from its first increment.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The counter value after the increment.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="window"/> is zero or negative.</exception>
    Task<long> IncrementAsync(string key, TimeSpan window, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the counter without changing it, for a check that runs before the counted action (a
    /// registration limit read before the account is created, then incremented after).
    /// </summary>
    /// <param name="key">The counter key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The current value, or <c>0</c> when the counter does not exist or its window ended.</returns>
    Task<long> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the counter, so the next increment starts a new window at one (a successful sign-in
    /// clearing its failure count).
    /// </summary>
    /// <param name="key">The counter key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task ResetAsync(string key, CancellationToken cancellationToken = default);
}
