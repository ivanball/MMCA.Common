using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud.Restore;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.Application.Tests.UseCases.Crud.Restore;

/// <summary>
/// <c>AddEntityRestore</c>: the restore command handler and the removed-rows query handler, closed
/// over one aggregate, scoped and TryAdd, and refused once the decorator pipeline is sealed.
/// </summary>
public sealed class AddEntityRestoreTests
{
    private static readonly Type RestoreServiceType =
        typeof(ICommandHandler<RestoreEntityCommand<RestorableTestAggregate, int>, Result>);

    private static readonly Type RemovedServiceType =
        typeof(IQueryHandler<
            GetRemovedEntitiesQuery<RestorableTestAggregate, RestorableTestDTO, int>,
            Result<PagedCollectionResult<RemovedEntityDTO<RestorableTestDTO>>>>);

    [Fact]
    public void AddEntityRestore_RegistersBothClosedHandlers_Scoped()
    {
        var services = new ServiceCollection();

        services.AddEntityRestore<RestorableTestAggregate, RestorableTestDTO, int>();

        var restore = services.Should().ContainSingle(d => d.ServiceType == RestoreServiceType).Subject;
        restore.Lifetime.Should().Be(ServiceLifetime.Scoped);
        restore.ImplementationType.Should().Be<RestoreEntityHandler<RestorableTestAggregate, int>>();

        var removed = services.Should().ContainSingle(d => d.ServiceType == RemovedServiceType).Subject;
        removed.Lifetime.Should().Be(ServiceLifetime.Scoped);
        removed.ImplementationType.Should().Be<GetRemovedEntitiesHandler<RestorableTestAggregate, RestorableTestDTO, int>>();
    }

    [Fact]
    public void AddEntityRestore_HandlersResolve()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new Mock<IUnitOfWork>().Object);
        services.AddScoped<IEntityDTOMapper<RestorableTestAggregate, RestorableTestDTO, int>, RestorableTestMapper>();

        services.AddEntityRestore<RestorableTestAggregate, RestorableTestDTO, int>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService(RestoreServiceType)
            .Should().BeOfType<RestoreEntityHandler<RestorableTestAggregate, int>>();
        scope.ServiceProvider.GetRequiredService(RemovedServiceType)
            .Should().BeOfType<GetRemovedEntitiesHandler<RestorableTestAggregate, RestorableTestDTO, int>>();
    }

    // TryAdd: an aggregate whose restore has to do more registers its own handler first and keeps it.
    [Fact]
    public void AddEntityRestore_KeepsAnEarlierRegistration()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICommandHandler<RestoreEntityCommand<RestorableTestAggregate, int>, Result>, CustomRestoreHandler>();

        services.AddEntityRestore<RestorableTestAggregate, RestorableTestDTO, int>();

        services.Should().ContainSingle(d => d.ServiceType == RestoreServiceType)
            .Which.ImplementationType.Should().Be<CustomRestoreHandler>();
        services.Should().ContainSingle(d => d.ServiceType == RemovedServiceType,
            "the other handler is still registered by the call");
    }

    [Fact]
    public void AddEntityRestore_AfterTheDecoratorPipelineIsSealed_Throws()
    {
        var services = new ServiceCollection();
        services.AddApplicationDecorators();

        Action act = () => services.AddEntityRestore<RestorableTestAggregate, RestorableTestDTO, int>();

        act.Should().Throw<InvalidOperationException>("a handler registered after the decorators would never be wrapped");
    }

    /// <summary>A hand-written restore handler registered before the generic one.</summary>
    public sealed class CustomRestoreHandler : ICommandHandler<RestoreEntityCommand<RestorableTestAggregate, int>, Result>
    {
        public Task<Result> HandleAsync(
            RestoreEntityCommand<RestorableTestAggregate, int> command,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }
}
