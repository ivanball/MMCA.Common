using System.Diagnostics;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Redis;
using StackExchange.Redis;

namespace MMCA.Common.API.RateLimiting;

/// <summary>
/// A <see cref="RateLimiter"/> that counts a fixed one-minute window in Redis, so every instance
/// behind a load balancer shares one allowance per partition instead of each getting its own.
/// Selected by <c>RateLimitingSettings.Distributed</c> for the global limiter, the anonymous hub
/// partition, the <c>mcp</c> policy, the per-tool MCP limit, the <c>wellknown</c> policy and the
/// <c>auth-ip</c> policy; when no
/// <see cref="IConnectionMultiplexer"/> is registered the caller falls back to the in-memory limiters
/// instead.
/// <para>
/// <b>Layering:</b> this lives in MMCA.Common.API rather than behind an abstraction implemented in
/// Infrastructure because API already references Infrastructure (which owns the
/// StackExchange.Redis dependency), so using the client here adds no new dependency edge and
/// breaks no rule in <c>MMCA.Common.LayerEnforcement.targets</c>. An extra interface plus an
/// Infrastructure implementation would buy nothing but indirection: the limiter is a presentation
/// concern that only the framework's partitions construct (the HTTP rate-limiting middleware and the
/// per-tool MCP limit).
/// </para>
/// <para>
/// <b>Storage:</b> one key per partition per window, <c>rl:{partitionKey}:{unixMinute}</c>, where the
/// framework partition key is <c>{application namespace}:{scope}:{partition}</c> so two MMCA
/// applications sharing one Redis do not share a counter by default (the namespace is
/// <c>Cache:KeyPrefix</c> when set, else <c>Application:Namespace</c>, else the host's application
/// name; hosts that resolve the same namespace share counters),
/// incremented and given a TTL slightly longer than the window on the increment that creates it.
/// The increment and the TTL run in ONE Lua script (<see cref="RedisCounterScript.Increment"/>, shared
/// with the framework's counter store), so no failure
/// between them can leave a key with no expiry. Keys expire on their own, so nothing has to sweep
/// them, and a window rollover is a new key rather than a reset. The counter is not transactional
/// with the permit decision (increment then compare), which can let a burst arriving in the same
/// instant overshoot the limit slightly; that is the accepted trade for one round trip per request.
/// </para>
/// <para>
/// <b>Fail open:</b> any Redis fault permits the request and logs at warning level, at most once
/// per window across the process. Rate limiting protects capacity; it must never become the reason
/// an otherwise healthy request is rejected. A fault also opens the connection's
/// <see cref="RedisOutageCircuit"/>: for its window every request takes the fault answer at once
/// instead of waiting out the client timeout again, and one request probes Redis when it has passed.
/// An error Redis answers (<see cref="RedisServerException"/>: out of memory, a wrong type) gets the
/// fault answer for that request only: the reply proves Redis is reachable, so it closes the circuit
/// and the next request asks Redis again.
/// </para>
/// <para>
/// <b>Count locally instead</b> (the <c>auth-ip</c> and <c>mcp</c> policies and the per-tool MCP limit):
/// a login throttle, or a limit on calls that can drive a paid model, that fails open for the length
/// of an outage is a worse trade than one that keeps counting in this process, so a
/// limiter built with a local fallback answers a Redis fault from a per-instance count of the same
/// window, rejected with the same Retry-After hint, until Redis answers again.
/// </para>
/// </summary>
public sealed partial class RedisFixedWindowRateLimiter : RateLimiter
{
    /// <summary>
    /// The key's TTL in seconds. The skew past the window length covers clock drift between
    /// instances: an early-expiring key would hand the partition a fresh allowance inside the same
    /// window.
    /// </summary>
    internal const int KeyTtlSeconds = 65;

    /// <summary>
    /// The window this process last logged a Redis fault for, so a dead Redis produces one warning
    /// a minute rather than one per request. Static (rather than per instance) because a fault is a
    /// property of the connection, which every partition shares.
    /// </summary>
    private static long _lastLoggedFailureWindow = -1;

    private readonly IConnectionMultiplexer _connection;
    private readonly string _partitionKey;
    private readonly int _permitLimit;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly bool _countLocallyOnFault;
    private readonly RedisOutageCircuit _circuit;

    /// <summary>Guards the local fallback window and its count.</summary>
    private readonly Lock _localGate = new();

    private long _lastUsedTimestamp = Stopwatch.GetTimestamp();

    /// <summary>The window the local fallback count belongs to.</summary>
    private long _localWindow = -1;

    /// <summary>Permits granted from the local fallback in <see cref="_localWindow"/>.</summary>
    private long _localCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisFixedWindowRateLimiter"/> class.
    /// </summary>
    /// <param name="connection">The shared Redis connection multiplexer.</param>
    /// <param name="partitionKey">
    /// The partition this limiter counts, already scoped by the caller (e.g. <c>{namespace}:global:alice</c>)
    /// so two policies limiting the same user never share one counter.
    /// </param>
    /// <param name="permitLimit">Permits allowed per one-minute window.</param>
    /// <param name="logger">Logger for the fail-open warning.</param>
    /// <param name="timeProvider">
    /// Clock used to compute the window stamp. Defaults to <see cref="TimeProvider.System"/>;
    /// tests substitute it to pin a window.
    /// </param>
    public RedisFixedWindowRateLimiter(
        IConnectionMultiplexer connection,
        string partitionKey,
        int permitLimit,
        ILogger logger,
        TimeProvider? timeProvider = null)
        : this(connection, partitionKey, permitLimit, logger, timeProvider, countLocallyOnFault: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisFixedWindowRateLimiter"/> class, choosing what
    /// a Redis fault does.
    /// </summary>
    /// <param name="connection">The shared Redis connection multiplexer.</param>
    /// <param name="partitionKey">The partition this limiter counts, already scoped by the caller.</param>
    /// <param name="permitLimit">Permits allowed per one-minute window.</param>
    /// <param name="logger">Logger for the fault warning.</param>
    /// <param name="timeProvider">Clock used to compute the window stamp.</param>
    /// <param name="countLocallyOnFault">
    /// <see langword="true"/> to answer a Redis fault from a per-instance count of the same window;
    /// <see langword="false"/> to permit the request (fail open).
    /// </param>
    internal RedisFixedWindowRateLimiter(
        IConnectionMultiplexer connection,
        string partitionKey,
        int permitLimit,
        ILogger logger,
        TimeProvider? timeProvider,
        bool countLocallyOnFault)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        ArgumentOutOfRangeException.ThrowIfLessThan(permitLimit, 1);
        ArgumentNullException.ThrowIfNull(logger);

        _connection = connection;
        _partitionKey = partitionKey;
        _permitLimit = permitLimit;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _countLocallyOnFault = countLocallyOnFault;
        _circuit = RedisOutageCircuit.For(connection);
    }

    /// <summary>
    /// How long this partition has gone unused, so the owning
    /// <see cref="PartitionedRateLimiter{TResource}"/> can evict it. Reported rather than left
    /// <see langword="null"/> because partition keys embed user identity: never reporting idleness
    /// would grow the partition table with one entry per user seen since start-up.
    /// </summary>
    public override TimeSpan? IdleDuration =>
        Stopwatch.GetElapsedTime(Volatile.Read(ref _lastUsedTimestamp));

    /// <summary>
    /// Returns <see langword="null"/>: the counter lives in Redis, and reporting it would cost a
    /// round trip per call for a diagnostic the middleware does not require.
    /// </summary>
    /// <returns>Always <see langword="null"/>.</returns>
    public override RateLimiterStatistics? GetStatistics() => null;

    /// <summary>
    /// Synchronous acquisition never decides: it returns a lease that is NOT acquired, without
    /// touching Redis, so the caller falls through to <see cref="RateLimiter.AcquireAsync"/>, where
    /// the shared counter makes the real decision.
    /// <para>
    /// This is load-bearing for the ASP.NET Core rate-limiting middleware, which calls the
    /// synchronous <c>AttemptAcquire</c> FIRST on every request and calls <c>AcquireAsync</c> only
    /// when that lease is not acquired, disposing the synchronous lease without reading its
    /// metadata. Granting here would admit every request uncounted, so the limit would never be
    /// enforced; deciding here would block a request thread on a Redis round trip. A caller that
    /// uses only the synchronous path is therefore always refused: the middleware and the per-tool MCP
    /// limit, both asynchronous, are the supported consumers.
    /// </para>
    /// </summary>
    /// <param name="permitCount">The permits requested.</param>
    /// <returns>A lease that is not acquired and carries no metadata.</returns>
    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        Volatile.Write(ref _lastUsedTimestamp, Stopwatch.GetTimestamp());
        return RedisRateLimitLease.Undecided;
    }

    /// <inheritdoc />
    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount,
        CancellationToken cancellationToken)
    {
        Volatile.Write(ref _lastUsedTimestamp, Stopwatch.GetTimestamp());

        if (permitCount > _permitLimit)
        {
            // No retry-after hint: no later window can hold a request larger than the whole
            // allowance, so telling the client when to come back would be a lie.
            return RedisRateLimitLease.Rejected(retryAfter: null);
        }

        var now = _timeProvider.GetUtcNow();
        var window = now.ToUnixTimeSeconds() / 60;
        var key = string.Create(CultureInfo.InvariantCulture, $"rl:{_partitionKey}:{window}");

        if (!_circuit.ShouldAttempt(_timeProvider))
        {
            // Redis faulted moments ago: answer as a fault would, without waiting on it again. The
            // fault that opened the circuit already logged.
            return _countLocallyOnFault ? AcquireLocally(permitCount, now, window) : RedisRateLimitLease.Acquired;
        }

        try
        {
            var database = _connection.GetDatabase();
            var result = await database.ScriptEvaluateAsync(
                RedisCounterScript.Increment,
                [key],
                [permitCount, KeyTtlSeconds]).ConfigureAwait(false);
            var count = (long)result;
            _circuit.RecordSuccess();

            return count <= _permitLimit
                ? RedisRateLimitLease.Acquired
                : RedisRateLimitLease.Rejected(TimeUntilNextWindow(now, window));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is RedisServerException)
            {
                // An error reply is an answer: this request falls back, the outage circuit closes.
                _circuit.RecordSuccess();
            }
            else
            {
                _circuit.RecordFault(_timeProvider);
            }

            var firstInWindow = Interlocked.Exchange(ref _lastLoggedFailureWindow, window) != window;

            if (_countLocallyOnFault)
            {
                if (firstInWindow)
                {
                    LogRedisUnavailableCountingLocally(_logger, _partitionKey, ex);
                }

                return AcquireLocally(permitCount, now, window);
            }

            if (firstInWindow)
            {
                LogRedisUnavailable(_logger, _partitionKey, ex);
            }

            return RedisRateLimitLease.Acquired;
        }
    }

    /// <summary>
    /// The per-instance answer to a Redis fault: counts <paramref name="permitCount"/> against this
    /// process's own tally of <paramref name="window"/>, which restarts at zero when the window rolls
    /// over, and rejects past the limit with the same hint the Redis path gives.
    /// </summary>
    /// <param name="permitCount">The permits requested.</param>
    /// <param name="now">The instant the window was read at.</param>
    /// <param name="window">The unix minute the request is counted in.</param>
    /// <returns>The lease.</returns>
    private RedisRateLimitLease AcquireLocally(int permitCount, DateTimeOffset now, long window)
    {
        lock (_localGate)
        {
            if (_localWindow != window)
            {
                _localWindow = window;
                _localCount = 0;
            }

            if (_localCount + permitCount > _permitLimit)
            {
                return RedisRateLimitLease.Rejected(TimeUntilNextWindow(now, window));
            }

            _localCount += permitCount;
            return RedisRateLimitLease.Acquired;
        }
    }

    /// <summary>
    /// The time left until the window after <paramref name="window"/> opens, which is when a rejected
    /// partition's allowance resets: <c>(window + 1) * 60 - now</c>, in the same unix-minute arithmetic
    /// the key uses.
    /// </summary>
    /// <param name="now">The instant the window was read at.</param>
    /// <param name="window">The unix minute the request was counted in.</param>
    /// <returns>The time until the next window starts.</returns>
    internal static TimeSpan TimeUntilNextWindow(DateTimeOffset now, long window) =>
        DateTimeOffset.FromUnixTimeSeconds((window + 1) * 60) - now;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Distributed rate limiting is failing open for partition '{PartitionKey}': the Redis counter is unreachable, so requests are permitted uncounted until it recovers")]
    private static partial void LogRedisUnavailable(ILogger logger, string partitionKey, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Distributed rate limiting cannot reach Redis for partition '{PartitionKey}': counting in this process until it recovers, so the limit applies per instance meanwhile")]
    private static partial void LogRedisUnavailableCountingLocally(ILogger logger, string partitionKey, Exception exception);
}

/// <summary>
/// The leases <see cref="RedisFixedWindowRateLimiter"/> hands out. <see cref="Acquired"/> and
/// <see cref="Undecided"/> are stateless and carry no metadata, so one shared instance of each serves
/// every request. A rejection is allocated per call because it carries
/// <see cref="MetadataName.RetryAfter"/>: the time until the partition's window resets, which the
/// rate-limiter <c>OnRejected</c> callback turns into the 429's <c>Retry-After</c> header.
/// </summary>
internal sealed class RedisRateLimitLease : RateLimitLease
{
    private static readonly string[] RetryAfterMetadataNames = [MetadataName.RetryAfter.Name];

    /// <summary>The lease returned when the request is permitted.</summary>
    internal static readonly RedisRateLimitLease Acquired = new(isAcquired: true, retryAfter: null);

    /// <summary>
    /// The lease the synchronous path returns. Not acquired, so the middleware falls through to the
    /// asynchronous path; kept distinct from a rejection because nothing was counted and nothing was
    /// refused, so it carries no retry-after metadata.
    /// </summary>
    internal static readonly RedisRateLimitLease Undecided = new(isAcquired: false, retryAfter: null);

    private readonly TimeSpan? _retryAfter;

    private RedisRateLimitLease(bool isAcquired, TimeSpan? retryAfter)
    {
        IsAcquired = isAcquired;
        _retryAfter = retryAfter;
    }

    /// <inheritdoc />
    public override bool IsAcquired { get; }

    /// <inheritdoc />
    public override IEnumerable<string> MetadataNames => _retryAfter is null ? [] : RetryAfterMetadataNames;

    /// <summary>
    /// Creates the lease returned when the window's allowance is exhausted.
    /// </summary>
    /// <param name="retryAfter">
    /// The time until the window resets, or <see langword="null"/> when no later window can satisfy
    /// the request.
    /// </param>
    /// <returns>A lease that is not acquired.</returns>
    internal static RedisRateLimitLease Rejected(TimeSpan? retryAfter) => new(isAcquired: false, retryAfter);

    /// <inheritdoc />
    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
        if (_retryAfter is { } retryAfter
            && string.Equals(metadataName, MetadataName.RetryAfter.Name, StringComparison.Ordinal))
        {
            metadata = retryAfter;
            return true;
        }

        metadata = null;
        return false;
    }
}
