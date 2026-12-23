using System.Globalization;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Caching;

/// <summary>
/// Redis-backed <see cref="ICounterStore"/>: one plain Redis string per counter, incremented and given
/// its TTL by the same Lua script the distributed rate limiter runs
/// (<see cref="RedisCounterScript.Increment"/>), so the increment is atomic across replicas and only
/// the creating increment sets the expiry.
/// </summary>
/// <remarks>
/// <para>
/// <b>Keys</b> live under their own <c>ctr:</c> segment inside the cache namespace
/// (<c>{prefix}ctr:{key}</c>), disjoint from the cache entries (<c>hc:</c>), the generation tokens
/// (<c>hcg:</c>), the locks (<c>lock:</c>) and the rate-limit windows (<c>rl:</c>), so a counter can
/// never meet a value another writer stored in a format it cannot read. Counters are plain strings,
/// never <c>IDistributedCache</c> hashes, which is what lets <c>INCRBY</c> work on them.
/// </para>
/// <para>
/// <b>Fault behavior</b> follows the distributed rate limiter's: a Redis fault never fails the caller
/// and is logged at warning level at most once a minute across the process. Instead of answering a
/// count of zero (which would switch every limit off for the outage), the call is served by the
/// process-local <see cref="InMemoryCounterStore"/>, so each replica keeps enforcing its limits on
/// what it saw itself until Redis answers again. The caller's own cancellation still propagates.
/// </para>
/// <para>
/// A fault also opens the connection's <see cref="RedisOutageCircuit"/>: for its window every call
/// goes straight to the fallback instead of waiting out the client timeout again, and one call
/// probes Redis when the window has passed.
/// </para>
/// </remarks>
internal sealed partial class RedisCounterStore : ICounterStore
{
    /// <summary>The segment every counter key lives under, inside the cache namespace.</summary>
    internal const string KeyspaceSegment = "ctr:";

    /// <summary>The minute this process last logged a fault in, so an outage logs once a minute.</summary>
    private static long _lastLoggedFaultMinute = -1;

    private readonly IConnectionMultiplexer _connection;
    private readonly CacheKeyNamespace _keys;
    private readonly InMemoryCounterStore _fallback;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly RedisOutageCircuit _circuit;

    /// <summary>Initializes a new instance of the <see cref="RedisCounterStore"/> class.</summary>
    /// <param name="connection">The shared Redis connection.</param>
    /// <param name="logger">Receives the fault warning.</param>
    /// <param name="keyNamespace">The namespace qualifying every counter key.</param>
    /// <param name="timeProvider">Clock for the fault-log throttle and the fallback store.</param>
    public RedisCounterStore(
        IConnectionMultiplexer connection,
        ILogger<RedisCounterStore> logger,
        CacheKeyNamespace? keyNamespace = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(logger);

        _connection = connection;
        _logger = logger;
        _keys = keyNamespace ?? CacheKeyNamespace.None;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _fallback = new InMemoryCounterStore(_timeProvider);
        _circuit = RedisOutageCircuit.For(connection);
    }

    /// <inheritdoc />
    public async Task<long> IncrementAsync(string key, TimeSpan window, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        // EXPIRE takes whole seconds; round up so a sub-second window still expires.
        var ttlSeconds = (long)Math.Max(1, Math.Ceiling(window.TotalSeconds));

        if (!_circuit.ShouldAttempt(_timeProvider))
        {
            return await _fallback.IncrementAsync(key, window, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var result = await _connection.GetDatabase()
                .ScriptEvaluateAsync(RedisCounterScript.Increment, [RedisKeyOf(key)], [1, ttlSeconds])
                .ConfigureAwait(false);
            _circuit.RecordSuccess();
            return (long)result;
        }
        catch (Exception ex) when (IsFault(ex, cancellationToken))
        {
            LogFault(ex);
            return await _fallback.IncrementAsync(key, window, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<long> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_circuit.ShouldAttempt(_timeProvider))
        {
            return await _fallback.GetAsync(key, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var stored = await _connection.GetDatabase().StringGetAsync(RedisKeyOf(key)).ConfigureAwait(false);
            _circuit.RecordSuccess();
            return stored.IsNullOrEmpty ? 0 : long.Parse(stored.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (IsFault(ex, cancellationToken))
        {
            LogFault(ex);
            return await _fallback.GetAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task ResetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();

        // The fallback copy goes too, so a count taken during an outage cannot outlive a reset.
        await _fallback.ResetAsync(key, cancellationToken).ConfigureAwait(false);

        if (!_circuit.ShouldAttemptWhenConnected(_connection, _timeProvider))
        {
            return;
        }

        try
        {
            await _connection.GetDatabase().KeyDeleteAsync(RedisKeyOf(key)).ConfigureAwait(false);
            _circuit.RecordSuccess();
        }
        catch (Exception ex) when (IsFault(ex, cancellationToken))
        {
            LogFault(ex);
        }
    }

    /// <summary>
    /// Every failure counts as a Redis fault except the caller's own cancellation. A cancellation the
    /// caller did not request (a client-side timeout) is a fault.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns><see langword="true"/> when the call falls back rather than propagating.</returns>
    private static bool IsFault(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    /// <summary>The Redis key of a counter: <c>{prefix}ctr:{key}</c>.</summary>
    /// <param name="key">The caller's counter key.</param>
    /// <returns>The qualified Redis key.</returns>
    private RedisKey RedisKeyOf(string key) => _keys.Qualify(string.Concat(KeyspaceSegment, key));

    /// <summary>
    /// Opens the circuit, unless the failure is an error reply (a server out of memory still answers),
    /// and logs the fault, at most once per minute across the process.
    /// </summary>
    /// <param name="exception">The failure.</param>
    private void LogFault(Exception exception)
    {
        if (exception is not RedisServerException)
        {
            _circuit.RecordFault(_timeProvider);
        }

        var minute = _timeProvider.GetUtcNow().ToUnixTimeSeconds() / 60;
        if (Interlocked.Exchange(ref _lastLoggedFaultMinute, minute) != minute)
        {
            LogRedisUnavailable(_logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Counter store cannot reach Redis; counting in this process until it recovers, so rate limits and lockouts apply per replica in the meantime.")]
    private static partial void LogRedisUnavailable(ILogger logger, Exception exception);
}
