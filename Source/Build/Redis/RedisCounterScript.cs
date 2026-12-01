namespace MMCA.Common.Redis;

/// <summary>
/// The fixed-window counter increment both Redis counters run: the distributed rate limiter
/// (<c>RedisFixedWindowRateLimiter</c>, MMCA.Common.API) and the counter store
/// (<c>RedisCounterStore</c>, MMCA.Common.Infrastructure).
/// </summary>
/// <remarks>
/// One source file, compiled as an internal type into each of the two packages through a
/// <c>Compile Include ... Link</c> in its project file, the precedent
/// <c>RemainingWindowFixedWindowRateLimiter</c> set. A linked source rather than a reference because
/// the two owners sit in different layers: Infrastructure must not reference API, and the script is
/// too small to justify a public type in a shared package.
/// </remarks>
internal static class RedisCounterScript
{
    /// <summary>
    /// Increments a counter and, on the increment that created the key, sets its TTL, as one atomic
    /// server-side step. <c>KEYS[1]</c> is the counter key, <c>ARGV[1]</c> the amount to add and
    /// <c>ARGV[2]</c> the TTL in seconds; returns the new count. Only the creating increment sets the
    /// TTL: re-stamping it on every call would slide the window forward for a caller who keeps
    /// hitting it, so the allowance would never reset. Uses no command newer than Redis 2.6.
    /// </summary>
    internal const string Increment =
        "local count = redis.call('INCRBY', KEYS[1], ARGV[1]) "
        + "if count <= tonumber(ARGV[1]) then redis.call('EXPIRE', KEYS[1], ARGV[2]) end "
        + "return count";
}
