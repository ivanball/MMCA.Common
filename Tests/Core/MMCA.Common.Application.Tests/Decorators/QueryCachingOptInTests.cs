using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FeatureManagement;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;
using Moq;

namespace MMCA.Common.Application.Tests.Decorators;

/// <summary>
/// G5-8 (ADR-026): the caching decorator pair is a host opt-in. Without <c>AddQueryCaching()</c> the
/// pipeline carries no caching decorator, so <see cref="ICacheInvalidating"/> and
/// <see cref="IQueryCacheable"/> are inert markers and no command or query touches
/// <see cref="ICacheService"/>; with it, both decorators are back at their ADR-014 positions.
/// </summary>
public sealed class QueryCachingOptInTests
{
    private readonly Mock<ICacheService> _cache = new();

    [Fact]
    public async Task WithoutOptIn_CacheInvalidatingCommand_MakesNoCacheServiceCall()
    {
        await using var provider = BuildProvider(optIn: false);
        using var scope = provider.CreateScope();

        var result = await scope.ServiceProvider
            .GetRequiredService<ICommandHandler<InvalidatingCommand, Result>>()
            .HandleAsync(new InvalidatingCommand());

        result.IsSuccess.Should().BeTrue();
        _cache.Invocations.Should().BeEmpty("without the opt-in nothing populates the entity key space, so a write must not pay for evicting it");
    }

    [Fact]
    public async Task WithoutOptIn_CacheableQuery_MakesNoCacheServiceCall()
    {
        await using var provider = BuildProvider(optIn: false);
        using var scope = provider.CreateScope();

        var result = await scope.ServiceProvider
            .GetRequiredService<IQueryHandler<CacheableQuery, Result<string>>>()
            .HandleAsync(new CacheableQuery());

        result.Value.Should().Be("pong");
        _cache.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task WithOptIn_CacheInvalidatingCommand_EvictsItsPrefix()
    {
        await using var provider = BuildProvider(optIn: true);
        using var scope = provider.CreateScope();

        var result = await scope.ServiceProvider
            .GetRequiredService<ICommandHandler<InvalidatingCommand, Result>>()
            .HandleAsync(new InvalidatingCommand());

        result.IsSuccess.Should().BeTrue();
        _cache.Verify(c => c.RemoveByPrefixAsync(InvalidatingCommand.Prefix, It.IsAny<CancellationToken>()), Times.AtLeastOnce());
    }

    [Fact]
    public void AddQueryCaching_AfterThePipelineClosed_Throws()
    {
        var services = new ServiceCollection();
        services.AddMmcaApplicationPipeline();

        Action act = () => services.AddQueryCaching();

        act.Should().Throw<InvalidOperationException>("the opt-in is read when the decorators are applied, so a later call would silently do nothing")
            .WithMessage("*AddQueryCaching*");
    }

    [Fact]
    public void AddQueryCaching_InsideTheConfigureCallback_OptsIn()
    {
        var services = new ServiceCollection();
        AddDecoratorDependencies(services, Mock.Of<ICacheService>());
        services.AddMmcaApplicationPipeline(pipeline => pipeline
            .Register(s => s.AddQueryCaching())
            .Register(s => s.AddScoped<ICommandHandler<InvalidatingCommand, Result>, InvalidatingCommandHandler>()));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        ChainNames(scope.ServiceProvider.GetRequiredService<ICommandHandler<InvalidatingCommand, Result>>())
            .Should().Contain("CachingCommandDecorator");
    }

    private ServiceProvider BuildProvider(bool optIn)
    {
        var services = new ServiceCollection();
        AddDecoratorDependencies(services, _cache.Object);
        services.AddApplication();
        services.AddScoped<ICommandHandler<InvalidatingCommand, Result>, InvalidatingCommandHandler>();
        services.AddScoped<IQueryHandler<CacheableQuery, Result<string>>, CacheableQueryHandler>();

        if (optIn)
            services.AddQueryCaching();

        services.AddApplicationDecorators();

        return services.BuildServiceProvider();
    }

    private static void AddDecoratorDependencies(IServiceCollection services, ICacheService cache)
    {
        var features = new Mock<IFeatureManager>();
        features.Setup(f => f.IsEnabledAsync(It.IsAny<string>())).ReturnsAsync(true);

        services.AddSingleton(features.Object);
        services.AddScoped(_ => Mock.Of<ICurrentUserService>());
        services.AddSingleton(Mock.Of<IPermissionRegistry>());
        services.AddSingleton(Mock.Of<ICorrelationContext>());
        services.AddSingleton(cache);
        services.AddScoped(_ => Mock.Of<IUnitOfWork>());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
    }

    private static List<string> ChainNames(object outermost)
    {
        var names = new List<string>();
        var current = outermost;
        while (current is not null)
        {
            var name = current.GetType().Name;
            var tick = name.IndexOf('`', StringComparison.Ordinal);
            names.Add(tick >= 0 ? name[..tick] : name);

            var local = current;
            current = local.GetType()
                .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                .Select(f => f.GetValue(local))
                .FirstOrDefault(v => v is ICommandHandler<InvalidatingCommand, Result> && !ReferenceEquals(v, local));
        }

        return names;
    }

    public sealed record InvalidatingCommand : ICacheInvalidating
    {
        public const string Prefix = "opt-in-test:";

        public string CachePrefix => Prefix;
    }

    public sealed class InvalidatingCommandHandler : ICommandHandler<InvalidatingCommand, Result>
    {
        public Task<Result> HandleAsync(InvalidatingCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    public sealed record CacheableQuery : IQueryCacheable
    {
        public string CacheKey => "opt-in-test:query";

        public TimeSpan CacheDuration => TimeSpan.FromMinutes(1);
    }

    public sealed class CacheableQueryHandler : IQueryHandler<CacheableQuery, Result<string>>
    {
        public Task<Result<string>> HandleAsync(CacheableQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success("pong"));
    }
}
