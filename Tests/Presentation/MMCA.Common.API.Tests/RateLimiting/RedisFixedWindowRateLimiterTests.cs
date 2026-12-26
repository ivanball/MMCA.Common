using System.Globalization;
using System.Threading.RateLimiting;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.API.Tests.Startup.Auth;
using Moq;
using StackExchange.Redis;

namespace MMCA.Common.API.Tests.RateLimiting;

/// <summary>
/// Unit tests for the shared-counter rate limiter. The load-bearing decisions are the permit
/// comparison, the one-shot TTL on the key that opens a window, and the fail-open posture on a
/// Redis fault: a limiter that failed closed would turn a cache outage into a site-wide 429 storm.
/// </summary>
public sealed class RedisFixedWindowRateLimiterTests
{
    private static readonly DateTimeOffset FixedInstant = new(2026, 1, 1, 12, 34, 56, TimeSpan.Zero);

    [Fact]
    public async Task AcquireAsync_WhenCountIsInsideTheLimit_Permits()
    {
        var (connection, database) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        lease.IsAcquired.Should().BeTrue();
        database.Verify(
            d => d.ScriptEvaluateAsync(
                It.IsAny<string>(),
                It.IsAny<RedisKey[]>(),
                It.Is<RedisValue[]>(values => values[0] == 1L),
                It.IsAny<CommandFlags>()),
            Times.Once);
    }

    [Fact]
    public async Task AcquireAsync_AtExactlyTheLimit_StillPermits()
    {
        var (connection, _) = CreateConnection(incrementResult: 5);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        lease.IsAcquired.Should().BeTrue();
    }

    [Fact]
    public async Task AcquireAsync_PastTheLimit_Rejects()
    {
        var (connection, _) = CreateConnection(incrementResult: 6);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        lease.IsAcquired.Should().BeFalse();
    }

    // The rejection names the time to the end of the current one-minute window, so the 429 can tell
    // the client when its allowance resets. FixedInstant is 12:34:56, four seconds before 12:35:00.
    [Fact]
    public async Task AcquireAsync_PastTheLimit_CarriesTheTimeToTheEndOfTheWindow()
    {
        var (connection, _) = CreateConnection(incrementResult: 6);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        lease.IsAcquired.Should().BeFalse();
        lease.MetadataNames.Should().Equal(MetadataName.RetryAfter.Name);
        lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter).Should().BeTrue();
        retryAfter.Should().Be(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task AcquireAsync_PastTheLimitEarlyInAWindow_WaitsOutTheRestOfIt()
    {
        var (connection, _) = CreateConnection(incrementResult: 6);
        var instant = new DateTimeOffset(2026, 1, 1, 12, 34, 0, 250, TimeSpan.Zero);
        await using var sut = new RedisFixedWindowRateLimiter(
            connection.Object, "global:alice", 5, NullLogger.Instance, new FakeTimeProvider(instant));

        using var lease = await sut.AcquireAsync();

        lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter).Should().BeTrue();
        retryAfter.Should().Be(TimeSpan.FromMilliseconds(59_750));
    }

    // Each rejection carries its own hint, so it cannot be a shared instance.
    [Fact]
    public async Task AcquireAsync_EachRejectionIsItsOwnLease()
    {
        var (connection, _) = CreateConnection(incrementResult: 6);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var first = await sut.AcquireAsync();
        using var second = await sut.AcquireAsync();

        first.Should().NotBeSameAs(second);
    }

    [Fact]
    public async Task AcquireAsync_WhenPermitted_CarriesNoMetadata()
    {
        var (connection, _) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        lease.MetadataNames.Should().BeEmpty();
        lease.TryGetMetadata(MetadataName.RetryAfter, out _).Should().BeFalse();
    }

    // No later window can hold a request larger than the whole allowance, so no hint is given.
    [Fact]
    public async Task AcquireAsync_WhenPermitCountExceedsTheLimit_CarriesNoRetryAfter()
    {
        var (connection, _) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync(permitCount: 6);

        lease.TryGetMetadata(MetadataName.RetryAfter, out _).Should().BeFalse();
    }

    [Fact]
    public async Task AttemptAcquire_CarriesNoRetryAfter()
    {
        var (connection, _) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = sut.AttemptAcquire();

        lease.TryGetMetadata(MetadataName.RetryAfter, out _).Should().BeFalse(
            "the synchronous path refused nothing, so it has no window to report");
    }

    // Only the increment that CREATES the window's key sets its TTL. Re-stamping the expiry on
    // every request would slide the window forward for a caller who keeps hitting it, so the key
    // would never expire and the allowance would never reset. The TTL now rides the increment's own
    // script (L203), so what is pinned here is the TTL argument and the script's create-only guard.
    [Fact]
    public async Task AcquireAsync_OnTheFirstRequestOfAWindow_SetsTheKeyExpiry()
    {
        var (connection, database) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        database.Verify(
            d => d.ScriptEvaluateAsync(
                It.Is<string>(script => script.Contains("EXPIRE", StringComparison.Ordinal)),
                It.IsAny<RedisKey[]>(),
                It.Is<RedisValue[]>(values => values.Length == 2 && (int)values[1] > 60),
                It.IsAny<CommandFlags>()),
            Times.Once);
    }

    [Fact]
    public async Task AcquireAsync_OnALaterRequestOfTheSameWindow_DoesNotResetTheExpiry()
    {
        var (connection, database) = CreateConnection(incrementResult: 2);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        database.Verify(
            d => d.KeyExpireAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<ExpireWhen>(),
                It.IsAny<CommandFlags>()),
            Times.Never);

        // The create-only decision now runs inside the script, on the server's own count.
        MMCA.Common.Redis.RedisCounterScript.Increment.Should().Contain(
            "if count <= tonumber(ARGV[1]) then",
            "a later request of the same window must not reset the expiry");
    }

    // L203: a separate EXPIRE round trip after INCR leaves a key with no TTL forever if the process
    // dies, the connection drops or the call times out between the two. The TTL must be set in the
    // same atomic step as the increment, and no second command may follow it.
    [Fact]
    public async Task AcquireAsync_SetsTheExpiryAtomicallyWithTheIncrement()
    {
        var (connection, database) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync();

        database.Verify(
            d => d.ScriptEvaluateAsync(
                It.Is<string>(script => script.Contains("INCRBY", StringComparison.Ordinal)
                    && script.Contains("EXPIRE", StringComparison.Ordinal)),
                It.Is<RedisKey[]>(keys => keys.Length == 1),
                It.IsAny<RedisValue[]>(),
                It.IsAny<CommandFlags>()),
            Times.Once);
        database.Invocations.Should().ContainSingle(
            "the increment and its TTL are one round trip; any second command reopens the window for a TTL-less key");
    }

    // The key must carry both the partition and the window, or two partitions would share an
    // allowance and a window rollover would never reset one.
    [Fact]
    public async Task AcquireAsync_KeysTheCounterByPartitionAndWindow()
    {
        var (connection, database) = CreateConnection(incrementResult: 1);
        RedisKey capturedKey = default;
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>((_, keys, _, _) => capturedKey = keys![0])
            .ReturnsAsync(RedisResult.Create((RedisValue)1L));

        var timeProvider = new FakeTimeProvider(FixedInstant);
        await using var sut = new RedisFixedWindowRateLimiter(
            connection.Object, "global:alice", 5, NullLogger.Instance, timeProvider);

        using var lease = await sut.AcquireAsync();

        var expectedWindow = FixedInstant.ToUnixTimeSeconds() / 60;
        capturedKey.ToString().Should().Be(
            string.Create(CultureInfo.InvariantCulture, $"rl:global:alice:{expectedWindow}"));
    }

    // Rate limiting protects capacity; it must never become the reason a healthy request is
    // rejected, so a dead Redis permits rather than denies.
    [Fact]
    public async Task AcquireAsync_WhenRedisFaults_FailsOpen()
    {
        var database = new Mock<IDatabase>();
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", innerException: null, CommandStatus.Unknown));

        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);

        await using var sut = CreateLimiter(connection.Object, permitLimit: 1);

        using var lease = await sut.AcquireAsync();

        lease.IsAcquired.Should().BeTrue();
    }

    // The auth-ip mode (H5): a Redis fault is answered from a per-instance count of the same window,
    // so the login throttle keeps applying through an outage instead of failing open.
    [Fact]
    public async Task AcquireAsync_WhenRedisFaultsAndCountingLocally_EnforcesTheLimitPerInstance()
    {
        await using var sut = new RedisFixedWindowRateLimiter(
            FaultingConnection(), "auth-ip:203.0.113.9", 2, NullLogger.Instance, new FakeTimeProvider(FixedInstant), countLocallyOnFault: true);

        using var first = await sut.AcquireAsync();
        using var second = await sut.AcquireAsync();
        using var third = await sut.AcquireAsync();

        first.IsAcquired.Should().BeTrue();
        second.IsAcquired.Should().BeTrue();
        third.IsAcquired.Should().BeFalse("the local count of the window is past the limit");
        third.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter).Should().BeTrue();
        retryAfter.Should().Be(RedisFixedWindowRateLimiter.TimeUntilNextWindow(FixedInstant, FixedInstant.ToUnixTimeSeconds() / 60));
    }

    [Fact]
    public async Task AcquireAsync_WhenRedisFaultsAndCountingLocally_StartsAFreshCountInTheNextWindow()
    {
        var time = new FakeTimeProvider(FixedInstant);
        await using var sut = new RedisFixedWindowRateLimiter(
            FaultingConnection(), "auth-ip:203.0.113.9", 1, NullLogger.Instance, time, countLocallyOnFault: true);

        using var first = await sut.AcquireAsync();
        using var refused = await sut.AcquireAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        using var nextWindow = await sut.AcquireAsync();

        first.IsAcquired.Should().BeTrue();
        refused.IsAcquired.Should().BeFalse();
        nextWindow.IsAcquired.Should().BeTrue("a window rollover resets the local count, as it resets the Redis key");
    }

    // CA-8 / C7: after one fault the connection's circuit opens, so the following requests take the
    // fault answer without waiting on Redis again until the window passes.
    [Fact]
    public async Task AcquireAsync_AfterAFault_SkipsRedisUntilTheCircuitWindowPasses()
    {
        var database = new Mock<IDatabase>();
        database.SetupSequence(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", innerException: null, CommandStatus.Unknown))
            .ReturnsAsync(RedisResult.Create((RedisValue)1L));
        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        var time = new FakeTimeProvider(FixedInstant);
        await using var sut = new RedisFixedWindowRateLimiter(
            connection.Object, "auth-ip:203.0.113.9", 1, NullLogger.Instance, time, countLocallyOnFault: true);

        using var faulted = await sut.AcquireAsync();
        using var skipped = await sut.AcquireAsync();

        faulted.IsAcquired.Should().BeTrue("the fault is answered from the local count");
        skipped.IsAcquired.Should().BeFalse("the open circuit answers from the same local count, now past the limit");
        database.Invocations.Should().HaveCount(1, "only the request that faulted reached Redis");

        time.Advance(TimeSpan.FromSeconds(11));
        using var probe = await sut.AcquireAsync();

        probe.IsAcquired.Should().BeTrue("the probe reached Redis, which counted 1");
        database.Invocations.Should().HaveCount(2);
    }

    // -- A server error is an answer, not an outage --
    // An error reply (a full or read-only server) proves the connection works, so only the request that
    // met it takes the fault answer: the shared count resumes with the next one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcquireAsync_AfterAServerError_TheNextRequestAsksRedisAgain(bool countLocally)
    {
        var (connection, database) = CreateFailingConnection([ServerError()]);
        await using var sut = new RedisFixedWindowRateLimiter(
            connection, "auth-ip:203.0.113.9", 1, NullLogger.Instance, new FakeTimeProvider(FixedInstant), countLocally);

        using var fallback = await sut.AcquireAsync();
        using var next = await sut.AcquireAsync();

        fallback.IsAcquired.Should().BeTrue("the request that met the error takes the fault answer");
        database.Invocations.Should().HaveCount(2, "Redis answered, so nothing suggests the next request would wait");
        next.IsAcquired.Should().BeTrue("Redis counted this request as the first of its window");
    }

    [Fact]
    public async Task AcquireAsync_WhileRedisKeepsAnsweringWithAnError_StillEnforcesTheLimitInThisProcess()
    {
        var (connection, database) = CreateFailingConnection([ServerError(), ServerError(), ServerError()]);
        await using var sut = new RedisFixedWindowRateLimiter(
            connection, "auth-ip:203.0.113.9", 2, NullLogger.Instance, new FakeTimeProvider(FixedInstant), countLocallyOnFault: true);

        using var first = await sut.AcquireAsync();
        using var second = await sut.AcquireAsync();
        using var third = await sut.AcquireAsync();

        first.IsAcquired.Should().BeTrue();
        second.IsAcquired.Should().BeTrue();
        third.IsAcquired.Should().BeFalse("the local count of the window is past the limit");
        database.Invocations.Should().HaveCount(3, "each request asks Redis first");
    }

    [Fact]
    public async Task AcquireAsync_WhenTheProbeAfterAnOutageMeetsAServerError_TheOutageIsOver()
    {
        var (connection, database) = CreateFailingConnection([ConnectionFault(), ServerError()]);
        var time = new FakeTimeProvider(FixedInstant);
        await using var sut = new RedisFixedWindowRateLimiter(
            connection, "auth-ip:203.0.113.9", 5, NullLogger.Instance, time, countLocallyOnFault: true);

        using var faulted = await sut.AcquireAsync();
        time.Advance(TimeSpan.FromSeconds(11));
        using var probe = await sut.AcquireAsync();
        using var next = await sut.AcquireAsync();

        probe.IsAcquired.Should().BeTrue();
        next.IsAcquired.Should().BeTrue();
        database.Invocations.Should().HaveCount(3, "the error reply came over a working connection");
    }

    // -- Controls --
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    public async Task AcquireAsync_OnAServerError_WarnsAboutTheFallback(bool countLocally, int dayOfWindow)
    {
        // The warning is once per window across the process, so each case counts in a window of its own.
        var instant = new DateTimeOffset(2031, 5, dayOfWindow, 8, 0, 0, TimeSpan.Zero);
        var (connection, _) = CreateFailingConnection([ServerError()]);
        using var logs = new CapturingLoggerProvider();
        await using var sut = new RedisFixedWindowRateLimiter(
            connection, "auth-ip:203.0.113.9", 1, logs.CreateLogger("limiter"), new FakeTimeProvider(instant), countLocally);

        using var lease = await sut.AcquireAsync();

        lease.IsAcquired.Should().BeTrue();
        logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("auth-ip:203.0.113.9");
    }

    [Fact]
    public async Task AcquireAsync_AfterATimeout_SkipsRedis()
    {
        var (connection, database) = CreateFailingConnection([new RedisTimeoutException(CommandFlags.None, "timed out", CommandStatus.Unknown)]);
        await using var sut = new RedisFixedWindowRateLimiter(
            connection, "auth-ip:203.0.113.9", 5, NullLogger.Instance, new FakeTimeProvider(FixedInstant), countLocallyOnFault: true);

        using var faulted = await sut.AcquireAsync();
        using var skipped = await sut.AcquireAsync();

        skipped.IsAcquired.Should().BeTrue();
        database.Invocations.Should().HaveCount(1, "a silent server would make the next request wait as long");
    }

    // A request asking for more permits than the window can ever hold is rejected without a round
    // trip: incrementing for it would burn the whole window's allowance on a request that can
    // never be satisfied.
    [Fact]
    public async Task AcquireAsync_WhenPermitCountExceedsTheLimit_RejectsWithoutTouchingRedis()
    {
        var (connection, database) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = await sut.AcquireAsync(permitCount: 6);

        lease.IsAcquired.Should().BeFalse();
        database.Invocations.Should().BeEmpty();
    }

    // The ASP.NET Core middleware tries AttemptAcquire FIRST and falls through to AcquireAsync only
    // when that lease is not acquired. A granting synchronous path therefore admitted every request
    // uncounted; it must decline without a Redis round trip so the shared counter decides.
    [Fact]
    public async Task AttemptAcquire_IsNotAcquiredAndNeverTouchesRedis()
    {
        var (connection, database) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        using var lease = sut.AttemptAcquire();

        lease.IsAcquired.Should().BeFalse();
        database.Invocations.Should().BeEmpty();
    }

    // Reported rather than null so the owning PartitionedRateLimiter can evict partitions: keys
    // embed user identity, so a never-idle limiter would grow the partition table without bound.
    [Fact]
    public async Task IdleDuration_IsReportedSoUnusedPartitionsCanBeEvicted()
    {
        var (connection, _) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        sut.IdleDuration.Should().NotBeNull();
        sut.IdleDuration!.Value.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [Fact]
    public async Task GetStatistics_ReturnsNullBecauseTheCounterLivesInRedis()
    {
        var (connection, _) = CreateConnection(incrementResult: 1);
        await using var sut = CreateLimiter(connection.Object, permitLimit: 5);

        sut.GetStatistics().Should().BeNull();
    }

    [Fact]
    public void Constructor_RejectsANonPositivePermitLimit()
    {
        var (connection, _) = CreateConnection(incrementResult: 1);

        Action act = () => _ = new RedisFixedWindowRateLimiter(
            connection.Object, "global:alice", 0, NullLogger.Instance);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static RedisFixedWindowRateLimiter CreateLimiter(IConnectionMultiplexer connection, int permitLimit) =>
        new(connection, "global:alice", permitLimit, NullLogger.Instance, new FakeTimeProvider(FixedInstant));

    private static RedisServerException ServerError() =>
        new(RedisErrorKind.OutOfMemory, CommandFlags.None, "OOM command not allowed when used memory > 'maxmemory'");

    private static RedisConnectionException ConnectionFault() =>
        new(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", innerException: null, CommandStatus.Unknown);

    /// <summary>A connection whose first commands fail with <paramref name="failures"/>, in order; every later one counts 1.</summary>
    private static (IConnectionMultiplexer Connection, Mock<IDatabase> Database) CreateFailingConnection(Exception[] failures)
    {
        var pending = new Queue<Exception>(failures);
        var database = new Mock<IDatabase>();
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .Returns(() => pending.TryDequeue(out var failure)
                ? Task.FromException<RedisResult>(failure)
                : Task.FromResult(RedisResult.Create((RedisValue)1L)));

        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        return (connection.Object, database);
    }

    private static IConnectionMultiplexer FaultingConnection()
    {
        var database = new Mock<IDatabase>();
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", innerException: null, CommandStatus.Unknown));

        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        return connection.Object;
    }

    private static (Mock<IConnectionMultiplexer> Connection, Mock<IDatabase> Database) CreateConnection(long incrementResult)
    {
        var database = new Mock<IDatabase>();
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisResult.Create((RedisValue)incrementResult));

        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);

        return (connection, database);
    }
}
