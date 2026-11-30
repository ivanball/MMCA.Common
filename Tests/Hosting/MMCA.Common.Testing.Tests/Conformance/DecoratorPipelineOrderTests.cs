using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FeatureManagement;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Testing.Conformance;
using Moq;

namespace MMCA.Common.Testing.Tests.Conformance;

/// <summary>
/// Exercises <see cref="DecoratorPipelineOrderTestsBase{TCommand, TCommandResult, TQuery, TQueryResult}"/>
/// against MMCA.Common's own registration sequence
/// (<c>AddApplication → ScanModuleApplicationServices → AddApplicationDecorators</c>), proving the
/// resolved pipelines nest in the ADR-014 order. This host does not opt into the query cache, so the
/// caching pair is expected absent; <see cref="DecoratorPipelineOrderWithQueryCachingTests"/> covers
/// the opted-in order.
/// </summary>
public sealed class DecoratorPipelineOrderTests
    : DecoratorPipelineOrderTestsBase<DecoratorPipelineOrderTests.PingCommand, Result, DecoratorPipelineOrderTests.PingQuery, Result<string>>
{
    protected override void ConfigureServices(IServiceCollection services) => Configure(services, queryCaching: false);

    /// <summary>The shared registration sequence, with or without the query-cache opt-in.</summary>
    /// <param name="services">The service collection under construction.</param>
    /// <param name="queryCaching">Whether to call <c>AddQueryCaching()</c> before the decorators.</param>
    internal static void Configure(IServiceCollection services, bool queryCaching)
    {
        // Test doubles for the decorator constructor dependencies.
        services.AddSingleton(Mock.Of<IFeatureManager>());
        services.AddScoped(_ => Mock.Of<ICurrentUserService>());
        services.AddSingleton(Mock.Of<IPermissionRegistry>());
        services.AddSingleton(Mock.Of<ICorrelationContext>());
        services.AddSingleton(Mock.Of<ICacheService>());
        services.AddScoped(_ => Mock.Of<IUnitOfWork>());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // The framework's real registration sequence: handler scans first, decorators last.
        services.AddApplication();
        services.ScanModuleApplicationServices<PingCommandHandler>();

        if (queryCaching)
            services.AddQueryCaching();

        services.AddApplicationDecorators();
    }

    public sealed record PingCommand;

    public sealed record PingQuery;

    public sealed class PingCommandHandler : ICommandHandler<PingCommand, Result>
    {
        public Task<Result> HandleAsync(PingCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    public sealed class PingQueryHandler : IQueryHandler<PingQuery, Result<string>>
    {
        public Task<Result<string>> HandleAsync(PingQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success("pong"));
    }
}

/// <summary>
/// The same registration sequence opted into the query cache (<c>AddQueryCaching()</c>, ADR-026):
/// the caching pair is back at its ADR-014 position and every other position is unchanged.
/// </summary>
public sealed class DecoratorPipelineOrderWithQueryCachingTests
    : DecoratorPipelineOrderTestsBase<DecoratorPipelineOrderTests.PingCommand, Result, DecoratorPipelineOrderTests.PingQuery, Result<string>>
{
    protected override bool UsesQueryCaching => true;

    protected override void ConfigureServices(IServiceCollection services) =>
        DecoratorPipelineOrderTests.Configure(services, queryCaching: true);
}
