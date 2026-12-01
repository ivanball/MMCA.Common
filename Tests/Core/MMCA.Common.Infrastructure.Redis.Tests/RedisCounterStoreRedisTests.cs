using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Infrastructure.Caching;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace MMCA.Common.Infrastructure.Redis.Tests;

/// <summary>
/// Runs the counter store against a REAL Redis. The unit tier asserts what the store sends to a
/// mocked database; whether the shared Lua script increments atomically across instances, sets the
/// TTL only on the creating increment, and leaves a key <c>GET</c> can read back is observable only on
/// a server.
/// </summary>
public sealed class RedisCounterStoreRedisTests : IAsyncLifetime
{
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();

    private ConnectionMultiplexer _multiplexer = null!;

    public async ValueTask InitializeAsync()
    {
        await _redis.StartAsync();
        _multiplexer = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
    }

    public async ValueTask DisposeAsync()
    {
        if (_multiplexer is not null)
            await _multiplexer.DisposeAsync();

        await _redis.DisposeAsync();
    }

    [Fact]
    public async Task IncrementAsync_AcrossTwoInstancesSharingOneRedis_CountsEveryIncrementOnce()
    {
        // Two stores over one server: the shape of two replicas behind a load balancer.
        var replicaA = CreateSut();
        var replicaB = CreateSut();
        var key = $"login:attempts:{Guid.NewGuid():N}";
        var window = TimeSpan.FromMinutes(5);
        var ct = TestContext.Current.CancellationToken;

        var increments = Enumerable.Range(0, 50)
            .Select(i => (i % 2 == 0 ? replicaA : replicaB).IncrementAsync(key, window, ct));
        var results = await Task.WhenAll(increments);

        results.Should().OnlyHaveUniqueItems("an atomic increment never hands two callers the same count");
        (await replicaA.GetAsync(key, ct)).Should().Be(50);
    }

    [Fact]
    public async Task IncrementAsync_SetsTheTtlOnTheFirstIncrementOnly()
    {
        var sut = CreateSut();
        var key = $"registration:ip:{Guid.NewGuid():N}";
        var ct = TestContext.Current.CancellationToken;
        var database = _multiplexer.GetDatabase();

        await sut.IncrementAsync(key, TimeSpan.FromMinutes(5), ct);
        await database.KeyExpireAsync($"test:ctr:{key}", TimeSpan.FromSeconds(30));

        await sut.IncrementAsync(key, TimeSpan.FromMinutes(5), ct);

        var ttl = await database.KeyTimeToLiveAsync($"test:ctr:{key}");
        ttl.Should().NotBeNull("a counter without a TTL never resets");
        ttl!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(30), "a later increment never extends the window");
    }

    [Fact]
    public async Task ResetAsync_DeletesTheCounter()
    {
        var sut = CreateSut();
        var key = $"login:attempts:{Guid.NewGuid():N}";
        var ct = TestContext.Current.CancellationToken;

        await sut.IncrementAsync(key, TimeSpan.FromMinutes(5), ct);
        await sut.ResetAsync(key, ct);

        (await sut.GetAsync(key, ct)).Should().Be(0);
        (await sut.IncrementAsync(key, TimeSpan.FromMinutes(5), ct)).Should().Be(1);
    }

    private RedisCounterStore CreateSut() =>
        new(_multiplexer, NullLogger<RedisCounterStore>.Instance, new CacheKeyNamespace("test:"));
}
