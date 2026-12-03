using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Caching;
using Moq;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Tests.Caching;

/// <summary>
/// Covers the two <see cref="ICounterStore"/> implementations and their registration: the
/// process-local store's fixed window and atomicity, what the Redis store sends to the server, and
/// the Redis store's fallback to counting in-process when Redis faults. The Redis tier
/// (<c>RedisCounterStoreRedisTests</c>) runs the script against a real server.
/// </summary>
public sealed class CounterStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    // -- InMemoryCounterStore --
    [Fact]
    public async Task InMemory_Increment_CountsUpFromOne()
    {
        var sut = new InMemoryCounterStore(new FakeTimeProvider(Start));
        var ct = TestContext.Current.CancellationToken;

        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(1);
        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(2);
        (await sut.GetAsync("k", ct)).Should().Be(2);
        (await sut.GetAsync("other", ct)).Should().Be(0);
    }

    [Fact]
    public async Task InMemory_TheWindowIsFixedByTheFirstIncrement()
    {
        var time = new FakeTimeProvider(Start);
        var sut = new InMemoryCounterStore(time);
        var ct = TestContext.Current.CancellationToken;

        await sut.IncrementAsync("k", TimeSpan.FromMinutes(10), ct);
        time.Advance(TimeSpan.FromMinutes(9));
        await sut.IncrementAsync("k", TimeSpan.FromMinutes(10), ct);
        time.Advance(TimeSpan.FromMinutes(1));

        (await sut.GetAsync("k", ct)).Should().Be(0, "the window opened by the first increment has ended; the second did not extend it");
        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(10), ct)).Should().Be(1, "an ended window restarts at one");
    }

    [Fact]
    public async Task InMemory_ConcurrentIncrements_AreNeverLost()
    {
        var sut = new InMemoryCounterStore();
        var ct = TestContext.Current.CancellationToken;

        var results = await Task.WhenAll(Enumerable.Range(0, 200)
            .Select(_ => Task.Run(() => sut.IncrementAsync("hot", TimeSpan.FromMinutes(1), ct), ct)));

        results.Should().OnlyHaveUniqueItems();
        (await sut.GetAsync("hot", ct)).Should().Be(200);
    }

    [Fact]
    public async Task InMemory_Reset_StartsANewWindow()
    {
        var sut = new InMemoryCounterStore(new FakeTimeProvider(Start));
        var ct = TestContext.Current.CancellationToken;
        await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct);

        await sut.ResetAsync("k", ct);

        (await sut.GetAsync("k", ct)).Should().Be(0);
        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(1);
    }

    [Fact]
    public async Task InMemory_EndedWindowsAreSwept()
    {
        var time = new FakeTimeProvider(Start);
        var sut = new InMemoryCounterStore(time);
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < InMemoryCounterStore.SweepInterval - 1; i++)
        {
            await sut.IncrementAsync(string.Create(CultureInfo.InvariantCulture, $"ip:{i}"), TimeSpan.FromSeconds(1), ct);
        }

        time.Advance(TimeSpan.FromSeconds(2));
        await sut.IncrementAsync("survivor", TimeSpan.FromMinutes(1), ct);

        sut.Count.Should().Be(1, "keys that are never touched again must not grow the table without bound");
    }

    [Fact]
    public async Task InMemory_RejectsANonPositiveWindow()
    {
        var sut = new InMemoryCounterStore();

        await FluentActions.Invoking(() => sut.IncrementAsync("k", TimeSpan.Zero, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // -- RedisCounterStore --
    [Fact]
    public async Task Redis_Increment_RunsTheSharedScriptOnTheCtrKeyWithTheWindowInSeconds()
    {
        var (connection, database) = CreateConnection();
        RedisKey[]? keys = null;
        RedisValue[]? values = null;
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>((_, k, v, _) => (keys, values) = (k, v))
            .ReturnsAsync(RedisResult.Create((RedisValue)3L));
        var sut = CreateRedisSut(connection.Object);

        var count = await sut.IncrementAsync("login:attempts:abc", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken);

        count.Should().Be(3);
        keys.Should().ContainSingle().Which.ToString().Should().Be("app:ctr:login:attempts:abc");
        values.Should().Equal((RedisValue)1, (RedisValue)900L);
        database.Verify(
            d => d.ScriptEvaluateAsync(
                It.Is<string>(s => s.Contains("INCRBY", StringComparison.Ordinal) && s.Contains("if count <= tonumber(ARGV[1]) then", StringComparison.Ordinal)),
                It.IsAny<RedisKey[]>(),
                It.IsAny<RedisValue[]>(),
                It.IsAny<CommandFlags>()),
            Times.Once);
    }

    [Fact]
    public async Task Redis_Increment_RoundsASubSecondWindowUpToOneSecond()
    {
        var (connection, database) = CreateConnection();
        RedisValue[]? values = null;
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>((_, _, v, _) => values = v)
            .ReturnsAsync(RedisResult.Create((RedisValue)1L));

        await CreateRedisSut(connection.Object).IncrementAsync("k", TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        values![1].Should().Be((RedisValue)1L, "EXPIRE 0 would delete the key at once");
    }

    [Fact]
    public async Task Redis_Get_ReadsTheStoredCount()
    {
        var (connection, database) = CreateConnection();
        database.Setup(d => d.StringGetAsync(It.Is<RedisKey>(k => k == "app:ctr:k"), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)"7");
        database.Setup(d => d.StringGetAsync(It.Is<RedisKey>(k => k == "app:ctr:missing"), It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisValue.Null);
        var sut = CreateRedisSut(connection.Object);

        (await sut.GetAsync("k", TestContext.Current.CancellationToken)).Should().Be(7);
        (await sut.GetAsync("missing", TestContext.Current.CancellationToken)).Should().Be(0);
    }

    [Fact]
    public async Task Redis_Reset_DeletesTheKey()
    {
        var (connection, database) = CreateConnection();
        var sut = CreateRedisSut(connection.Object);

        await sut.ResetAsync("k", TestContext.Current.CancellationToken);

        database.Verify(d => d.KeyDeleteAsync(It.Is<RedisKey>(k => k == "app:ctr:k"), It.IsAny<CommandFlags>()), Times.Once);
    }

    // A Redis fault never fails the caller (the rate limiter's posture) and never answers zero
    // either: the count continues in this process, so a limit keeps applying per replica.
    [Fact]
    public async Task Redis_WhenRedisFaults_CountsInThisProcessInstead()
    {
        var sut = CreateRedisSut(CreateFaultingConnection());
        var ct = TestContext.Current.CancellationToken;

        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(1);
        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(2);
        (await sut.GetAsync("k", ct)).Should().Be(2);

        await FluentActions.Invoking(() => sut.ResetAsync("k", ct)).Should().NotThrowAsync();
        (await sut.GetAsync("k", ct)).Should().Be(0, "a reset clears the fallback count as well");
    }

    // CA-8 / C7: with the StackExchange.Redis defaults a call against an unreachable server waited
    // about six seconds before falling back, on every call. After one fault the circuit opens, so
    // later calls go straight to the fallback until the window passes, then one call probes Redis.
    [Fact]
    public async Task Redis_AfterAFault_SkipsRedisUntilTheCircuitWindowPasses_ThenProbesOnce()
    {
        var down = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", innerException: null, CommandStatus.Unknown);
        var (connection, database) = CreateConnection();
        database.SetupSequence(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(down)
            .ReturnsAsync(RedisResult.Create((RedisValue)7))
            .ReturnsAsync(RedisResult.Create((RedisValue)8));
        var time = new FakeTimeProvider(Start);
        var sut = new RedisCounterStore(connection.Object, NullLogger<RedisCounterStore>.Instance, new CacheKeyNamespace("app:"), time);
        var ct = TestContext.Current.CancellationToken;

        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(1, "the fault is answered by the fallback");
        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(2, "the open circuit skips Redis");
        (await sut.GetAsync("k", ct)).Should().Be(2);
        database.Invocations.Should().HaveCount(1, "only the call that faulted reached Redis");

        time.Advance(TimeSpan.FromSeconds(11));
        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(7, "one probe reaches Redis once the window has passed");
        (await sut.IncrementAsync("k", TimeSpan.FromMinutes(1), ct)).Should().Be(8, "the successful probe closed the circuit");
        database.Invocations.Should().HaveCount(3);
    }

    [Fact]
    public async Task Redis_WhenTheCallerCancels_Throws()
    {
        var sut = CreateRedisSut(CreateFaultingConnection());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await FluentActions.Invoking(() => sut.IncrementAsync("k", TimeSpan.FromMinutes(1), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    // -- Registration --
    [Fact]
    public void AddCaching_WithoutAMultiplexer_RegistersTheInProcessStore()
    {
        var services = new ServiceCollection();
        services.AddCaching();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICounterStore>().Should().BeOfType<InMemoryCounterStore>();
    }

    [Fact]
    public void AddCaching_WithAMultiplexer_RegistersTheRedisStore()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IConnectionMultiplexer>().Object);
        services.AddCaching();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICounterStore>().Should().BeOfType<RedisCounterStore>();
    }

    private static RedisCounterStore CreateRedisSut(IConnectionMultiplexer connection) =>
        new(connection, NullLogger<RedisCounterStore>.Instance, new CacheKeyNamespace("app:"), new FakeTimeProvider(Start));

    private static (Mock<IConnectionMultiplexer> Connection, Mock<IDatabase> Database) CreateConnection()
    {
        var database = new Mock<IDatabase>();
        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        return (connection, database);
    }

    private static IConnectionMultiplexer CreateFaultingConnection()
    {
        var down = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", innerException: null, CommandStatus.Unknown);
        var (connection, database) = CreateConnection();
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(down);
        database.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).ThrowsAsync(down);
        database.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).ThrowsAsync(down);
        return connection.Object;
    }
}
