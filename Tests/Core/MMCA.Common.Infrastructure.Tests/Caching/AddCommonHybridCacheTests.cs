using AwesomeAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Caching;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Caching;

/// <summary>
/// Covers the opt-in <c>AddCommonHybridCache</c> registration. The load-bearing property is order
/// independence: a host calls it wherever its composition root happens to put it, before or after
/// <c>AddInfrastructure</c>, and the two-level cache has to win either way. It is also a negative
/// contract: a host that does NOT call it must be left exactly as it is today.
/// </summary>
public sealed class AddCommonHybridCacheTests
{
    [Fact]
    public void AddCommonHybridCache_CalledBeforeAddCaching_StillWins()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new Mock<IDistributedCache>().Object);

        services.AddCommonHybridCache();
        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICacheService>().Should().BeOfType<HybridCacheService>(
            "AddCaching registers with TryAdd, so an existing registration must survive it");
    }

    [Fact]
    public void AddCommonHybridCache_CalledAfterAddCaching_ReplacesTheRegistration()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new Mock<IDistributedCache>().Object);

        services.AddCaching();
        services.AddCommonHybridCache();

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICacheService>().Should().BeOfType<HybridCacheService>();
    }

    [Fact]
    public void AddCommonHybridCache_LeavesExactlyOneCacheServiceRegistered()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddLogging();
        services.AddCaching();
        services.AddCommonHybridCache();

        services.Count(d => d.ServiceType == typeof(ICacheService)).Should().Be(1);
    }

    [Fact]
    public void AddCommonHybridCache_ReplacesAHostsOwnCacheService()
    {
        // Documented behavior, not an accident: calling this is a statement that the two-level cache
        // is the cache for this host.
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddLogging();
        services.AddSingleton(new Mock<ICacheService>().Object);

        services.AddCommonHybridCache();

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICacheService>().Should().BeOfType<HybridCacheService>();
    }

    // ── The untouched default path ──
    [Fact]
    public void WithoutAddCommonHybridCache_ADistributedHostFailsOnFirstResolutionNamingTheCall()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();

        Action resolve = () => provider.GetRequiredService<ICacheService>();
        resolve.Should().Throw<InvalidOperationException>().WithMessage("*AddCommonHybridCache*");
    }

    [Fact]
    public void WithoutAddCommonHybridCache_AMemoryOnlyHostKeepsTheMemoryCacheService()
    {
        var services = new ServiceCollection();
        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICacheService>().Should().BeOfType<MemoryCacheService>();
    }

    // -- No shared L2: fail at registration (C8) --
    // Without a real L2 the shared-store reads bypass the only tier that exists, so single-use records
    // would never be found. The call must refuse to build that host and name the missing configuration.
    [Fact]
    public void AddCommonHybridCache_WithNoDistributedCacheRegistered_ThrowsNamingTheRedisConfiguration()
    {
        var services = new ServiceCollection();
        services.AddCaching();

        Action register = () => services.AddCommonHybridCache();

        register.Should().Throw<InvalidOperationException>()
            .WithMessage("*ConnectionStrings:redis*AddRedisCaching*AddCommonHybridCacheWhenRedisConfigured*");
    }

    [Fact]
    public void AddCommonHybridCache_WithOnlyTheInMemoryDistributedCache_Throws()
    {
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();

        Action register = () => services.AddCommonHybridCache();

        register.Should().Throw<InvalidOperationException>().WithMessage("*MemoryDistributedCache*");
    }

    [Fact]
    public void AddCommonHybridCache_WhenARealCacheReplacesTheInMemoryOne_Registers()
    {
        // The last registration is the one that resolves, so a Redis cache added after the in-memory
        // default is a shared L2.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDistributedMemoryCache();
        services.AddSingleton(new Mock<IDistributedCache>().Object);

        services.AddCommonHybridCache();

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<ICacheService>().Should().BeOfType<HybridCacheService>();
    }

    [Fact]
    public void AddCommonHybridCacheWhenRedisConfigured_WithAConnectionStringButNoL2Registered_Throws()
    {
        var services = new ServiceCollection();

        Action register = () => services.AddCommonHybridCacheWhenRedisConfigured(Configuration(("ConnectionStrings:redis", "localhost:6379")));

        register.Should().Throw<InvalidOperationException>("Redis is configured but AddRedisCaching never registered the L2");
    }

    // ── Options ──
    [Fact]
    public void AddCommonHybridCache_AppliesTheFrameworkEntryDefaults()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddLogging();
        services.AddCommonHybridCache();

        using ServiceProvider provider = services.BuildServiceProvider();
        HybridCacheOptions options = provider.GetRequiredService<IOptions<HybridCacheOptions>>().Value;

        options.DefaultEntryOptions!.Expiration.Should().Be(CacheOptions.DefaultDuration);
        options.DefaultEntryOptions.LocalCacheExpiration.Should().Be(HybridCacheService.LocalCacheDefault);
    }

    [Fact]
    public void AddCommonHybridCache_LetsTheHostOverrideTheDefaults()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddLogging();
        services.AddCommonHybridCache(options =>
        {
            options.MaximumPayloadBytes = 4096;
            options.DefaultEntryOptions = new HybridCacheEntryOptions { Expiration = TimeSpan.FromMinutes(10) };
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        HybridCacheOptions options = provider.GetRequiredService<IOptions<HybridCacheOptions>>().Value;

        options.MaximumPayloadBytes.Should().Be(4096);
        options.DefaultEntryOptions!.Expiration.Should().Be(TimeSpan.FromMinutes(10),
            "the host hook runs after the framework defaults, so it has the last word");
    }

    [Fact]
    public void AddCommonHybridCache_RegistersTheHybridCacheItself()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddLogging();
        services.AddCommonHybridCache();

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetService<HybridCache>().Should().NotBeNull();
    }

    // ── AddCommonHybridCacheWhenRedisConfigured ──
    // The conditional form for a host where Redis is optional: the two-level cache is registered
    // only when the Redis connection string is configured (AddRedisCaching has registered the L2 by
    // then), and the MemoryCacheService fallback stays otherwise.
    [Fact]
    public void AddCommonHybridCacheWhenRedisConfigured_WithTheRedisConnectionString_RegistersTheHybridCache()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddLogging();
        services.AddCaching();

        services.AddCommonHybridCacheWhenRedisConfigured(Configuration(("ConnectionStrings:redis", "localhost:6379")));

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICacheService>().Should().BeOfType<HybridCacheService>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AddCommonHybridCacheWhenRedisConfigured_WithoutTheRedisConnectionString_LeavesTheHostUntouched(string? connectionString)
    {
        var services = new ServiceCollection();
        services.AddCaching();
        var before = services.Count;

        services.AddCommonHybridCacheWhenRedisConfigured(Configuration(("ConnectionStrings:redis", connectionString)));

        services.Count.Should().Be(before, "a host with no Redis keeps exactly its memory-cache registration");
        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<ICacheService>().Should().BeOfType<MemoryCacheService>();
    }

    [Fact]
    public void AddCommonHybridCacheWhenRedisConfigured_HonoursANamedConnection()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);
        services.AddLogging();
        services.AddCaching();

        services.AddCommonHybridCacheWhenRedisConfigured(
            Configuration(("ConnectionStrings:cache", "localhost:6379")),
            "cache");

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICacheService>().Should().BeOfType<HybridCacheService>();
    }

    [Fact]
    public void AddCommonHybridCacheWhenRedisConfigured_NullConfiguration_Throws()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IDistributedCache>().Object);

        Action act = () => services.AddCommonHybridCacheWhenRedisConfigured(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();
}
