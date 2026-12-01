using System.Collections.Concurrent;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Caching;

/// <summary>
/// Process-local <see cref="ICounterStore"/>: the store of a host with no Redis, and the fallback the
/// Redis store counts in while Redis is unreachable.
/// </summary>
/// <remarks>
/// <para>
/// Atomic per key: every change is one compare-and-swap of an immutable window record
/// (<see cref="ConcurrentDictionary{TKey,TValue}.AddOrUpdate(TKey, Func{TKey, TValue}, Func{TKey, TValue, TValue})"/>),
/// so concurrent increments never overwrite each other. The window's end is fixed by the increment
/// that opens it and is never moved by a later one.
/// </para>
/// <para>
/// Ended windows are dropped when their key is next touched, and swept from the table once per
/// <see cref="SweepInterval"/> increments, so keys that are never touched again (one per client IP
/// or address) cannot grow the table without bound.
/// </para>
/// </remarks>
/// <param name="timeProvider">Clock for the window arithmetic; <see cref="TimeProvider.System"/> when omitted.</param>
internal sealed class InMemoryCounterStore(TimeProvider? timeProvider = null) : ICounterStore
{
    /// <summary>Ended windows are swept from the table once per this many increments.</summary>
    internal const int SweepInterval = 1024;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, CounterWindow> _counters = new(StringComparer.Ordinal);
    private int _incrementsSinceSweep;

    /// <summary>Gets the number of counters held, ended windows not yet swept included.</summary>
    internal int Count => _counters.Count;

    /// <inheritdoc />
    public Task<long> IncrementAsync(string key, TimeSpan window, CancellationToken cancellationToken = default) =>
        Task.FromResult(Increment(key, window));

    /// <inheritdoc />
    public Task<long> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);

        var now = _timeProvider.GetUtcNow();
        return Task.FromResult(_counters.TryGetValue(key, out var current) && now < current.EndsAt ? current.Count : 0L);
    }

    /// <inheritdoc />
    public Task ResetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);

        _counters.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    /// <summary>The increment, synchronous: the store never waits on anything.</summary>
    /// <param name="key">The counter key.</param>
    /// <param name="window">The window a new counter lives for.</param>
    /// <returns>The counter value after the increment.</returns>
    private long Increment(string key, TimeSpan window)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);

        var now = _timeProvider.GetUtcNow();
        var updated = _counters.AddOrUpdate(
            key,
            static (_, state) => new CounterWindow(1, state.Now + state.Window),
            static (_, current, state) => state.Now < current.EndsAt
                ? current with { Count = current.Count + 1 }
                : new CounterWindow(1, state.Now + state.Window),
            (Now: now, Window: window));

        if (Interlocked.Increment(ref _incrementsSinceSweep) % SweepInterval == 0)
        {
            Sweep(now);
        }

        return updated.Count;
    }

    /// <summary>Drops every window that ended at or before <paramref name="now"/>.</summary>
    /// <param name="now">The sweep instant.</param>
    private void Sweep(DateTimeOffset now)
    {
        foreach (var entry in _counters)
        {
            if (now >= entry.Value.EndsAt)
            {
                // Removes only the record that was seen, so a window reopened in between survives.
                _counters.TryRemove(entry);
            }
        }
    }

    /// <summary>One counter's value and the instant its window ends.</summary>
    /// <param name="Count">The increments counted in this window.</param>
    /// <param name="EndsAt">When the window ends; fixed by the increment that opened it.</param>
    private sealed record CounterWindow(long Count, DateTimeOffset EndsAt);
}
