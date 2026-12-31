using System.Globalization;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Infrastructure.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Concurrency;

/// <summary>
/// Redis-backed <see cref="IDistributedLock"/>: the standard <c>SET key token NX PX ttl</c> lock.
/// <para>
/// Acquisition is a single atomic <c>SET</c> with <see cref="When.NotExists"/> and an expiry, so
/// exactly one replica can win a key, and a holder that crashes releases it by expiry rather than
/// wedging it forever. Release runs a compare-and-delete script against the owner token, so a
/// caller whose TTL already lapsed cannot delete the entry a different replica now owns.
/// </para>
/// </summary>
/// <remarks>
/// Single-instance semantics deliberately: this is the one-Redis lock, not Redlock. It inherits
/// Redis's failover behavior, which is why <see cref="IDistributedLock"/> is documented as
/// best-effort. During an outage every command goes through the connection's
/// <see cref="RedisOutageGuard"/>, so an attempt over a lost connection fails at once instead of
/// waiting out the client timeout again; the exception is the one an unreachable server raises.
/// </remarks>
internal sealed partial class RedisDistributedLock(
    IConnectionMultiplexer connectionMultiplexer,
    ILogger<RedisDistributedLock> logger,
    CacheKeyNamespace? keyNamespace = null,
    TimeProvider? timeProvider = null) : IDistributedLock
{
    /// <summary>Keyspace prefix, so locks cannot collide with cache entries in a shared instance.</summary>
    private const string KeyPrefix = "lock:";

    /// <summary>
    /// Compare-and-delete. Deleting without the comparison would let a caller whose lock already
    /// expired free the next holder's lock, which is exactly the double-execution this prevents.
    /// </summary>
    private const string ReleaseScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    /// <summary>Gap between acquisition attempts while waiting for a holder to release.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private readonly CacheKeyNamespace _keys = keyNamespace ?? CacheKeyNamespace.None;
    private readonly RedisOutageGuard _guard = new(connectionMultiplexer, timeProvider);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryAcquireAsync(
        string key,
        TimeSpan ttl,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);

        RedisKey redisKey = _keys.Qualify(string.Concat(KeyPrefix, key));

        // Random per acquisition: the release script matches on it, which is what makes a release
        // owner-scoped instead of "delete whatever is there now".
        RedisValue token = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

        var startedAt = _timeProvider.GetTimestamp();

        while (true)
        {
            var acquired = await _guard
                .SendAsync(() => _guard.Database.StringSetAsync(redisKey, token, ttl, keepTtl: false, When.NotExists, CommandFlags.None), cancellationToken)
                .ConfigureAwait(false);

            if (acquired)
            {
                return new RedisLockHandle(_guard, redisKey, token, logger);
            }

            if (_timeProvider.GetElapsedTime(startedAt) >= wait)
            {
                return null;
            }

            await Task.Delay(PollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Distributed lock '{Key}' had already expired when its holder released it: the guarded section ran longer than the lock's time-to-live and was not exclusive for all of it.")]
    private static partial void LogLockAlreadyExpired(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Distributed lock '{Key}' could not be released; it expires on its own time-to-live, so the guarded section stays correct and the holder's work is not failed.")]
    private static partial void LogLockReleaseFailed(ILogger logger, string key, Exception exception);

    /// <summary>Releases exactly the acquisition it was created for, once.</summary>
    private sealed class RedisLockHandle(
        RedisOutageGuard guard,
        RedisKey key,
        RedisValue token,
        ILogger logger) : ILapsingLockHandle
    {
        private int _released;

        public ValueTask DisposeAsync() => ReleaseAsync(expiryExpected: false);

        public ValueTask ReleaseAfterExpectedExpiryAsync() => ReleaseAsync(expiryExpected: true);

        private async ValueTask ReleaseAsync(bool expiryExpected)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            // The release runs after the guarded work (an idempotent action that already committed
            // and stored its response, a password-reset token that was already redeemed), so a Redis
            // fault here must not turn that work into a failure. The lock expires on its own TTL,
            // which keeps the guarded section correct; RedisTimeoutException is not a RedisException,
            // hence the broad catch, logged rather than swallowed silently.
            try
            {
                RedisResult result = await guard
                    .SendAsync(() => guard.Database.ScriptEvaluateAsync(ReleaseScript, [key], [token], CommandFlags.None))
                    .ConfigureAwait(false);

                // 0 means the key was gone or held by someone else, i.e. this holder's TTL lapsed
                // mid-section. Nothing to release, but worth surfacing: the section was not exclusive.
                // A holder that keeps the lock for its whole TTL on purpose says so and is not reported.
                if ((long)result == 0 && !expiryExpected)
                {
                    LogLockAlreadyExpired(logger, key.ToString());
                }
            }
#pragma warning disable CA1031 // Do not catch general exception types: the release is best-effort by contract (IDistributedLock) and logs the fault
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogLockReleaseFailed(logger, key.ToString(), ex);
            }
        }
    }
}
