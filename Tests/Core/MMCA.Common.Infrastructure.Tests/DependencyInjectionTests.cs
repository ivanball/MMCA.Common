using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Infrastructure.Concurrency;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Mail;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Notifications.Live;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Infrastructure.Persistence;
using Moq;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Tests;

public sealed class DependencyInjectionTests
{
    // ── AddCaching ──
    [Fact]
    public void AddCaching_WithoutDistributedCache_UsesMemoryCacheService()
    {
        var services = new ServiceCollection();
        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();
        ICacheService cacheService = provider.GetRequiredService<ICacheService>();

        cacheService.Should().BeOfType<MemoryCacheService>();
    }

    [Fact]
    public void AddCaching_WithMemoryDistributedCache_UsesMemoryCacheService()
    {
        var services = new ServiceCollection();

        // Register MemoryDistributedCache -- this simulates AddDistributedMemoryCache().
        services.AddDistributedMemoryCache();

        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();
        ICacheService cacheService = provider.GetRequiredService<ICacheService>();

        cacheService.Should().BeOfType<MemoryCacheService>();
    }

    // CA-4: the store writes to a size-limited cache it owns, never to the shared IMemoryCache,
    // whose other writers (the permission-grant cache, the cookie-session refresher) set no entry
    // size and would throw under a limit.
    [Fact]
    public async Task AddCaching_TheMemoryStoreLeavesTheSharedMemoryCacheUnlimitedAndUntouched()
    {
        var services = new ServiceCollection();
        services.AddCaching();

        await using ServiceProvider provider = services.BuildServiceProvider();
        var cacheService = provider.GetRequiredService<ICacheService>();
        var shared = provider.GetRequiredService<IMemoryCache>();

        await cacheService.SetAsync("owned:key", "value", cancellationToken: TestContext.Current.CancellationToken);

        ((MemoryCache)shared).Count.Should().Be(0);
        var sizelessWrite = () => shared.Set("sizeless", 1);
        sizelessWrite.Should().NotThrow();
        (await cacheService.GetAsync<string>("owned:key", TestContext.Current.CancellationToken)).Should().Be("value");
    }

    [Fact]
    public void AddCaching_WithRealDistributedCacheButNoHybridCache_ThrowsNamingTheCall()
    {
        var services = new ServiceCollection();

        // Register a non-MemoryDistributedCache implementation: Redis wired without the cache over it.
        var mockDistributedCache = new Mock<IDistributedCache>();
        services.AddSingleton(mockDistributedCache.Object);

        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();
        Action resolve = () => provider.GetRequiredService<ICacheService>();

        resolve.Should().Throw<InvalidOperationException>()
            .WithMessage("*AddCommonHybridCache*", "an in-process fallback would silently make single-use records and counters per-replica");
    }

    [Fact]
    public void AddCaching_WithoutARedisConnection_FallsBackToProcessLocalLocking()
    {
        var services = new ServiceCollection();
        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();
        IDistributedLock distributedLock = provider.GetRequiredService<IDistributedLock>();

        distributedLock.Should().BeOfType<InProcessDistributedLock>();
    }

    [Fact]
    public void AddCaching_WithARedisConnection_UsesTheRedisLock()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IConnectionMultiplexer>().Object);
        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();
        IDistributedLock distributedLock = provider.GetRequiredService<IDistributedLock>();

        distributedLock.Should().BeOfType<RedisDistributedLock>();
    }

    [Fact]
    public void AddCaching_RegistersMemoryCache()
    {
        var services = new ServiceCollection();
        services.AddCaching();

        ServiceDescriptor? descriptor = services.FirstOrDefault(
            d => d.ServiceType == typeof(IMemoryCache));

        descriptor.Should().NotBeNull();
    }

    [Fact]
    public void AddCaching_CalledTwice_DoesNotDuplicateCacheService()
    {
        var services = new ServiceCollection();
        services.AddCaching();
        services.AddCaching();

        int count = services.Count(d => d.ServiceType == typeof(ICacheService));

        count.Should().Be(1);
    }

    [Fact]
    public void AddCaching_ReturnsServiceCollection_ForChaining()
    {
        var services = new ServiceCollection();

        IServiceCollection result = services.AddCaching();

        result.Should().BeSameAs(services);
    }

    // ── AddServices: descriptor presence checks ──
    // A null lifetime or implementation means that row asserts presence only.
    [Theory]
    [InlineData(typeof(ICorrelationContext), ServiceLifetime.Scoped, typeof(CorrelationContext))]
    [InlineData(typeof(ICurrentUserService), ServiceLifetime.Scoped, typeof(CurrentUserService))]
    [InlineData(typeof(ITokenService), ServiceLifetime.Singleton, typeof(TokenService))]
    [InlineData(typeof(IPasswordHasher), ServiceLifetime.Singleton, typeof(PasswordHasher))]
    [InlineData(typeof(IEventBus), ServiceLifetime.Scoped, typeof(InProcessEventBus))]
    [InlineData(typeof(IEmailSender), ServiceLifetime.Transient, typeof(SmtpEmailSender))]
    [InlineData(typeof(IPushNotificationSender), ServiceLifetime.Transient, typeof(NullPushNotificationSender))]
    [InlineData(typeof(ILiveChannelPublisher), ServiceLifetime.Transient, typeof(NullLiveChannelPublisher))]
    [InlineData(typeof(TimeProvider), ServiceLifetime.Singleton, null)]
    [InlineData(typeof(Microsoft.AspNetCore.Http.IHttpContextAccessor), null, null)]
    public void AddServices_RegistersTheService(Type serviceType, ServiceLifetime? expectedLifetime, Type? expectedImplementation)
    {
        var services = new ServiceCollection();
        services.AddServices();

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == serviceType);

        descriptor.Should().NotBeNull();
        if (expectedLifetime is not null)
        {
            descriptor!.Lifetime.Should().Be(expectedLifetime.Value);
        }

        if (expectedImplementation is not null)
        {
            descriptor!.ImplementationType.Should().Be(expectedImplementation);
        }
    }

    [Fact]
    public void AddServices_CalledTwice_DoesNotDuplicateRegistrations()
    {
        var services = new ServiceCollection();
        services.AddServices();
        services.AddServices();

        int passwordHasherCount = services.Count(d => d.ServiceType == typeof(IPasswordHasher));
        int eventBusCount = services.Count(d => d.ServiceType == typeof(IEventBus));
        int emailSenderCount = services.Count(d => d.ServiceType == typeof(IEmailSender));
        int pushSenderCount = services.Count(d => d.ServiceType == typeof(IPushNotificationSender));
        int liveChannelPublisherCount = services.Count(d => d.ServiceType == typeof(ILiveChannelPublisher));

        passwordHasherCount.Should().Be(1);
        eventBusCount.Should().Be(1);
        emailSenderCount.Should().Be(1);
        pushSenderCount.Should().Be(1);
        liveChannelPublisherCount.Should().Be(1);
    }

    [Fact]
    public void AddServices_ReturnsServiceCollection_ForChaining()
    {
        var services = new ServiceCollection();

        IServiceCollection result = services.AddServices();

        result.Should().BeSameAs(services);
    }

    // ── AddEntityConfigurationAssembly ──
    [Fact]
    public void AddEntityConfigurationAssembly_AddsAssemblyToOptions()
    {
        var services = new ServiceCollection();
        Assembly testAssembly = typeof(DependencyInjectionTests).Assembly;

        services.AddEntityConfigurationAssembly(testAssembly);

        using ServiceProvider provider = services.BuildServiceProvider();
        EntityConfigurationOptions options = provider.GetRequiredService<IOptions<EntityConfigurationOptions>>().Value;

        options.AdditionalAssemblies.Should().ContainSingle()
            .Which.Should().BeSameAs(testAssembly);
    }

    [Fact]
    public void AddEntityConfigurationAssembly_CalledTwiceWithSameAssembly_DoesNotDuplicate()
    {
        var services = new ServiceCollection();
        Assembly testAssembly = typeof(DependencyInjectionTests).Assembly;

        services.AddEntityConfigurationAssembly(testAssembly);
        services.AddEntityConfigurationAssembly(testAssembly);

        using ServiceProvider provider = services.BuildServiceProvider();
        EntityConfigurationOptions options = provider.GetRequiredService<IOptions<EntityConfigurationOptions>>().Value;

        options.AdditionalAssemblies.Should().ContainSingle();
    }

    [Fact]
    public void AddEntityConfigurationAssembly_CalledWithDifferentAssemblies_AddsBoth()
    {
        var services = new ServiceCollection();
        Assembly assembly1 = typeof(DependencyInjectionTests).Assembly;
        Assembly assembly2 = typeof(ICacheService).Assembly;

        services.AddEntityConfigurationAssembly(assembly1);
        services.AddEntityConfigurationAssembly(assembly2);

        using ServiceProvider provider = services.BuildServiceProvider();
        EntityConfigurationOptions options = provider.GetRequiredService<IOptions<EntityConfigurationOptions>>().Value;

        options.AdditionalAssemblies.Should().HaveCount(2);
        options.AdditionalAssemblies.Should().Contain(assembly1);
        options.AdditionalAssemblies.Should().Contain(assembly2);
    }

    [Fact]
    public void AddEntityConfigurationAssembly_ReturnsServiceCollection_ForChaining()
    {
        var services = new ServiceCollection();

        IServiceCollection result = services.AddEntityConfigurationAssembly(typeof(DependencyInjectionTests).Assembly);

        result.Should().BeSameAs(services);
    }
}
